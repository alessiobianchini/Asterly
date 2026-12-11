# 0011 The run token budget is a soft guard, not an exact cap
Status: accepted
Date: 2026-12-11
Context: issue 492 reported that the budget is check-then-act: the orchestrator reads `BudgetUsed()` at
`Orchestration/GroupChatOrchestrator.cs:582` (mid-stream) and `:1041` (end of turn) and adds later, so tokens booked by a
`research_subtask` helper in flight (`Agents/ResearchSubagent.cs:17,29`, at most two) can land after the last read
and leave the run above `MaxTokensPerRun`. The question was whether that is a defect or the intended contract.
Decision: it is the intended contract. The guarantee is "a run never *starts* a new turn or a new stream round once the
budget is reached", not "a run never exceeds the budget". Both checks use `>=`, so an over-budget run still ends with
`LimitReached = true` and a `run.limit_reached` audit entry; the overshoot is bounded by the tokens of the helpers still in
flight, at most two (`Agents/ResearchSubagent.cs:17` = `MaxConcurrent = 2`). `RunLimits.cs:5,25` says the same for how the
budget is resolved (room, then endpoint, then global).
Consequences: no reservation of estimated cost before a call, and no cancellation in the middle of a nested agent (both
would cost a mid-answer failure mode to save a few hundred tokens). The observable half is already pinned by
`tests/MAFBot.Api.Tests/GroupChatOrchestratorTests.cs:1904-1923`, whose `InlineData(650, 1000L, "Token limit reached (700/650)", 1)`
is exactly an over-budget total that still ends with `LimitReached = true` and a `run.limit_reached` audit row, so this
issue needs no new test. Revisit it if the budget ever becomes a
billing limit or a per-tenant quota: then the guarantee must be exact and needs reserve-before-call in every tool.
