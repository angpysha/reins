# Research: Preserve User Overlays on Tool Update

**Feature**: `012-preserve-user-overlays`  
**Date**: 2026-08-16

## Decision 1: Root causes of the wipe bug

**Decision**: Treat three distinct wipe vectors as in-scope:

1. **`apply` agents** — enabled agents are copied with `copyFileIfExists` with **no** hand-added / user-preserve gate (unlike skills).
2. **`apply` rules** — `recCopyDirectory` of core/pack rules overwrites `.agents/rules` wholesale.
3. **`sync` host projection** — `Copy-Tree` on non-robocopy platforms **deletes destination children** then copies from `.agents`, destroying host-only user skills/agents under `.cursor/` (etc.). Robocopy `/E` also does not protect extras that only exist on the host side when later operations assume mirror semantics.

Skills already skip non-owned names and block `.hand-added` collisions without `--force`, but unmarked user skills only in the host tree, custom agents, hooks, and rules remain unprotected — matching the reported bug.

**Rationale**: Spec FR-002 / FR-010; code inspection of `Apply.fs` + `scripts/lib/PipelineScripts.ps1`.

**Alternatives considered**:
- Document “always put skills in `.agents` with `.hand-added`” only — rejected (does not fix agents/hooks; easy to miss).
- Make sync symlink-only — rejected (multi-host / single-host copy paths still exist).

## Decision 2: What counts as user-created

**Decision**: An artifact is **user-created** if any of:

| Kind | User-created when |
|------|-------------------|
| Skill dir | Name **not** in package-owned set (alwaysSkills ∪ pack skills), **or** dir contains `.hand-added` |
| Agent file | Filename stem **not** in catalog-enabled/core agent set for this recommendation, **or** marked `.hand-added` sibling / explicit local marker, **or** (collision case) user chose preserve over catalog |
| Hook | Host hook config/files present under known hook paths (e.g. `.cursor/hooks.json`, `.cursor/hooks/`, Claude equivalent) that are **not** shipped by the catalog for this refresh |
| Rule | Rule file name **not** in package-owned rules for applied packs/core, **or** `.hand-added` |

Package-owned = what the current catalog refresh **intends to write**. Detection scans `.agents/` **and** detected host roots (`.cursor`, `.claude`, `.windsurf`) so host-only copies are listed.

**Rationale**: Spec Assumptions (“not only `.hand-added`”); FR-001/011.

**Alternatives considered**:
- Only `.hand-added` — rejected by spec.
- Content hash vs catalog — heavier; deferred; name/ownership is enough for v1.
- Preserve `## local overlay` agent sections only — useful complement for **owned** agent edits; do in addition when rewriting owned agents (Decision 5).

## Decision 3: Interactive ask + non-interactive default

**Decision**:

1. After detection, if the list is non-empty and stdin is a TTY: print grouped list (skills / agents / hooks / rules) and prompt: save user overlays? **`[Y/n]`** (default Y).
2. Non-TTY / CI: **no prompt**; behave as **Y** (preserve) unless flags say otherwise.
3. CLI flags (apply, and documented for refresh):
   - `--preserve-user` — force preserve (default when omitted)
   - `--discard-user` — discard all detected user overlays for this run (explicit opt-out)
   - Existing `--force` — allow overwriting **collision** items where user/catalog share a name **and** user chose catalog / discard path; keep current skill conflict semantics aligned

Do not invent a second meaning of `--force` that silently discards non-colliding user-only names; that requires `--discard-user`.

**Rationale**: FR-003/004/006/009; Human Review constitution for interactive disposal.

**Alternatives considered**:
- Always preserve with no ask — weaker than user request (“ask… default save”).
- Default discard in CI — rejected (SC-004).

## Decision 4: Stash-then-restore vs skip-write

**Decision**: Use **detect → (optional stash) → apply catalog writes with skip-write for preserved collisions → restore stash → sync with merge-preserve**.

