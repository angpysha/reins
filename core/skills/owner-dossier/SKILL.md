---
name: owner-dossier
description: Format of the feature dossier (`dossier.md`) and the knowledge check that must accept it. Load before writing or updating the dossier.
applies_to: [owner]
---

# Feature dossier

`dossier.md` lives in the feature directory, beside `spec.md`, and is committed with the feature.
Refer to documents by path and section; do not copy them.

## Sections

Level-2 headings, in this order:

| Heading | Content |
|---|---|
| `## Request` | the request in the human's words |
| `## Goal and scope` | the goal; what is out of scope |
| `## Coverage` | one item per expected id (below) |
| `## Decisions and preferences` | in-scope memory entries, by id |
| `## Prior work` | prior-work verdicts |
| `## Open questions` | open questions, the `unknown` items among them |
| `## Risks` | risks |
| `## Sources` | content hashes, written by the tool |

## Coverage items

The tool computes the expected ids from the files, never from the dossier:

- `FR-###` and `SC-###`: list items of `spec.md` that start with the bold id.
- `AS-<story>.<n>`: numbered item `n` under **Acceptance Scenarios** of `### User Story <story>`.
- `T###`: task items of `tasks.md`, once that file exists.

Write one list line per id, `- <id>: <text>`:

- **Covered**: one line in your own words. `- FR-004: the reviewer may never write the verdict it assesses`
- **Unknown**: the text starts with `unknown`, with the reason. `- AS-2.1: unknown: does "approved" include warnings?`
- **Missing**: no line, or an empty text. The check refuses and names the id.

Never guess to avoid an `unknown`.

## Check

```
agentic-tool owner check                  # accepted | refused (missing ids) | stale
agentic-tool owner check --write-hashes   # record the hashes of spec.md, plan.md, tasks.md in ## Sources
```

Run the check after every dossier change. Run `--write-hashes` only once the dossier covers the
current files. The dossier is stale when one of those files changed, appeared or disappeared since
the hashes were recorded: update the coverage for the changed parts, write the hashes again, re-run.
Exit code 0 is accepted; 1 is refused or stale; 2 is a usage error.
