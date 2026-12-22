---
name: implement-evidence
description: "Evidence block of an implement or diagnose handoff (spec 014 FR-051 to FR-056). Load when the card says Work kind fix, or when your handoff cites a file:line or a symbol."
applies_to: [implement]
---

# Evidence (`evidence` in the handoff)

The card's `Work kind` line says how much proof the handoff needs:

- `fix`: a complete block. `step done` refuses it without one.
- `feature`, `refactor`, `docs`: no block is required. If you cite a `file:line` or a symbol anyway, it is checked.
- No kind on the card (the line says "work_kind unknown"): the task is treated as **not** `fix`. If it is a bug fix, say so to the human; do not add a `fix` claim yourself.

## A `fix` task

Diagnose before you patch. A card marked `DIAGNOSE run` is read-and-run only: change **no tracked file**; `step done` refuses the run if one differs. Put the diagnosis in the handoff. The implement run that follows reuses and extends it.

The block is the top-level `evidence` object of the handoff (data-model.md; `outputs.evidence` is read too, and the top-level one wins):

```json
"evidence": {
  "symptom": "what the user or test sees",
  "reproduction": "the command or steps that show it, and what they print",
  "cause": [ { "file": "src/Core.fs", "line": 2, "symbol": "resolvePlaced" } ],
  "mechanism": "why that code produces the symptom",
  "ruled_out": ["what else it could be, and how you excluded it"],
  "blast_radius": { "items": ["src/Use.fs:2"], "found_by": "query | structural | map | fallback" },
  "test": { "before_fail": true, "after_pass": true, "ref": "Core.zero" },
  "citations": ["src/Use.fs:2"]
}
```

`cause` may also be one `"file:line"` string; `alternatives_ruled_out` is accepted for `ruled_out`; `test` may be `{ "none_reason": "why no test is possible" }`.

- Each `cause` item is `file:line` or `{file, line, symbol}`: a project-relative path to code that exists now. A diagnose run needs symptom, reproduction, cause, mechanism and `ruled_out`; the implement run adds `blast_radius.found_by` and a `test` (`ref`, or `none_reason`). `reproduction` is an E2 addition to the data-model list: how to see the symptom before the fix.
- `step done` refuses: a missing field, a cited file or line that does not exist, and a symbol that is absent from the code map. A refusal counts as an attempt. At the cap the run goes to the human with your refused evidence; nothing more is dispatched.
- A symbol you are adding in this change is not in the map: cite the existing code as `file:line`, not the new name.

## Where the symbols were looked up

- With a built, fresh code map, a symbol must be in it.
- With a stale map, the working tree decides, and the run is labelled `map_stale`.
- With **no map**, a symbol is checked by a word search of the files. The run is labelled `fallback`; `runs --report` and the review package say so.
- `blast_radius.found_by: map` or `fallback` is not enough to change a public signature or delete a symbol (FR-061): confirm with a live `query` or `structural` lookup and record which.

- A `[semantic]` lead (from the brief or `reins semantic search`) is never evidence by itself. Confirm it with an exact search and cite the confirmed `file:line`; if a citation object keeps `"source": "semantic"` it needs `"confirmed_by": "exact | map | query | structural"`. `blast_radius.found_by: semantic` is refused (`semantic_only`), and a semantic citation without `confirmed_by` is refused (`unconfirmed_semantic`).

These checks show that your citations exist. They do not prove that the diagnosis is right (FR-056); the reviewer checks the mechanism.
