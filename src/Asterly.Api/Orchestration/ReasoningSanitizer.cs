using System.Text.RegularExpressions;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Removes reasoning that some models (DeepSeek-R1, Qwen QwQ...) leak into their answer, so it is neither
/// saved nor fed to the other bots.
/// </summary>
public static partial class ReasoningSanitizer
{
    // Complete <think>...</think> / <thinking>...</thinking> blocks anywhere in the text.
    [GeneratedRegex(@"<(think|thinking)>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Block();

    // An opening tag at the start that never closes: the output was cut off while reasoning.
    [GeneratedRegex(@"^\s*<(think|thinking)>.*\z", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Unterminated();

    // A closing tag without its opening tag (that one was in the chat template): what precedes it is reasoning.
    [GeneratedRegex(@"^.*?</(think|thinking)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Residue();

    public static string Strip(string content)
    {
        var stripped = Residue().Replace(Unterminated().Replace(Block().Replace(content, string.Empty), string.Empty), string.Empty);
        return stripped.Length == content.Length ? content : stripped.Trim();
    }
}
