# 0008 Turbo Mode is full permissions; the supervisor is not in its path
Status: accepted
Date: 2026-12-10
Context: an external audit found the docs describing a tiered Turbo supervisor that the runtime never calls (#278,
#285). Verified in code: `RuntimeAgentFactory.cs:159` wraps a tool in `ApprovalRequiredAIFunction` only when
`!turboMode` (and `:111` drops `propose_critical_decision` the same way), so in a Turbo room no tier and no
`ApprovalPolicy.Always` prompts for a tool call. With no approval request ever produced, the
`TurboSupervisor.Evaluate` branch at `GroupChatOrchestrator.cs:669` is unreachable, and `TurboMode:Supervisor:*` is
read by nothing that can act on it. The only event the Turbo Log can receive is therefore `turbo.mode_changed`
(`RoomsEndpoints.cs:103`); `GroupChatOrchestratorTier3Tests.cs:213-214` already documents the dead branch.
Decision: keep the code, fix the documentation (README, `APPROVAL_CLASSIFICATION.md`, `architecture-security.md`,
`configuration.md`) to state that Turbo is full permissions and that the tier matrix is normal mode only. Two gates
survive Turbo: a reply from an `Always` bot is still approval-gated (`GroupChatOrchestrator.cs:804`), and the local
terminal still refuses commands referencing paths outside the room's allowed folders
(`TerminalCommandClassifier.cs:79-162`). Supersedes the Turbo clause of 0007.
Consequences: the `TurboMode:Supervisor:*` settings and deny lists have no effect and stay only for a future gated
mode; the renamed test `RunRoomTurnAsync_TurboMode_RunsDestructiveToolWithoutAskingAHuman` now asserts the real
behavior. Revisit as a separate issue if we ever want Turbo to gate tier 2/3 again.
