# 0020 HKLM machine policy
Status: accepted
Date: 2026-12-22
Context: Issue 584 requests machine policy that a standard user cannot edit. PR 901 proposed `%ProgramData%\Asterly\policy.json`, but the application did not verify the file or directory owner and DACL; a standard user could create an untrusted source and loosen a restriction.
Decision: Use only `HKLM\SOFTWARE\Policies\Asterly`. Accept `TurboMode:Allowed` (`REG_DWORD` 0/1), `Approval:MinimumPolicy` (`REG_SZ`), and `Plugins:Mcp:AllowedCommands` (`REG_MULTI_SZ`). Layer the registry values before user settings and pin them; fail closed on unknown values or unsupported types. Do not load the ProgramData policy file unless its owner and DACL can be validated.
Consequences: Registry policy can be deployed through local policy or GPO. Tests inject typed registry values and do not verify a live registry/GPO deployment. Any new value requires an enforcement pin and managed-settings coverage before it can be accepted.
