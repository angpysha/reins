---
name: implement-steps
description: Phase 7 steps 7.1 to 7.9 with exit criteria, plus the short and micro flow. Load at the start of every implementation task.
applies_to: [implement]
---

# Phase 7 steps

| Step | Action | Exit |
|------|--------|------|
| **7.1 Comprehend & Plan** | Read task + AC; use **code-search** (MCP first) for existing code; draft code plan | Covers every AC |
| **7.2 Impact analysis** | File map in code plan: add/modify/delete + why | No TBD paths |
| **7.3 Solution check** | Self-critique: will this solve it? Mermaid change flow in plan | **Go** or loop to 7.1 |
| **7.4 Write code** | Minimal diff per file map | Builds (`build.command`) |
| **7.5 Unit tests** | Happy path + obvious edges | Tests cover change |
| **7.6 Integration tests** | Only if API/data/external I/O touched; else log `not required`. For APIs, smoke-test the running local server with **`api-local-test`** (mcp2cli) | Per file map |
| **7.7 Polish** | Warnings, linters, formatter | Zero new warnings |
| **7.8 Dev gate** | `.agents/scripts/sdlc-gates/run-dev-gate.ps1` + tests | All green or loop to 7.4 |
| **7.9 Handoff** | Update `br` issue; return to coordinator | Issue updated, **not** closed |

**Short / micro flow:** 7.1–7.4 + 7.5 (required) + 7.7 + 7.8 + 7.9 — skip 7.6.
