# 0020 HKLM machine policy
Status: accepted
Date: 2026-12-22
Context: Issue 584 requests policy that a standard user cannot edit; PR 901 adds the ProgramData source but excludes registry/GPO. The loader is `src/Asterly.Api/Orchestration/MachinePolicy.cs`.
Decision: Read `HKLM\SOFTWARE\Policies\Asterly` using the existing configuration key names. Accept only `TurboMode:Allowed` (`REG_DWORD` 0/1), `Approval:MinimumPolicy` (`REG_SZ`), and `Plugins:Mcp:AllowedCommands` (`REG_MULTI_SZ`). Layer registry after ProgramData and before user settings; fail closed on unknown values or unsupported types.
Consequences: Registry policy can be deployed through local policy or GPO and wins over `policy.json`; any new value requires an enforcement pin and managed-settings coverage before it can be accepted.
