# pipeline-setup: semantic index (detail)

Read this module at step 8 of `SKILL.md`. The rules of `SKILL.md` apply: show the exact command, wait for the yes, record the answer. One rule is stricter here: the index build is run by the human, by hand, in their own terminal. The agent shows the command and waits; it never runs it.

## What to show

The human picks one provider, or none. Show these three lines as they are:

- `codesearch`: a local Rust binary (flupkede/codesearch). Offline, vector plus full-text search, its default embedding model.
- `mcp-codebase-search`: an npm package (`@teknologika/mcp-codebase-search`). Offline, its default embedding model.
- `none` (the default): no semantic layer. Candidates stay full-text.

There is no model choice: each provider runs with its default model. The semantic layer gives **leads only**: `step next` lists them as `[semantic]` next to the full-text candidates; a lead is never accepted as evidence until an exact `file:line` confirms it.

## Steps

0. Run `reins semantic coverage` and show its output **before** the question: the languages of this project (file counts) and, for each provider, the ones it does not index. Say plainly that a provider with a WARNING gives no leads for those files. `codesearch` does not index F#; `mcp-codebase-search` lists TypeScript, JavaScript, Python, Go, Java, C# (its README); other languages show as "not verified". The human decides with that in front of them.
1. Ask which one. Record `reins setup record --step semantic --answer none|codesearch|mcp-codebase-search --recommended "<your advice>"`; the tool adds the chosen provider's language WARNING to the record itself. `none`: stop here, mark the step `skip`.
2. Run `reins tools check` (read-only). Find the provider's line. If it is not ok, show its install line for this OS. Run it only after a yes; `codesearch` is installed by the `codesearch-install` skill, `mcp-codebase-search` by `npm install -g @teknologika/mcp-codebase-search`. If the human declines, set nothing and mark the step `skip` with that install line as the next command. 
3. Run `reins semantic use <provider>` (it sets `code_intel.semantic.provider` in `pipeline.manifest.json`).
4. Run `reins semantic status` and show it (read-only; it never builds). It looks for an index that already exists, built by reins or outside it (a `.codesearch.db` made earlier, an `mcp-codebase-search` codebase ingested under some name), through the provider's own read calls, and says which basis the verdict rests on. Act on the `semantic index:` line (or `state` of `--json`, and its `setup_action`):
   - `fresh` (`setup_action: skip-existing`): tell the human the index exists and is fresh, with the basis line. Do not ask for a build. Record `reins setup record --step semantic-build --answer skip-existing --reason "existing index fresh"`; the setup outcome is `semantic-build=skip(existing)`. When the index was built outside reins, status writes the reins stamp itself (it says so), so the leads work.
   - `stale`, `exists, freshness unknown` or `absent` (`setup_action: manual-build`): say which state and why (the basis line). Run `reins semantic build --print` and show its lines as they are: the command for this OS with the project path. Say that a large project can take more than 8 minutes and 3 GB of memory, that it has no time limit in the human's terminal, and that you wait. Record `--step semantic-build --answer yes` when they agree to run it, `no` when they decline (mark the step `skip`, next command `reins semantic build --print`). Do not run the printed command, `reins semantic build`, or any provider indexer yourself, not even after a yes: the yes is for the human to run it.
5. When the human says it is done, run `reins semantic status` again and show it. `fresh`: record `--step semantic-build --answer done`, step `ok`. Any other state: `fail` with `reins semantic build --print` as the next command (or say the build failed and ask what the terminal printed). Never wait out a build yourself and never poll for it.

`reins semantic build` without `--print` stays for the human's own use in a terminal (it has no time limit: it runs until the provider exits, says that it is running and stops on Ctrl+C); the setup agent does not use it. `codesearch` keeps its index in `.codesearch.db/` inside the project; status adds that folder to `.gitignore` when it writes the stamp.

Never run a provider's own `setup`, `serve`, `mcp`, `clear`, `hooks` or config verbs; the tool refuses them. To go back: `reins semantic use none` after a yes.
