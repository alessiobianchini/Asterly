# 0014 The approval floor is handed to consumers, never read from the stored row
Status: accepted
Date: 2026-12-20
Context: #829 lets an administrator set `Approval:MinimumPolicy`. A bot stores its own policy, and three places read
that row: the factory's approval pass, every plugin provider (which picks the tool *shape* - gated or ungated), and
the draft-approval gate at `GroupChatOrchestrator.cs:901`. #584 shipped the same feature for Turbo Mode by clamping
only the API response and left the run untouched, so a floor could be displayed but not enforced.
Decision: one clamp, computed where the run starts (`ApprovalPolicyFloor.Effective`, `RuntimeAgentFactory.cs:142`), and
consumers receive the resulting value instead of the entity: `IBotPluginProvider.CreateTools` and
`CreateTurboModeTools` now take an `ApprovalPolicy`, so the stored row is not reachable from a provider at all and the
compiler proves no stale read comes back. The stored value is never rewritten, which is what lets deleting the key
restore what the owner had chosen.
Consequences: the 9 plugin providers and their test doubles had to follow the signature; a new provider cannot opt out of the
floor, and cannot bind a plugin to a policy the administrator forbade. Revisit only if a provider ever needs another
field of `BotDefinition` - then pass both, and keep the policy parameter the only policy any of them can see.

Added in #852, same fail-closed rule one level down: a **missing configuration source** is not "no floor". `Resolve`
returns the restrictive answer when it has no source to read, because the seams that take `IConfiguration` as an
optional parameter or from a service provider can end up with none, and not knowing the floor is not the same as a
floor that says nothing. An install genuinely without a floor is expressed by a configuration that omits
`Approval:MinimumPolicy`, which keeps returning `NoFloor`. Tests that want that state say so with
`TestConfiguration.NoFloor()` instead of dropping the argument.

Added in #853, the boundary this clamp can actually hold. Line 14's "cannot bind a plugin to a policy the administrator
forbade" was incomplete: `skipPermissions` on a CLI-agent plugin is also administrator-authored, and it turns approvals
off *inside the child process*, so a bot at a gated policy could still run unapproved actions there. Both values live in
the same trust domain, so the rule is simply the stricter one wins: the flag is passed only when the effective policy is
`None`, and a suppressed opt-in logs a warning naming the plugin. What the floor still cannot do is police a CLI it has
already launched without that flag - `agy` and friends keep their own approval settings, and an `agy` started by some
other route is outside Asterly's reach. The floor governs Asterly's prompts and the arguments Asterly itself builds;
that is the honest scope, and re-check it before claiming more.
