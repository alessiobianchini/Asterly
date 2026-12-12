using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

public class ReasoningSanitizerTests
{
    [Theory]
    [InlineData("<think>plan the answer</think>Final answer.", "Final answer.")]
    [InlineData("<THINK>\nmulti\nline\n</THINK>\n\nFinal answer.", "Final answer.")]
    [InlineData("<thinking>x</thinking>Answer <think>y</think>continues.", "Answer continues.")]
    // Residue: the opening tag was in the chat template, only the closing tag reached us.
    [InlineData("I should check the logs first.</think>The logs are clean.", "The logs are clean.")]
    // Cut off while still reasoning: nothing usable after the opening tag.
    [InlineData("<think>still thinking about", "")]
    [InlineData("No reasoning here.", "No reasoning here.")]
    [InlineData("Use `<think>` tags in your prompt template.", "Use `<think>` tags in your prompt template.")]
    [InlineData("", "")]
    public void Strip_RemovesReasoningBlocksAndResidue(string input, string expected)
    {
        Assert.Equal(expected, ReasoningSanitizer.Strip(input));
    }
}
