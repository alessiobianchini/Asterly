# 0002 No room wiki
Status: accepted
Date: 2026-12-08
Context: the Asterly Wiki is global (`/api/wiki`) and injected only when a user message contains `@wiki`; bots cannot
read it.
Decision: do not create a room wiki. Environment pitfalls go to the "Environment and known pitfalls" section of
`AGENTS.md` (pull request #258).
Consequences: revisit if the wiki becomes readable by bots (documentation issue #203).
