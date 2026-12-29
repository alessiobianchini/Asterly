using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

// Direct coverage for the two message-content heuristics #988 file 3 moved into
// GroupChatOrchestrator.ContentHeuristics.cs. Before #1019 they had zero test references: reachable only
// through a full run, so a wrong edit could silence loop suppression without any test noticing (#1019).
public class GroupChatOrchestratorContentHeuristicsTests
{
    private static readonly Guid BotA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BotB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid BotC = Guid.Parse("33333333-3333-3333-3333-333333333333");

    // Mirrors the function's own normalization so a test can pre-fill the window the way a run would.
    private static List<(Guid BotId, string NormalizedContent, int ToolCount)> Turns(
        params (Guid BotId, string Content, int ToolCount)[] turns)
        => [.. turns.Select(t => (t.BotId, string.Join(' ',
            t.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant(), t.ToolCount))];

    // --- the same-bot repeat branch ---

    [Fact]
    public void SameBotRepeatingAToolFreeTurnIsALoop()
    {
        var recent = Turns((BotA, "Standing by.", 0));

        Assert.True(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Standing by.", 0));
    }

    [Fact]
    public void SameBotWithDifferentTextIsNotALoop()
    {
        var recent = Turns((BotA, "Standing by.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Now checking the tests.", 0));
    }

    [Fact]
    public void RepeatingTextThatCameWithAToolCallIsNotYetALoop()
    {
        // The earlier turn did work, so saying the same thing again is progress, not a loop.
        var recent = Turns((BotA, "Standing by.", 1));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Standing by.", 0));
    }

    [Fact]
    public void WhitespaceAndCaseDifferencesAloneStillCountAsARepeat()
    {
        var recent = Turns((BotA, "Standing  by.", 0));

        Assert.True(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "  standing   BY. ", 0));
    }

    [Fact]
    public void TwoSilentTurnsInARowFromTheSameBotAreALoop()
    {
        var recent = Turns((BotA, "   ", 0));

        Assert.True(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "", 0));
    }

    [Fact]
    public void ASilentTurnAfterAnotherBotWasSilentIsNotALoop()
    {
        var recent = Turns((BotB, string.Empty, 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, string.Empty, 0));
    }

    // --- the A -> B -> A -> B ping-pong branch: catches the *other* bot repeating ---

