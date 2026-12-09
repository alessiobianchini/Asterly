# Decision log

One short note per decision that is not obvious from the code. Purpose: room memory is compacted, so durable choices
must live in the repository. Keep each note under 15 lines. Do not rewrite an old note: add a new one that supersedes
it and set the old status to `superseded by NNNN`.

File name: `NNNN-slug.md`. Template:

```
# NNNN Title
Status: accepted | superseded by NNNN
Date: YYYY-MM-DD
Context: the problem and the evidence (file:line, issue, PR).
Decision: what was chosen.
Consequences: what it costs, what it rules out, how to revisit it.
```

Who may decide what is in the "Decisions" table of `AGENTS.md`.
