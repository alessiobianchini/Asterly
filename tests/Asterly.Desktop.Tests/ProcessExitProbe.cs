namespace Asterly.Desktop.Tests;

/// <summary>
/// Entry point of the #637 probe child. Only the fact that no in-process test can reach is proven here: whether
/// <see cref="Program.BindProcessExitReal"/> really adds a handler to <c>AppDomain.ProcessExit</c>, and whether the
/// handle it returns really takes that same handler away. <c>ProcessExit</c> cannot be raised on demand (CS0079) and
/// the event's subscription list is not observable, so the only available instrument is a process that exits.
/// </summary>
/// <remarks>
/// The child runs this assembly, not the shipped exe: <c>Asterly.exe --watch</c> would enter
/// <see cref="RestartSupervisor.RunWatchAsync"/> and contend the real machine-global watchdog mutex, which on a CI
/// runner means a probe that can start the application it is testing.
/// </remarks>
internal static class ProcessExitProbe
{
    /// <summary>Set to <see cref="BoundMode"/> or <see cref="ReleasedMode"/> to make this assembly run as a probe.</summary>
    internal const string ModeVariable = "ASTERLY_637_PROBE_MODE";

    /// <summary>File the exit handler appends <see cref="HandlerRanMarker"/> to. Names must be absolute.</summary>
    internal const string MarkerVariable = "ASTERLY_637_PROBE_MARKER";

    /// <summary>Bind and leave bound: the control that proves the probe measures something.</summary>
    internal const string BoundMode = "bound";

    /// <summary>Bind, dispose the binding, exit: what the keeper does, and the behaviour #637 asks to cover.</summary>
    internal const string ReleasedMode = "released";

    internal const string HandlerRanMarker = "handler-ran";

    /// <summary>Exit code used when this entry point is run without the probe sentinel.</summary>
    internal const int NotAProbeRun = 2;

    private static int Main()
    {
        var mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (mode is not (BoundMode or ReleasedMode))
        {
            // Loud on purpose. Returning 0 here would read as success to anything that runs this exe directly, and a
            // test lane that passes because nothing asserted is the failure mode #637 exists to avoid.
            Console.Error.WriteLine(
                $"Asterly.Desktop.Tests runs through the test host; this entry point only does work when {ModeVariable} " +
                $"is '{BoundMode}' or '{ReleasedMode}'.");
            return NotAProbeRun;
        }

        var markerPath = Environment.GetEnvironmentVariable(MarkerVariable)
            ?? throw new InvalidOperationException($"{MarkerVariable} must name the file the exit handler writes to.");

        var binding = Program.BindProcessExitReal(() => File.AppendAllText(markerPath, HandlerRanMarker + Environment.NewLine));
        if (mode == ReleasedMode)
        {
            binding.Dispose();
        }

        // Returning, not Environment.Exit: a normal shutdown is the path the keeper's own process takes.
        return 0;
    }
}
