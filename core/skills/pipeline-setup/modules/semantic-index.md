# pipeline-setup: semantic index (detail)

Read this module at step 8 of `SKILL.md`. The rules of `SKILL.md` apply: show the exact command, wait for the yes, record the answer.

## What to show

The human picks one provider, or none. Show these three lines as they are:

- `codesearch`: a local Rust binary (flupkede/codesearch). Offline, vector plus full-text search, its default embedding model.
- `mcp-codebase-search`: an npm package (`@teknologika/mcp-codebase-search`). Offline, its default embedding model.
- `none` (the default): no semantic layer. Candidates stay full-text.

There is no model choice: each provider runs with its default model. The semantic layer gives **leads only**: `step next` lists them as `[semantic]` next to the full-text candidates; a lead is never accepted as evidence until an exact `file:line` confirms it.

## Steps

1. Ask which one. Record `reins setup record --step semantic --answer none|codesearch|mcp-codebase-search --recommended "<your advice>"`. `none`: stop here, mark the step `skip`.
2. Run `reins tools check` (read-only). Find the provider's line. If it is not ok, show its install line for this OS. Run it only after a yes; `codesearch` is installed by the `codesearch-install` skill, `mcp-codebase-search` by `npm install -g @teknologika/mcp-codebase-search`. If the human declines, set nothing and mark the step `skip` with that install line as the next command.
3. Run `reins semantic use <provider>` (it sets `code_intel.semantic.provider` in `pipeline.manifest.json`).
4. Ask once, saying that indexing a large project can take minutes. Record `--step semantic-build`. On yes run `reins semantic build`; show its output (provider, version, model when the provider reports it, commit). `codesearch` keeps its index in `.codesearch.db/` inside the project: the build adds that folder to `.gitignore`.
5. Run `reins semantic status` and show it. `fresh` is `ok`; `not built`, `stale` or `unavailable` is `fail` with `reins semantic build` as the next command.

Never run a provider's own `setup`, `serve`, `mcp`, `clear`, `hooks` or config verbs; the tool refuses them. To go back: `reins semantic use none` after a yes.
