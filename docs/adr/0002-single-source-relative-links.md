# One `.agents/` copy, per-entry relative links into every IDE

Supporting Cursor and Claude Code (and Windsurf) at once used to mean either copies per host
(drift, duplicates) or whole-folder absolute links that swallowed host-only content (Spec Kit
`speckit-*` skills, user skills) into `.agents/`. We keep every catalog/user skill, agent and
rule once under `.agents/` and give each host **one relative symlink per entry**
(`.claude/skills/x -> ../../.agents/skills/x`). Relative links survive clones/moves and can be
committed; per-entry links leave host-only entries untouched. Sync never deletes anything but its
own stale links; a host copy that differs from `.agents/` is kept with a warning. Windows without
symlink privilege falls back to junctions (dirs) / copies (files).

**Status**: accepted
