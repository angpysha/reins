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
| `## Request` | the request in the human's words (required) |
| `## Goal and scope` | the goal; what is out of scope (required) |
| `## Coverage` | one item per expected id (below) (required) |
| `## Decisions and preferences` | in-scope memory entries, by id, with their meaning |
| `## Prior work` | prior-work verdicts |
| `## Open questions` | open questions, the `unknown` items among them |
| `## Risks` | risks |
| `## Sources` | content hashes, written by the tool |

## Coverage items

The tool computes the expected ids from the files, never from the dossier:

- `FR-###` and `SC-###`: list items of `spec.md` that start with the bold id.
- `AS-<story>.<n>`: numbered item `n` under **Acceptance Scenarios** of `### User Story <story>`.
- `T###`: task items of `tasks.md`, once that file exists.
- Memory entry ids: every accepted, not superseded `decision`, `preference` and `open_question` of project scope, or of feature scope for this feature. The dossier is committed and memory is not, so write the meaning, not just the id: `- dec-0007: sessions expire after 30 minutes`.

Write one list line per id, `- <id>: <text>`:

- **Covered**: one line in your own words. `- FR-004: the reviewer may never write the verdict it assesses`
- **Unknown**: the text starts with `unknown`, with the reason. `- AS-2.1: unknown: does "approved" include warnings?`
- **Missing**: no line, or an empty text. The check refuses and names the id.

Never guess to avoid an `unknown`. Keep the dossier within its line budget (200 lines; `## Sources` does not count): over budget is flagged.

## Check

```
agentic-tool owner check                  # accepted | refused (missing ids) | stale
agentic-tool owner check --write-hashes   # record the hashes of spec.md, plan.md, tasks.md and each id in ## Sources
```

Run the check after every dossier change. Run `--write-hashes` only once the dossier covers the
current files. The dossier is stale when one of those files changed, appeared or disappeared since
the hashes were recorded: update the coverage for the changed parts, write the hashes again, re-run.
A missing or empty `Request`, `Goal and scope` or `Coverage` is refused. When a source changed, the `stale:` line names the changed, new and removed ids: update only those.
Prior-work hits are not checked yet; the check prints a notice.
Exit code 0 is accepted; 1 is refused or stale; 2 is a usage error.
