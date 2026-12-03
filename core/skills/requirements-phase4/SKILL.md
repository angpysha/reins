---
name: requirements-phase4
description: Phase 4 requirements doc (REQ path, required sections, mermaid diagram). Load when you write or update the REQ document.
applies_to: [requirements]
---

# Phase 4 — Requirements

Write the requirements doc to the **session folder** (coordinator provides `{session}`):

```text
_code_agent/{session}/artifacts/sdlc/requirements/REQ-{id}-{slug}.md
```

Mirror manifest naming (`artifacts.requirements`) under `artifacts/sdlc/requirements/`.

- Meta, Problem Statement, Scope (in/out)
- Functional Requirements (`FR-N`)
- Acceptance Criteria (`AC-N`)
- **Edge Cases** section (from grilling)
- Open Questions (status: resolved / blocking / deferred)
- A **mermaid** user-flow or context diagram (mandatory)
- For **HTTP/GraphQL/gRPC**: FR/AC must cover operations, payloads, auth, errors
  (feeds contract skills in Phase 5 — BA does not write OpenAPI/GraphQL/proto)

Template: `templates/requirements.md`
