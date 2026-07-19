# Spec Kit Catalog (this branch)

Branch: `ai-pipleine-refactor`  
Active feature pointer: `.specify/feature.json` → `005-stable-flow-observability`

| ID | Directory | Purpose | Status |
|----|-----------|---------|--------|
| 001 | `001-docs-agents-speckit` | Migration: Spec Kit canonical; doc/agent drift | Draft / planned |
| 002 | `002-pipeline-sdlc` | As-is 10-phase SDLC | As-is capture |
| 003 | `003-agentic-tool` | As-is + code install/apply/sync/verify | As-is capture |
| 004 | `004-lanes-checkpoints` | As-is lanes + checkpoints | As-is capture |
| 005 | `005-stable-flow-observability` | **Core**: stable stack skills, sessions↔Spec Kit, lane human-confirm, preflight | Draft — prioritize |
| 006 | `006-observability-hooks-epic` | **Deferred**: tokens + **hooks for separate agents** (enriches UI later) | Deferred |
| 007 | `007-basic-session-ui` | **Separate**: basic local UI (sessions, checkpoints, agent data) | Draft — separate |
| 008 | `008-install-wizard` | **Separate**: wizard to install/verify full toolchain + packs | Draft — separate |

Constitution: `.specify/memory/constitution.md` (v1.0.0)

Session for 005: `_code_agent/20260719-stable-flow`

Suggested dependency order when prioritizing: **008** (wizard) and/or **005** (stability) → **007** (basic UI) → **006** (tokens/hooks).
