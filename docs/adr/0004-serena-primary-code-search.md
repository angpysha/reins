# Serena as primary code-search MCP; codesearch and mcp-codebase-search as alternates

Agents need exact symbol navigation (definitions, references) for dedupe tickets and impact
checks more often than fuzzy semantic hits. Serena provides language-server–backed symbol tools
for Cursor (`--context ide`) and Claude Code (`--context claude-code`). It becomes
`code_search.primary` by default; codesearch (offline semantic) and mcp-codebase-search stay
selectable (`--code-search`) and documented as priority-2 alternates. MCP config writes are
add-only so user-tuned server entries survive updates.

**Status**: accepted
