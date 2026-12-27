using System.Globalization;

namespace Asterly.Desktop;

/// <summary>
/// Issue #960: everything the UI remembers lives in browser storage, and storage belongs to an origin. When the
/// preferred port is busy the desktop host used to fall straight through to an ephemeral one, which did not only move
/// the server - it moved the whole app into a fresh, empty storage namespace, so the theme, the drafts and the
/// #954/#955 test verdicts read as unset with no error and nothing in any log. The port actually used is therefore
/// remembered next to <c>active-url.txt</c> and preferred on the next launch, making a fallback a one-off instead of
/// a permanent relocation.
/// The resolution order itself takes the probe as a parameter (#234/#239 precedent) so a test never binds a real
/// socket, and the file helpers take the path as a parameter so a test never writes into whoever ran the suite.
/// </summary>
internal static class WebOriginResolver
{
    /// <summary>The port the UI's storage has lived on since before #960; changing it changes the origin.</summary>
    internal const int PreferredPort = 5288;

    internal const int MinPort = 1;
    internal const int MaxPort = 65535;

    /// <summary>Which port the order settled on, and so whether the user's storage is where they left it.</summary>
    internal enum PortChoice
    {
        /// <summary>The documented port - nothing moved.</summary>
        Preferred,

        /// <summary>The port the last launch ended up on, reused because the preferred one was busy.</summary>
        Remembered,

        /// <summary>Neither was free: this launch is on an origin the user has never stored anything under.</summary>
        Ephemeral,
    }

    internal static string UrlFor(int port) => $"http://127.0.0.1:{port}";

    /// <summary>
    /// Preferred port, then the remembered one, then whatever the OS hands out. <paramref name="isAvailable"/> is asked
    /// once per candidate and <paramref name="pickEphemeralPort"/> only when both candidates are taken.
    /// </summary>
    internal static (int Port, PortChoice Choice) Resolve(
        int? rememberedPort,
        int preferredPort,
        Func<int, bool> isAvailable,
        Func<int> pickEphemeralPort)
    {
        ArgumentNullException.ThrowIfNull(isAvailable);
        ArgumentNullException.ThrowIfNull(pickEphemeralPort);

        if (isAvailable(preferredPort))
        {
            return (preferredPort, PortChoice.Preferred);
        }

        // A remembered port equal to the preferred one would just repeat a probe that already failed.
        if (rememberedPort is { } remembered && remembered != preferredPort && isAvailable(remembered))
        {
            return (remembered, PortChoice.Remembered);
        }

        return (pickEphemeralPort(), PortChoice.Ephemeral);
    }

    /// <summary>
    /// The consequence a non-preferred launch has on the user's data, in one sentence owned here and quoted by both
    /// surfaces that state it (#963). Kept identical in wording to what <see cref="DescribeChoice"/> logs, so the
    /// balloon can never promise something the log contradicts - the #947/#949 class of drift.
    /// </summary>
    internal const string OriginMovedNotice = "Browser-stored settings will look reset";

    /// <summary>
    /// The notice plus the way back, as the user reads it - one clause, no line break and no trailing period, so the
    /// callers can end the sentence themselves. A NotifyIcon balloon surfaces as a toast, where embedded newlines and
    /// long bodies are handled inconsistently. The recovery action is part of it because #961's lesson runs the other
    /// way for a loss: being told settings look reset without being told how to undo it is only a scare.
    /// </summary>
    internal const string OriginMovedTail =
        OriginMovedNotice + " - restart Asterly once the other program is closed";

    /// <summary>
    /// The one log line a non-preferred launch leaves, or null when nothing unusual happened. The ephemeral case has
    /// to say what the user would otherwise only notice as settings quietly resetting.
    /// </summary>
    internal static string? DescribeChoice(int port, PortChoice choice) => choice switch
    {
        PortChoice.Preferred => null,
        PortChoice.Remembered => $"Web UI origin reused remembered port {port} because the preferred port was busy.",
        PortChoice.Ephemeral =>
            $"Web UI origin moved to port {port} because no remembered port was free. {OriginMovedNotice}.",
        _ => null,
    };

    /// <summary>
    /// Whether the user has to be told in the tray rather than only in the log (#963): true only for a launch that
    /// actually moved the origin. A remembered-port launch deliberately stays quiet, because reusing the remembered
    /// port is what keeps that user's storage exactly where they left it.
    /// </summary>
    internal static bool WarnsThatOriginMoved(PortChoice choice) => choice == PortChoice.Ephemeral;

    /// <summary>The balloon's title: a moved origin states the move, everything else keeps the ordinary greeting.</summary>
    internal static string BalloonTitle(PortChoice choice) => choice switch
    {
        PortChoice.Ephemeral => "Asterly started on a different address",
        _ => "Asterly Ready",
    };

    /// <summary>
    /// The balloon's body. <paramref name="preamble"/> is copy the tray owns and shows instead of the ordinary greeting
    /// - today only #209's auto-restart sentence. Composing here rather than in an <c>if</c> at the call site is what
    /// makes Critic's F1 testable: port contention concentrates in a restart, so an origin that moved during one must
    /// still say so, and that case is now a resolver input instead of an unreachable branch.
    /// </summary>
    internal static string BalloonBody(string url, PortChoice choice, string? preamble = null)
    {
        if (preamble is not null)
        {
            return WarnsThatOriginMoved(choice) ? preamble + " " + OriginMovedTail + "." : preamble;
        }

        return choice switch
        {
            PortChoice.Ephemeral => $"Running at {url}. {OriginMovedTail}.",
            _ => $"Running at {url}. Double-click the tray icon to open.",
        };
    }

    /// <summary>
    /// A port number as written by <see cref="WriteRememberedPort"/>. Anything unreadable, out of range or absent is
    /// simply "no remembered port": a corrupt file must never stop the app from starting.
    /// </summary>
    internal static int? ParsePort(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
        && port is >= MinPort and <= MaxPort
            ? port
            : null;

    internal static int? ReadRememberedPort(string path)
    {
        try
        {
            return File.Exists(path) ? ParsePort(File.ReadAllText(path)) : null;
        }
        catch
        {
            // Reading a preference must never be the reason a launch fails.
            return null;
        }
    }

    internal static void WriteRememberedPort(string path, int port)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, port.ToString(CultureInfo.InvariantCulture));
        }
        catch
        {
            // Worst case the next launch forgets this one's port and behaves as it did before #960.
        }
    }
}
