# Spec Kit Catalog (this branch)

Active feature pointer: `.specify/feature.json` → `013-speckit-design-context`

| ID | Directory | Purpose | Status |
|----|-----------|---------|--------|
| 001 | `001-docs-agents-speckit` | Migration: Spec Kit canonical; doc/agent drift | Draft / planned |
| 002 | `002-pipeline-sdlc` | As-is 10-phase SDLC | As-is capture |
| 003 | `003-agentic-tool` | As-is + code install/apply/sync/verify | As-is capture |
| 004 | `004-lanes-checkpoints` | As-is lanes + checkpoints | As-is capture |
| 005 | `005-stable-flow-observability` | **Core**: stable stack skills, sessions↔Spec Kit, lane human-confirm, preflight | Implemented |
| 006 | `006-observability-hooks-epic` | **Deferred**: tokens + **hooks for separate agents** (enriches UI later) | Deferred |
| 007 | `007-basic-session-ui` | **Separate**: basic local UI (sessions, checkpoints, agent data) | Implemented |
| 008 | `008-install-wizard` | **Separate**: wizard to install/verify full toolchain + packs | Draft — separate; setup agent (FR-009–FR-017) in progress: `/pipeline-setup` skill and `reins setup detect\|record\|summary` built, Windows and live host runs open |
| 009 | `009-pipeline-flow-refresh` | Lane workflows, dashboard, Spec Kit readiness | Implemented |
| 010 | `010-speckit-branch-format` | Branch-format preset/skill + `packages.yml` / `agentic-tool speckit-packages` | Implemented |
| 011 | `011-speckit-tasks-beads` | Beads-first tasks presets (`br` graph, render, grill, implement sync) | Implemented |
| 012 | `012-preserve-user-overlays` | Preserve user skills/agents/hooks across tool update | Implemented |
| 013 | `013-speckit-design-context` | Spec Kit extension: architecture scan, ADRs/RFCs, readonly critique hooks | Implemented |
| 014 | `014-dynamic-agent-dispatch` | Discovered lanes, role registry, engine-driven step cards, isolated agent briefs | Implementing — 6 open (Windows and live runs) |
| 015 | _(no directory yet)_ `lean-spec-kit` | Smaller Spec Kit artifacts (volume, per 014 FR-050) | Planned |
| 016 | `016-session-memory` | Typed memory from session/run handoffs and from existing Claude Code / GitHub Copilot chats (import, human-accepted); recall before asking the human | Draft |
| 017 | `017-local-review` | Local PR-style agent–human review in its own session; verdict gates the lane. Feature owner role with a tool-checked dossier, independent of implementer and reviewer | Draft |
| 018 | `018-gate-learning` | Record every human gate decision with the agents' recommendations, sealed shadow predictions with agreement metrics, then automation gate by gate on evidence. Later, as its own session with no spec yet: a React/Tailwind dashboard for all projects | Implementing — stage 1 (decision records, `gates decisions`) built; T012, T013 and T015 done with stated gaps, T014 open (another session); stages 2 and 3 outlined, not started |
| 019 | `019-secret-leak-protection` | gitleaks at step done and pre-commit, built-in secret patterns in the Claude Code hooks, human-only allowlist | Implemented |

Constitution: `.specify/memory/constitution.md`

Suggested dependency order when prioritizing: **008** (wizard) and/or **005** (stability) → **007** (basic UI) → **006** (tokens/hooks).
