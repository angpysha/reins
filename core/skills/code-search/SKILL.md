---
name: code-search
description: >-
  Codebase discovery in layers for all agents: map slice (orientation), Serena query (symbols,
  references), ast-grep structural, Grep/Glob/Read fallback, semantic search as leads only. A
  labelled degraded mode replaces "stop". Use before claiming code exists, during /pipeline-adapt
  stack detection, and when grilling/domain-modeling cross-checks the repo.
disable-model-invocation: true
---

# Code Search — layers

**Always follow this order** when exploring a repo, answering "does X exist?", stack detection,
or cross-checking user claims against code (spec 014 FR-057 to FR-063). Configuration:
`pipeline.manifest.json` → `code_intel.map.*` (the map) and `code_search.primary` (the `query`
provider, default `serena`; `code_search.alternates` lists the semantic sources).

| Priority | Layer | Provider | Use it for |
|----------|-------|----------|-----------|
| **1** | **map slice** | codebase-memory-mcp via `reins map build` (or the labelled fallback) | orientation: files, symbols, direct callers, dependents of the task's files |
| **2** | **query** | Serena MCP (best effort per host) | symbols, definitions, references, overviews |
| **3** | **structural** | ast-grep CLI | syntax-shaped patterns, works on every host |
| **4** | **fallback** | Grep, Glob, Read | always available |
| **5** | **semantic** | codesearch, mcp-codebase-search | "where is the code that does X?" when no name is known; **leads only** |

## Layer 1 — map slice

For an implement card the brief names `_code_agent/<session>/runs/<key>/map-slice.md`. Its
front matter says which provider made it, `map_commit` against `head_commit`, `stale`,
`approximate: true` and `truncated`. Read Callers and Dependents before you edit a file. It
resolves names, not types: interface calls and same-named locals can be wrong or missing.
`provider: fallback` means no map exists: the slice is a word search (files only, no callers).
In a workspace of several repositories each repo has a map of its own. The slice is about the repo of the card, then
about what it uses of the repos it depends on; callers in other repos are not listed. Search those repos yourself, by
their folders: a search tool in the workspace folder skips a repo that the workspace's `.gitignore` names.
A slice is orientation. It is never evidence for changing a public signature or deleting a
symbol (FR-061): confirm with a live `query` or `structural` lookup and record which.

## Layer 2 — query (Serena)

Symbol-level tools backed by language servers (install: `skills/serena-install`).

| Need | Serena tool |
|------|-------------|
| Outline of a file / module | `get_symbols_overview` |
| Find a class/function/method by name path | `find_symbol` (`include_body` only when needed) |
| Who uses it? (dedupe, impact) | `find_referencing_symbols` |
| Text / regex across the repo | `search_for_pattern` |
| Locate files | `find_file`, `list_dir` |

Workflow: overview → `find_symbol` → read only the bodies you need → `find_referencing_symbols`
before changing a signature. Cite **file paths + symbol names**.

## Layers 3 and 4 — structural and fallback

`ast-grep` for patterns by syntax. Otherwise Glob (names) → Grep (exact symbols/strings) → Read (narrowed files).

## Layer 5 — semantic (leads only)

Use when the concept is known but the symbol name is not. A hit is a lead: confirm it with
layer 2, 3 or 4 before you cite it as evidence.

```bash
codesearch index .                  # offline, vector + BM25; see skills/codesearch-install
npm install -g @teknologika/mcp-codebase-search && mcp-codebase-ingest --path . --name <project-name>
```

The human picks one provider (or none, the default) in the setup step; with a fresh index `reins step next` lists
its hits as `[semantic]` leads in "Possible existing code", and `reins semantic search "<question>"` runs one search
(`--json` for a machine answer). Cite a semantic hit as evidence only with `confirmed_by: exact | map | query |
structural` and a `file:line` that exists; `step done` refuses evidence that rests on it alone.

Switching the `query` provider: `reins update --code-search codesearch` (or `mcp-codebase-search`).

## Degraded mode — labelled, never "stop"

When a layer is missing (`reins verify` lists languages with no map or query coverage;
the run record says `query: unavailable`), state **DEGRADED MODE** once, keep working with the
layers that remain, and cite the search you ran (command and hit paths) for each structural
claim. A public signature change or symbol removal with no `query` is confirmed by a
whole-project word search for the name, and you say that this was the confirmation.

---

## Dedupe Ticket — hard rule

Before adding **any** new file, module, class, function, or helper, produce a **Dedupe Ticket**
(intent, 2–4 queries, top ≤5 matches with paths, decision `reuse | extend | new`, rationale).
With Serena: `find_symbol` for candidate names + `search_for_pattern` for the concept +
`find_referencing_symbols` on the best match.

## Adapt / stack-selector

During `/pipeline-adapt` (after `PROJECT.md` intake):

1. **query (Serena)** — `list_dir` / `get_symbols_overview` on top-level modules for languages + layout
2. **Semantic** — stats / hits as leads
3. **Filesystem globs** — `*.csproj`, `pubspec.yaml`, `Package.swift`, …
4. **`PROJECT.md` Stack** — primary on greenfield

Record the source used: `serena` | `codesearch` | `mcp-codebase-search` | `filesystem` | `project-brief`.

## Constraints

- Cite paths; do not dump large files into chat.
- All MCP backends run locally — no code leaves the machine.
