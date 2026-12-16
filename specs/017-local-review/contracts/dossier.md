# Contract: feature dossier and knowledge check

Spec: [spec.md](../spec.md) FR-013, FR-014, FR-016, FR-023, FR-024; SC-004, SC-005. Writer: the `feature-owner` agent. Reader: `agentic-tool owner check` (`Dossier.fs`).

## Location

`dossier.md` in the feature directory, beside `spec.md` (FR-024), committed with the feature. The feature directory is the one named by `.specify/feature.json` (`feature_directory`) unless `--feature DIR` is given.

## Sections (FR-013)

Level-2 headings, in this order. The tool parses the dossier into these sections. `Request`, `Goal and scope` and `Coverage` must be present and not empty: otherwise `owner check` refuses and names the section (`section: 'Goal and scope' is missing or empty`). The other sections may be empty. Beyond that the tool reads only the coverage items (below) and `## Sources`; the other text is for the owner and the human.

| Heading | Content |
|---|---|
| `## Request` | the request in the human's words |
| `## Goal and scope` | the goal; what is out of scope |
| `## Coverage` | one item per expected id (below) |
| `## Decisions and preferences` | in-scope memory entries by id (016), with their meaning in words |
| `## Prior work` | prior-work verdicts (016 FR-018) |
| `## Open questions` | open questions, the `unknown` items waiting for the human among them |
| `## Risks` | risks |
| `## Sources` | content hashes (below) |

The dossier refers to documents by path and section instead of copying them.

**Line budget (FR-024).** The dossier has the kind `dossier` in `artifact_lines` of the lane (`core/workflows/pipeline-short`, `-fast` and `-full`, limit 200; `spike` and `micro` have no owner). The lines of the file without the `## Sources` section count. The limit is read from the lane packages installed under `.specify/workflows`; when none declares it, or they disagree, it is 200. Like any artifact over its budget, an over-long dossier is flagged, not refused: `budget: dossier.md has N lines (without ## Sources), over the limit of L`; the result stays accepted when nothing else is wrong.

## Expected ids (FR-014)

Computed by the tool from the files, never from the dossier:

| Id | Source | Rule |
|---|---|---|
| `FR-###`, `FR-###a` | `spec.md` | a list item that starts with the bold id: `- **FR-001**: ...` (a mention in prose does not count) |
| `SC-###` | `spec.md` | the same, `- **SC-001**: ...` |
| `AS-<story>.<n>` | `spec.md` | numbered item `n` under `**Acceptance Scenarios**` in the section `### User Story <story> - ...`; story 2, item 3 is `AS-2.3`. A spec without such a list has none |
| `T###` | `tasks.md` | a list item `- [ ] T001 ...` or `- T001 ...`; only when `tasks.md` exists |

| entry id | `.agents/memory/` (016), loaded through `Memory.loadAll` | every `accepted` entry of type `decision`, `preference` or `open_question` that no accepted entry supersedes, with scope `project`, or scope `feature` and `scope_ref` equal to the feature directory name. Session scope is never expected. No memory directory gives none |

The summary prints `memory entries expected: N`. Because entries are machine-local and the dossier is committed, the line for an entry must carry its meaning in words: `- dec-auth-0007: sessions expire after 30 minutes`. A line with only the id again counts as missing.

Prior-work hits (016 FR-018) are not built yet: `owner check` skips them and prints `notice: prior-work hits are not checked yet`.

## Items

An item is a list line anywhere outside `## Sources`: `- <id>: <text>`. The separator after the id may be `:`, `-` or an em dash; the id may be bold.

- **Covered**: the text is not empty and does not start with `unknown`. It is one line in the owner's own words: `- FR-004: the reviewer may never write the verdict it assesses`.
- **Unknown**: the text starts with `unknown`, optionally with the reason: `- AS-2.1: unknown: does "approved" include warnings?`. Unknown counts as listed; the check prints how many there are and does not fail on them. Resolving them is FR-015.
- **Missing**: no line for the id, or an empty text. The check refuses and names every missing id.

If an id has several lines it is covered when any of them covers it. Ids the tool does not expect are ignored.

## Sources (FR-016)

```markdown
## Sources

- spec.md: sha256:<64 hex>
- plan.md: sha256:<64 hex>
- tasks.md: sha256:<64 hex>
```

The hash is SHA-256 of the file's UTF-8 text with CRLF read as LF. A file that does not exist yet has no line. Under the lines of `spec.md` and `tasks.md` the tool also writes one indented line per expected id of that file, `  - <id>: <8 hex>`: the first 8 hex digits of the SHA-256 of the text of that requirement, criterion, scenario or task line (the item line and its indented continuation lines, whitespace collapsed). `plan.md` stays file-level. These lines are not coverage items. The section is written by `agentic-tool owner check --write-hashes`, which replaces only this section and changes nothing else; the owner runs it once the dossier covers the current files.

The dossier is **stale** when a file's current hash differs from the recorded one, when a recorded file is gone, when a file exists that has no recorded hash (for example `tasks.md` written after the dossier), or when no hash is recorded at all. The check names each such file. When the dossier recorded per-id hashes for a file and its content changed, the line names the ids: `stale: spec.md (content changed) [changed: FR-002] [new: FR-007] [removed: SC-001]`; unchanged ids are not named. A dossier written before per-id hashes (file hashes only) is reported stale at file level. After editing, update the coverage lines of the named ids only, then record the hashes again.

## Result

| Output | Exit |
|---|---|
| `result: accepted` (every expected id covered or unknown, nothing stale) | 0 |
| `result: refused` (ids missing, `missing:` names them; or a required section missing or empty, `section:` names it) and/or `stale:` lines | 1 |
| `result: stale` (nothing missing, a source changed) | 1 |
| unusable arguments, no feature directory, no `spec.md`, `--write-hashes` without a dossier | 2 |

The check is read-only except for `--write-hashes`. A missing `dossier.md` is refused with every id missing.
