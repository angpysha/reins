> Note: the command is now `reins` (this record keeps the old name `agentic-tool`).

# Native `/pipeline-adapt` skill with strict parameters + `agentic-tool recommend`

"Run .agents adapt" was a free-form prompt: agents hand-wrote the recommendation JSON and could
invent packs, features or hosts. Adapt is now a native skill (`/pipeline-adapt`, same SKILL.md for
Cursor and Claude Code) with a fixed `key=value` parameter table; the recommendation is written
only by `agentic-tool recommend`, which validates against the catalog (packs, features,
hosts, tracker, PR type, lane) and `apply` re-validates before extracting. Unknown agent
names are allowed (warn + keep) so custom agents can be authored under `.agents/agents/`.

**Status**: accepted