- **User-only names** (not in catalog): never delete; sync must not remove them from host.
- **Collisions** (user wants preserve): stash copy before overwrite; skip catalog write for that path **or** write then restore from stash (restore-after preferred for simplicity if skip is harder for directory copies); verify byte-identity after.
- Stash location: `.agents/.overlay-stash/<utc-timestamp>/` with a small `manifest.json` listing relative paths + kinds. Delete stash on success; on failure keep stash and print restore instructions (FR-012).

**Rationale**: Spec edge cases (partial failure); one mechanism for skills/agents/hooks/rules.

**Alternatives considered**:
- Skip-write only without stash — fails if a later step deletes the tree.
- Git stash — rejected (may be unrelated dirty tree; not always a git repo intent).

## Decision 5: Owned agents with local customizations

**Decision**: When refreshing a **package-owned** agent file and preserve is on:

1. If the whole file is user-marked / user chose keep-on-collision → do not replace (Decision 4).
2. Else replace from catalog but **re-append** any existing `## local overlay` section (and do not strip pack overlay sections already managed by `appendOverlay`). Freehand edits outside `## local overlay` remain verify-drift (existing product rule); v1 does not invent a full 3-way merge.

**Rationale**: Aligns with `docs/reference/agentic-tool-spec.md` local overlay language; cheapest safe.

**Alternatives considered**: Full merge tool — out of scope. Never update owned agents — breaks catalog refresh (SC-005).

## Decision 6: Sync host preserve semantics

**Decision**: Change `Copy-Tree` / sync so that:

1. **Never delete** destination entries whose names are absent from source **if** they are classified user-created (or simply: never delete destination extras — merge copy). Prefer **merge copy**: update/overwrite files present in source; **do not** remove destination-only children.
2. Host-only user skills therefore survive sync even if never copied into `.agents` (still listed at apply time when scanning hosts).
3. Document that canonical home for pipeline skills remains `.agents/skills`; sync is projection, not a second catalog.

**Rationale**: FR-010; macOS path currently wipes destination (Decision 1).

**Alternatives considered**:
- Keep wipe but restore from stash after sync — works but more fragile; merge copy is simpler.
- Symlink always — breaks single-host copy mode expectations.

## Decision 7: Hooks scope for v1

**Decision**: v1 “hooks” = **host agent-hook configuration** that would be destroyed by refresh/sync if present under the project host folders and not package-owned:

- Cursor: `.cursor/hooks.json` and `.cursor/hooks/**` when present
- Claude/Windsurf: analogous paths if used by the project

Catalog today does not ship hooks into those paths; detection still lists them so a future catalog or accidental wipe cannot drop them without an explicit discard. Spec Kit `.specify/extensions.yml` hooks are **out of scope** (separate system; not overwritten by apply/sync today).

**Rationale**: User asked for hooks alongside skills/agents; bound to wipe path.

**Alternatives considered**: Observability hooks epic (006) — different feature; do not conflate.

## Decision 8: Implementation surface

**Decision**:

- New `OverlayPreserve.fs` in Agentic.Tool (detect, prompt, stash, restore, ownership helpers).
- Wire into `Apply.extractAssets` / `runApply` before copies; extend agent/rule copy paths.
- Flags + help in `Program.fs`.
- `PipelineScripts.ps1` `Copy-Tree` merge behavior; `sync-to-host.ps1` unchanged at call sites if Copy-Tree semantics fix the wipe.
- Update `docs/install.md` refresh section.

No new subcommand required (`apply` gains flags). Optional later: `agentic-tool overlays list`.

**Rationale**: Cheapest safe lane; single entrypoint users already run after tool bumps.

## Decision 9: Testing approach

**Decision**: Fixture directory under quickstart (or temp dir in manual test): seed user skill + custom agent + fake hooks.json; run `dotnet run -- apply` with `--preserve-user` and with `--discard-user`; assert hashes; run sync and assert host-only skill survives. Automate later if a test project exists; v1 accepts scripted manual verification per quickstart.

**Rationale**: Repo has limited automated CLI tests today; SC-001 still measurable.