    [Fact]
    public void FourTurnPingPongWhereTheOtherBotRepeatsIsALoop()
    {
        // A repeats itself; the current speaker B says something new, so the same-bot branch above cannot
        // see it. Only the ping-pong branch stops this, which is the whole reason the branch exists.
        var recent = Turns(
            (BotA, "Your turn.", 0),
            (BotB, "After you.", 0),
            (BotA, "Your turn.", 0));

        Assert.True(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotB, "I will review it now.", 0));
    }

    [Fact]
    public void AlternatingBotsThatSaySomethingNewEveryTurnAreNotALoop()
    {
        var recent = Turns(
            (BotA, "I will write the test.", 0),
            (BotB, "I will review it.", 0),
            (BotA, "The test is written.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotB, "Review posted.", 0));
    }

    [Fact]
    public void ThreeTurnsInWindowAreTooFewForPingPong()
    {
        // Distinct text everywhere, so only the four-turn pairing can decide; three turns must stay silent.
        var recent = Turns(
            (BotA, "I will start.", 0),
            (BotB, "OK, waiting.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Now writing.", 0));
    }

    [Fact]
    public void PingPongWhereARepeatCarriedAToolCallIsNotALoop()
    {
        var recent = Turns(
            (BotA, "Your turn.", 0),
            (BotB, "Ran the build.", 1),
            (BotA, "Your turn.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotB, "Tests are green.", 0));
    }

    [Fact]
    public void FourTurnsFromASingleBotAreNotPingPong()
    {
        // Distinct text, so the same-bot branch is silent; the pairing checks must keep this running.
        var recent = Turns(
            (BotA, "First.", 0),
            (BotA, "Second.", 0),
            (BotA, "Third.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Fourth.", 0));
    }

    [Fact]
    public void ARepeatByAThirdBotInTheWrongSlotIsNotPingPong()
    {
        // A and C both said "your turn", but they are different bots in the same slot: no A<->B alternation.
        var recent = Turns(
            (BotA, "Your turn.", 0),
            (BotB, "After you.", 0),
            (BotC, "Your turn.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotB, "Moving on.", 0));
    }

    [Fact]
    public void APairOfTurnsFromDifferentBotsInTheOtherSlotIsNotPingPong()
    {
        // Bot A does repeat itself two slots back, but the other slot holds C then B: not an A<->B exchange.
        var recent = Turns(
            (BotA, "Your turn.", 0),
            (BotC, "After you.", 0),
            (BotA, "Your turn.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotB, "Moving on.", 0));
    }

    [Fact]
    public void FourTurnsFromOneBotAreNotAnExchangeBetweenTwoBots()
    {
        // One bot holding the floor: the slots pair up but they are not two distinct bots trading, and the
        // current text is new, so the same-bot branch is silent too. Only the distinct-bot guard allows it.
        var recent = Turns(
            (BotA, "First.", 0),
            (BotA, "Second.", 0),
            (BotA, "First.", 0));

        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Third.", 0));
    }

    [Fact]
    public void TheLoopWindowKeepsOnlyTheLastEightTurns()
    {
        var recent = Turns((BotA, "Turn one.", 0));
        for (var i = 2; i <= 9; i++)
        {
            Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, $"Turn {i}.", 0));
        }

        Assert.Equal(8, recent.Count);
        Assert.DoesNotContain(recent, t => t.NormalizedContent == "turn one.");

        // The evicted turn is now invisible, so repeating it must not read as a loop.
        Assert.False(GroupChatOrchestrator.RecordAndDetectLoop(recent, BotA, "Turn one.", 0));
    }

    // --- StripLeadingSpeakerPrefixes / the streaming half-tag contract ---

    [Fact]
    public void EveryLeadingSpeakerTagIsStrippedNotJustTheFirst()
    {
        Assert.Equal("done", GroupChatOrchestrator.StripLeadingSpeakerPrefixes("[Finch] [Finch] done", ["Finch"]));
    }

    [Theory]
    [InlineData("[Finch]: done")]
    [InlineData("[Finch]done")]
    [InlineData("[ Finch ] done")]
    [InlineData("  [finch] done")]
    [InlineData("[Finch] [ Finch ]\tdone")]
    public void TheTagMaySkipTheColonAndCarrySpaces(string content)
    {
        Assert.Equal("done", GroupChatOrchestrator.StripLeadingSpeakerPrefixes(content, ["Finch"]));
    }

    [Fact]
    public void AnotherSpeakersTagIsLeftAlone()
    {
        Assert.Equal("[Sparrow] done", GroupChatOrchestrator.StripLeadingSpeakerPrefixes("[Sparrow] done", ["Finch"]));
    }

    [Fact]
    public void ATagInTheMiddleOfTheMessageIsPartOfTheText()
    {
        Assert.Equal("first [Finch] second",
            GroupChatOrchestrator.StripLeadingSpeakerPrefixes("first [Finch] second", ["Finch"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void NothingToStripIsReturnedUnchanged(string content)
    {
        Assert.Equal(content, GroupChatOrchestrator.StripLeadingSpeakerPrefixes(content, ["Finch"]));
    }

    [Fact]
    public void BlankBotNamesCannotMatchAnything()
    {
        Assert.Equal("[] done", GroupChatOrchestrator.StripLeadingSpeakerPrefixes("[] done", ["  ", ""]));
    }

    [Fact]
    public void ARegExMetaCharacterInABotNameIsTreatedAsText()
    {
        Assert.Equal("hello", GroupChatOrchestrator.StripLeadingSpeakerPrefixes("[a+] hello", ["a+"]));
    }

    [Fact]
    public void AnUnterminatedTagIsNotStrippedYet()
    {
        // A half tag such as "[Fi" is not stripped by StripLeadingSpeakerPrefixes: the strip regex needs the
        // closing ']'. The decision that matters for streaming ("may this still grow into a tag?") belongs to
        // IsPossibleSpeakerPrefixStart and is pinned by
        // GroupChatOrchestratorTests.RunRoomTurnAsync_StripsCrossBotAndSpacedPrefixes_LiveAndPersisted, which
        // goes red when that helper is forced to return false; this case only documents the strip half.
        Assert.Equal("[Fi", GroupChatOrchestrator.StripLeadingSpeakerPrefixes("[Fi", ["Finch"]));
        Assert.Equal("[Fin", GroupChatOrchestrator.StripLeadingSpeakerPrefixes("[Fin", ["Finch"]));
    }
}
