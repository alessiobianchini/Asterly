using System.Globalization;
using Asterly.Api.Orchestration;

namespace Asterly.Desktop;

/// <summary>
/// How the previous run ended. <see cref="Running"/> means the state file was never rewritten, i.e. the process
/// disappeared: killed, crashed, or lost to a power cut (issue #209).
/// </summary>
internal enum LastExitKind
{
    Unknown,
    Running,
    Clean,
    Deliberate,
}

/// <summary>
/// The two plain-text files under the Asterly data folder that let a new process tell a crash from the user choosing
/// Exit: <c>session-state.txt</c> holds how the last run ended and <c>restart-attempts.txt</c> one ISO timestamp per
/// automatic restart the supervisor performed. The tray writes, the supervisor reads, and <see cref="RestartPolicy"/>
/// decides. Missing or unreadable files are treated as "no evidence of a crash" so a first run never restarts itself.
/// No paths come from user input: everything is below the fixed LocalAppData folder.
/// </summary>
internal sealed class SessionJournal(string dataDir, Action<string> log, TimeProvider? timeProvider = null)
{
    private const string StateFileName = "session-state.txt";
    private const string AttemptsFileName = "restart-attempts.txt";
    private const string NoticeFileName = "restart-notice.txt";
    private const string GiveUpNoticeFileName = "restart-giveup.txt";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Required, not defaulted (#234): a journal whose sink was left out appended to the machine's real desktop.log,
    // which is how a unit run once wrote "Access to the path ... is denied" lines onto a developer's own install.
    private readonly Action<string> _log = log;

    public string StateFilePath => Path.Combine(dataDir, StateFileName);
    public string AttemptsFilePath => Path.Combine(dataDir, AttemptsFileName);
    public string NoticeFilePath => Path.Combine(dataDir, NoticeFileName);
    public string GiveUpNoticeFilePath => Path.Combine(dataDir, GiveUpNoticeFileName);

    /// <summary>What the previous run left behind, before this one overwrites the state file.</summary>
    public LastExitKind ReadLastExit()
    {
        if (!File.Exists(StateFilePath))
        {
            return LastExitKind.Unknown;
        }

        try
        {
            var line = ReadFirstLine(StateFilePath);
            return line.Split(' ')[0] switch
            {
                "running" => LastExitKind.Running,
                "clean" => LastExitKind.Clean,
                "deliberate" => LastExitKind.Deliberate,
                _ => LastExitKind.Unknown,
            };
        }
        catch (IOException)
        {
            // A concurrent process can hold the file open; treating that as no evidence keeps the app running.
            return LastExitKind.Unknown;
        }
        catch (UnauthorizedAccessException)
        {
            return LastExitKind.Unknown;
        }
    }

    /// <summary>Marks this run as live, so a process that dies without writing again is recognised as a crash.</summary>
    public void MarkRunning() => WriteState("running", Environment.ProcessId);

    /// <summary>Marks a shutdown the app itself asked for (server failure path, restart for an update).</summary>
    public void MarkCleanExit() => WriteState("clean");

    /// <summary>Marks the tray menu's Exit, which the supervisor must never undo.</summary>
    public void MarkDeliberateExit() => WriteState("deliberate");

    /// <summary>Timestamps of the restarts performed in the current crash-loop window, newest last.</summary>
    public IReadOnlyList<DateTimeOffset> ReadRestartAttempts()
    {
        if (!File.Exists(AttemptsFilePath))
        {
            return [];
        }

        try
        {
            var attempts = new List<DateTimeOffset>();
            foreach (var line in File.ReadLines(AttemptsFilePath))
            {
                if (DateTimeOffset.TryParse(line.Trim(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var attempt))
                {
                    attempts.Add(attempt);
                }
            }

            return attempts;
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Records a restart the supervisor performed and leaves the notice the restarted app shows once. Restarts older
    /// than the policy window are dropped so the file cannot grow without bound on a machine that crashes for weeks.
    /// Neither write may throw, and the two are independent: a folder that only refuses the balloon must not lose the
    /// crash-loop cap, and vice versa. The return value is the durability of the attempt line, not of the balloon -
    /// false means the cap cannot be proven on the next tick, which the supervisor must treat as "do not restart".
    /// </summary>
    public bool RecordRestart(DateTimeOffset attemptedAt, TimeSpan keep)
    {
        var cutoff = attemptedAt - keep;
        var attempts = ReadRestartAttempts().Where(a => a >= cutoff).Append(attemptedAt).ToList();
        var recorded = false;
        try
        {
            File.WriteAllLines(AttemptsFilePath, attempts.Select(a => a.ToString("O", CultureInfo.InvariantCulture)));
            recorded = true;
        }
        catch (IOException e)
        {
            _log($"restart attempt log unwritable: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            _log($"restart attempt log unwritable: {e.Message}");
        }

        try
        {
            File.WriteAllText(NoticeFilePath, attemptedAt.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (IOException e)
        {
            _log($"restart notice unwritable: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            _log($"restart notice unwritable: {e.Message}");
        }

        return recorded;
    }

    /// <summary>
    /// Reads the pending "restarted automatically at …" notice and clears it, so it is shown exactly once. The value
    /// is parsed before the file is removed: deleting unparseable evidence silently is the failure mode #209 exists
    /// to fix, so an unreadable notice is logged and then dropped rather than left to be read forever.
    /// </summary>
    public DateTimeOffset? TakeRestartNotice()
    {
        if (!File.Exists(NoticeFilePath))
        {
            return null;
        }

        DateTimeOffset? when = null;
        try
        {
            var text = ReadFirstLine(NoticeFilePath);
            if (DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsed))
            {
                when = parsed;
            }
            else
            {
                _log("restart notice was unreadable and has been dropped");
            }

            File.Delete(NoticeFilePath);
            return when;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the supervisor should start the app again after this run: a deliberate Exit wins over recent crashes,
    /// and the policy caps how often a crash loop may be retried.
    /// </summary>
    public bool ShouldRestartNow(LastExitKind lastExit, RestartPolicyOptions options)
    {
        // Only a run that never got to write its ending is a crash: an Exit or a normal shutdown must stay stopped.
        if (!options.Enabled || lastExit != LastExitKind.Running)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        return options.ShouldRestart(now, ReadRestartAttempts(), deliberateExit: false);
    }

    /// <summary>
    /// The PID the last live run recorded, or null when the state file shows no live run or was written by a build
    /// that did not record one. The watcher needs it because "the state file says running" is only half the evidence:
    /// the process may still be alive and healthy, and restarting over a healthy tray just opens a browser window.
    /// </summary>
    public int? ReadRunningPid()
    {
        if (!File.Exists(StateFilePath))
        {
            return null;
        }

        try
        {
            var tokens = ReadFirstLine(StateFilePath).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Token 0 is the kind: anything but "running" means the process said goodbye in an orderly way.
            return tokens.Length >= 3 && tokens[0] == "running"
                && int.TryParse(tokens[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                && pid > 0
                ? pid
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the watcher has already warned that the crash-loop cap is exhausted. The scheduled task starts a new
    /// process every minute, so an in-memory flag would log that line 1440 times a day; it has to be a file.
    /// </summary>
    public bool GiveUpNoticeExists() => File.Exists(GiveUpNoticeFilePath);

    /// <summary>Marks the crash-loop warning as delivered, until the next successful restart or orderly shutdown.</summary>
    public void WriteGiveUpNotice(DateTimeOffset at)
    {
        try
        {
            File.WriteAllText(GiveUpNoticeFilePath, at.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            _log($"give-up notice unwritable: {ex.Message}");
        }
    }

    /// <summary>Forget the warning so the next crash loop can explain itself again.</summary>
    public void ClearGiveUpNotice()
    {
        try
        {
            if (File.Exists(GiveUpNoticeFilePath))
            {
                File.Delete(GiveUpNoticeFilePath);
            }
        }
        catch (Exception ex)
        {
            _log($"give-up notice not removable: {ex.Message}");
        }
    }

    private void WriteState(string kind, int? pid = null)
    {
        var line = $"{kind} {_time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)}";
        if (pid is { } processId)
        {
            line += $" {processId}";
        }

        File.WriteAllText(StateFilePath, line);
    }

    private static string ReadFirstLine(string path)
    {
        using var reader = new StreamReader(path);
        return reader.ReadLine() ?? string.Empty;
    }
}
