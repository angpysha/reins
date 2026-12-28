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
- `T###`: task items of `tasks.md`, once that file exists. In a file rendered from `br` the `br` id of the line does as well.
- Memory entry ids: every accepted, not superseded `decision`, `preference` and `open_question` of project scope, or of feature scope for this feature. The dossier is committed and memory is not, so write the meaning, not just the id: `- dec-0007: sessions expire after 30 minutes`.

Write one list line per id, `- <id>: <text>`:

- **Covered**: one line in your own words. `- FR-004: the reviewer may never write the verdict it assesses`
- **Unknown**: the text starts with `unknown`, with the reason. `- AS-2.1: unknown: does "approved" include warnings?`
- **Missing**: no line, or an empty text. The check refuses and names the id.

Never guess to avoid an `unknown`. Keep the dossier within its line budget (200 lines; `## Sources` does not count): over budget is flagged.

## Check

```
reins owner check                  # accepted | refused (missing ids) | stale
reins owner check --write-hashes   # record the hashes of spec.md, plan.md, tasks.md and each id in ## Sources
```

Run the check after every dossier change. Run `--write-hashes` only once the dossier covers the
current files. The dossier is stale when one of those files changed, appeared or disappeared since
the hashes were recorded: update the coverage for the changed parts, write the hashes again, re-run.
A missing or empty `Request`, `Goal and scope` or `Coverage` is refused. When a source changed, the `stale:` line names the changed, new and removed ids: update only those.
Prior-work hits are not checked yet; the check prints a notice.
Exit code 0 is accepted; 1 is refused or stale; 2 is a usage error.

## Unknowns

For every `unknown` in the dossier, in this order:

1. `reins recall --before-ask "<question>"`: an in-scope `decision` or `preference` may already answer it. Cite it as `entry:<id>`.
2. If recall does not answer, ask the human, once, through the coordinator. Do not guess.
3. Record the answer: put it in the handoff `memory[]` as a `decision` (or `preference`) entry, replace the `unknown:` text of that id in the dossier with the answer in your own words, run `reins owner check --write-hashes`.

You do not mark an unknown "accepted": only the human does (`reins owner accept-unknown <session> <id> --reason TEXT`, a human-only command). Your handoff is refused while an `unknown` is open and not accepted.

## Assessment

Your owner step has a gate (`owner_gate` on the card: `spec`, `plan`, `tasks` or `final`). Put the assessment in the handoff as `outputs.assessment`:

```json
{
  "gate": "tasks",
  "scenarios": [
    {"id": "AS-1.1", "status": "met", "evidence": "src/Login.fs:42"},
    {"id": "AS-1.2", "status": "not met", "evidence": "no task or test covers an expired link"},
    {"id": "AS-2.1", "status": "not verifiable yet", "evidence": "needs the implementation; no code yet"}
  ],
  "drift": {"asked_but_absent": ["password reset"], "present_but_not_asked": []},
  "verdict_read": {"round": 1, "verdict": "approved"}
}
```

- One row for every acceptance scenario id of `spec.md` (the tool reads them; a missing or extra id refuses the handoff). Status is exactly `met`, `not met` or `not verifiable yet`.
- `evidence` is one line: a path, a test name or `file:line`; for `not verifiable yet`, what is missing. Keep it short: the handoff has a token budget.
- `drift` lists scope in both directions: asked but absent, and present but not asked. Use empty lists when there is none.
- `verdict_read` only at the final gate: read the verdict file named on the card (`Review verdict to read`) when it exists, and write its `round` and `verdict`. When it does not exist yet, write `{"round": 0, "verdict": "none"}`. The tool compares it with the file. The verdict is the human's, not a reviewer's: use it as input, do not repeat it as your own.
- Judge the result against the spec, not against the implementer's summary. A scenario the plan, tasks or code leave out is `not met` at once; do not wait for the final gate.

The assessment is a recommendation. The tool refuses the handoff when `owner check` fails, when the dossier is `stale`, when an `unknown` is open and not accepted, or when the assessment is incomplete. It stores the accepted assessment per gate with the run records; you never write that file.

You are read-only: change nothing but `dossier.md`. A change you want (to the spec, plan, tasks or code) is a finding for the human: add it to the assessment as `"wanted_changes": [{"file": "specs/001-x/spec.md", "claim": "AS-1.2 has no expiry rule", "suggestion": "state the expiry"}]`. `claim` is required; the tool keeps the rows with the assessment and prints them on the gate card. The human triages them; you never apply them. `step done` refuses any changed file other than `dossier.md`, naming it.
