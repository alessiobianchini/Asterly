# 0014 The approval floor is handed to consumers, never read from the stored row
Status: accepted
Date: 2026-12-20
Context: #829 lets an administrator set `Approval:MinimumPolicy`. A bot stores its own policy, and three places read
that row: the factory's approval pass, every plugin provider (which picks the tool *shape* - gated or ungated), and
the draft-approval gate at `GroupChatOrchestrator.cs:901`. #584 shipped the same feature for Turbo Mode by clamping
only the API response and left the run untouched, so a floor could be displayed but not enforced.
Decision: one clamp, computed where the run starts (`ApprovalPolicyFloor.Effective`, `RuntimeAgentFactory.cs:140`), and
consumers receive the resulting value instead of the entity: `IBotPluginProvider.CreateTools` and
`CreateTurboModeTools` now take an `ApprovalPolicy`, so the stored row is not reachable from a provider at all and the
compiler proves no stale read comes back. The stored value is never rewritten, which is what lets deleting the key
restore what the owner had chosen.
Consequences: the 9 plugin providers and their test doubles had to follow the signature; a new provider cannot opt out of the
floor, and cannot bind a plugin to a policy the administrator forbade. Revisit only if a provider ever needs another
field of `BotDefinition` - then pass both, and keep the policy parameter the only policy any of them can see.
