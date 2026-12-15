using System.Diagnostics;

namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #637: <see cref="Program.BindProcessExitReal"/> is the one piece of the #628 fix no in-process test can
/// exercise, because <c>AppDomain.ProcessExit</c> cannot be raised on demand and its subscription list is not
/// observable. <see cref="KeeperLaunchTests"/> pins the *ordering* through a fake binder; what stays unproven on main
/// is the pairing itself - that the handle returned subtracts the handler that was added. A typo in either operator
/// (<c>+=</c> never runs the keeper's cancel, <c>-=</c> never takes it away and reintroduces the ObjectDisposedException
/// in desktop.log) is invisible to every other test in this solution.
/// </summary>
/// <remarks>
/// The probe runs the assembly's own <see cref="ProcessExitProbe.Main"/> in a child process, not <c>Asterly.exe --watch</c>:
/// the keeper branch would enter <see cref="RestartSupervisor.RunWatchAsync"/> and contend the machine-global watchdog
/// mutex, so a test could start the real application. Whether the handler ran is read from a marker file, because
/// whether an exception raised from a ProcessExit handler changes a process's exit code was not observed here,
/// while "the handler either ran or it did not" is directly readable. Exit code 0 is asserted separately, so a
/// child that never started cannot pass either test by writing nothing.
/// </remarks>
public sealed class ProcessExitBindingTests
{
    /// <summary>Generous for a process that does nothing but bind and return, short enough to fail rather than hang CI.</summary>
    private const int ChildTimeoutMs = 30_000;

    [Fact]
    public void TheRealBindingRunsItsCallbackWhenTheProcessExits()
    {
        var probe = RunProbe(ProcessExitProbe.BoundMode);

        Assert.True(
            probe.Ran,
            "the process exited with the real binding still in place and no callback ran, so BindProcessExitReal never " +
            $"subscribed to AppDomain.ProcessExit (child output: {probe.Output})");
        Assert.Contains(ProcessExitProbe.HandlerRanMarker, probe.MarkerText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRealBindingStopsRunningItsCallbackOnceItIsDisposed()
    {
        var probe = RunProbe(ProcessExitProbe.ReleasedMode);

        // The same child code path as the test above, differing only by Dispose: if the handler is still subscribed
        // here, ProcessExitBinding.Dispose did not subtract what BindProcessExitReal added, which is #628's bug.
        Assert.False(
            probe.Ran,
            $"the callback ran at process exit although the binding was disposed, so the handler was never unbound " +
            $"(marker: {probe.MarkerText}, child output: {probe.Output})");
    }

    /// <summary>What the probe child left behind: whether its exit handler wrote the marker, and what it printed.</summary>
    private sealed record ProbeResult(bool Ran, string MarkerText, string Output);

    /// <summary>Runs the probe child to natural exit, collecting the marker before its directory is cleaned up.</summary>
    private static ProbeResult RunProbe(string mode)
    {
        var exe = ProbeExecutable();
        var dir = Directory.CreateTempSubdirectory("mafbot-exit-probe-").FullName;
        var marker = Path.Combine(dir, "marker.txt");

        try
        {
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.Environment[ProcessExitProbe.ModeVariable] = mode;
            start.Environment[ProcessExitProbe.MarkerVariable] = marker;

            // UseShellExecute = false means the child inherits the parent's environment, and the .NET lane runs the
            // Desktop project under `--collect "XPlat Code Coverage"` (ci.yml), which sets these in the parent. Left
            // inherited, the probe instruments itself and writes a coverage blob into the directory deleted below -
            // a second writer in a folder this method is trying to remove. Cleared so a coverage run behaves exactly
            // like a plain one; neither assertion depends on them.
            foreach (var profilerVariable in new[]
            {
                "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH",
                "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH",
            })
            {
                start.Environment[profilerVariable] = null;
            }

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException($"the probe child '{exe}' could not be started");
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();

            if (!process.WaitForExit(ChildTimeoutMs))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail($"the probe child for mode '{mode}' did not exit within {ChildTimeoutMs} ms");
            }

            // Both streams are drained before the assert, so a child that refuses to run says why in the failure.
            Assert.True(
                process.ExitCode == 0,
                $"the probe child for mode '{mode}' exited with {process.ExitCode} instead of 0: {stdout.Result} {stderr.Result}");

            var ran = File.Exists(marker);
            return new ProbeResult(ran, ran ? File.ReadAllText(marker) : string.Empty, $"{stdout.Result}{stderr.Result}");
        }
        finally
        {
            // On the timeout path the child was killed, so its files can still be locked; a delete failure there
            // would replace the "did not exit within N ms" diagnostic with an unrelated IOException. The real problem
            // is already asserted above, so cleanup is best-effort and stays quiet.
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// The test assembly as an executable. Asserted rather than assumed, because if the project's output layout
    /// changes the probe would silently never launch and both tests above would pass on absence of evidence.
    /// </summary>
    private static string ProbeExecutable()
    {
        var path = Path.ChangeExtension(typeof(ProcessExitBindingTests).Assembly.Location, ".exe");
        Assert.True(File.Exists(path), $"the probe executable was expected at '{path}' (bin layout changed)");
        return path;
    }
}
