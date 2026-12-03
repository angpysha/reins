---
name: test-local-api
description: Exercise the running local server per AC with api-local-test (mcp2cli). Load when the change touches a backend or API.
applies_to: [test]
---

# Local API testing (backend)

For backend/API changes, use the **`api-local-test`** skill (mcp2cli) to exercise the
**running local server** against each AC — point it at the app's OpenAPI/GraphQL/MCP endpoint,
call operations, and capture `--json` responses in the TEST report (map calls → `AC-N`). This
complements, not replaces, the automated suite behind the test gate. Skill:
the skill file in your agent folder.
