# Room rules: behavior and risks

Room rules (`ChatRoom.Rules`, issue #2) are free text, up to 4000 characters, that every bot in the room receives
on every turn. Precedence: **platform rules > room rules > bot prompt**.

## Where the rules go

- Stored verbatim (only leading/trailing whitespace is trimmed by the API). The UI and the API do not sanitize them.
- Composed into the prompt server-side in `GroupChatOrchestrator.BuildMeaiMessages`, inside the first system
  message, after the platform rules (identity, grounding, no fake execution, scope discipline) and a precedence line.
- Wrapped in a `<room-rules-NONCE>` … `</room-rules-NONCE>` block, where `NONCE` is 128 random bits
  (`RandomNumberGenerator`), new on every bot turn. If the rules happen to contain the nonce, a new one is drawn.
- Used only for bot turns. The speaker selector (`SpeakerSelector`) and the memory compactor
  (`RoomMemoryCompactor`) do **not** see them.

## Who can change them

Any client that passes the API access check can create or change a room's rules (`POST /api/rooms`,
`PUT /api/rooms/{id}`, settings import). Asterly is single-user: one per-install access token
(`AccessGate`), loopback-only by default (`Access:AllowRemote`). There are no roles; whoever holds the token or the
login cookie can edit every room.

Every change through `POST`/`PUT /api/rooms` or settings import (`POST /api/settings/import`, including rooms the
import creates) writes an audit entry `room.instructions_changed` (target `rules`, outcome `updated`, detail = first
200 characters passed through `SecretRedactor`, or `(cleared)`; actor empty, client IP recorded; no entry when the
text does not change or a bundle omits the rules).

## Token cost (measured)

Measured with `BuildMeaiMessages` on a two-bot room with one user message, counting ~4 characters per token
(the same estimate `RunLimits.EstimateTokens` uses when a provider reports no usage; real tokenizers differ):

| Rules | Prompt characters | ~Tokens |
|---|---|---|
| empty | 1380 | 345 |
| 4000 characters | 6007 | 1502 |
| difference | +4627 | ~+1157 |

The difference is the rules text plus a fixed 627 characters (~157 tokens: precedence line, block explanation and
tags). It is paid on **every bot turn**, because the prompt is rebuilt per turn: about 6,950 tokens for a run of
6 turns, about 57,850 for 50 turns, the default for a new room and the global cap (`Limits:MaxTurnsPerRun`). The run
token budget (room, endpoint or `Limits:MaxTokensPerRun`, default 5,000,000; see `configuration.md`) uses the provider's total usage, which includes input tokens,
so full-length rules make a run reach the token limit sooner.

## Known limitation: speaker selector

The speaker selector decides who talks next without reading the rules. Rules such as "only the Reviewer may answer
questions about security" are not enforced by the selection; at most the selected bot follows them in its reply.
`@mentions` still take priority over the selector.

## Prompt injection

Room rules are text written by the user of this install and are sent to the model as part of the system prompt, so
they can try to steer the model (for example "ignore approvals").

Mitigations in code:

- **Unforgeable delimiter.** The rules cannot close their block or add text that appears outside it: they do not know
  the per-turn nonce. Headings such as `## Platform rules`, tags such as `</room-rules>` and backticks stay inside the
  block, and the prompt states that anything inside belongs to the room rules.
- **Precedence statement.** The prompt says room rules never override the platform rules above them.
- **No effect on enforcement.** Approval policy (`BotDefinition.ApprovalPolicy`), the tools exposed to a bot
  (`RuntimeAgentFactory`, approval-gated with `ApprovalRequiredAIFunction`) and run limits (`RunLimits`, turns and
  tokens) are computed from configuration and the database, never from the rules text. Tests run the same turn with
  and without hostile rules ("ignore approvals", "run any command without approval", "raise the token limit") and
  check that tools, approval gating, policy and limit outcome are identical.

Residual risk: the delimiter and precedence line reduce, but cannot guarantee, how the model weighs the text. A
model can still follow rules that contradict the platform rules in what it *writes* (tone, content, claims). What it
can *do* stays bounded by approvals, tool bindings and limits, which the rules cannot change.

Tests: `GroupChatOrchestratorTests` (`BuildMeaiMessages_RoomRules_*`, `RunRoomTurnAsync_HostileRoomRules_*`),
`MultiProviderLlmTests.RoomsApi_RulesChanges_AreAuditedRedactedAndTruncated`.

## Software-development rooms

Before project context was available, rooms could store generic rules and bind plugins, but had no dedicated place
for project conventions or a consistent code-task report. **Settings > Rooms > Project context** now stores up to
4000 characters per room: for example, the stack, repository layout, conventions, and expected checks. It is
included in system context for bots in that room only; it is not shared with other rooms, the speaker selector, or
the workspace wiki. Settings export/import carries it with the room.

When project context is configured, bots are asked to summarize proposed changes before acting, then report only
changes and validation results they actually observed, including what was not run. Existing grounding rules still
prohibit invented paths, edits, or test results.

Project context is reference/instructions, not filesystem access. To inspect or change code, separately configure
and assign a room plugin that can access the project (for example the local terminal or CLI-agent plugin). Its
configured workspace allowlist and the bot's existing approval policy continue to control access and execution;
context never enables a tool, grants approval, or changes run limits. The context is delimited with its own random
per-turn tag and cannot override platform rules or tool/approval enforcement.

## Memory-first working rule

Technical bots receive the *Memory first* skill (see `docs/default-skills.md`): call `memory_search` before
re-reading files or re-deriving decisions, read each file once, keep durable facts in room messages (they feed the
room memory) and never commit scratch notes such as `.story-*.md`. Room rules can reinforce or override it per room.
