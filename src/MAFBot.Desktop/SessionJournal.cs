using System.Globalization;
using MAFBot.Api.Orchestration;

namespace MAFBot.Desktop;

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
internal sealed class SessionJournal(string dataDir, TimeProvider? timeProvider = null)
{
    private const string StateFileName = "session-state.txt";
    private const string AttemptsFileName = "restart-attempts.txt";
    private const string NoticeFileName = "restart-notice.txt";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public string StateFilePath => Path.Combine(dataDir, StateFileName);
    public string AttemptsFilePath => Path.Combine(dataDir, AttemptsFileName);
    public string NoticeFilePath => Path.Combine(dataDir, NoticeFileName);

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
    public void MarkRunning() => WriteState("running");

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
    /// Neither write may throw: the caller is the supervisor loop itself, so a full or read-only profile folder must
    /// cost at most the balloon, never the crash-loop cap or the loop.
    /// </summary>
    public void RecordRestart(DateTimeOffset attemptedAt, TimeSpan keep)
    {
        var cutoff = attemptedAt - keep;
        var attempts = ReadRestartAttempts().Where(a => a >= cutoff).Append(attemptedAt).ToList();
        try
        {
            File.WriteAllLines(AttemptsFilePath, attempts.Select(a => a.ToString("O", CultureInfo.InvariantCulture)));
        }
        catch (IOException e)
        {
            Program.AppendLog($"restart attempt log unwritable: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            Program.AppendLog($"restart attempt log unwritable: {e.Message}");
        }

        try
        {
            File.WriteAllText(NoticeFilePath, attemptedAt.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (IOException e)
        {
            Program.AppendLog($"restart notice unwritable: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            Program.AppendLog($"restart notice unwritable: {e.Message}");
        }
    }

    /// <summary>Reads the pending "restarted automatically at …" notice and clears it, so it is shown exactly once.</summary>
    public DateTimeOffset? TakeRestartNotice()
    {
        if (!File.Exists(NoticeFilePath))
        {
            return null;
        }

        try
        {
            var text = ReadFirstLine(NoticeFilePath);
            File.Delete(NoticeFilePath);
            return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var when)
                ? when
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

    private void WriteState(string kind) =>
        File.WriteAllText(StateFilePath, $"{kind} {_time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)}");

    private static string ReadFirstLine(string path)
    {
        using var reader = new StreamReader(path);
        return reader.ReadLine() ?? string.Empty;
    }
}
