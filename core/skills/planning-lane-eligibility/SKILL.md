---
name: planning-lane-eligibility
description: Lane eligibility per lane (ids from agentic-tool lanes). Load when the coordinator asks you to confirm a lane.
applies_to: [planning]
---

# Lane eligibility

| Lane | TL action |
|------|-----------|
| **short** | Confirm eligibility when ALL hold: no API/data/infra/auth, unit-testable only — **do not** tag `flow:`; coordinator proposes + waits for human lane id |
| **micro** | Coordinator may skip formal plan — single inline task; TL review optional |
| **fast / full** | Full plan + traceability required |

If short eligibility fails, **escalate to full** (no override).
