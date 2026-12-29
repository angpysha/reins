# Spec Kit Catalog (this branch)

Active feature pointer: `.specify/feature.json` → `013-speckit-design-context`

| ID | Directory | Purpose | Status |
|----|-----------|---------|--------|
| 001 | `001-docs-agents-speckit` | Migration: Spec Kit canonical; doc/agent drift | Draft / planned |
| 002 | `002-pipeline-sdlc` | As-is 10-phase SDLC | As-is capture |
| 003 | `003-agentic-tool` | As-is + code install/apply/sync/verify | As-is capture |
| 004 | `004-lanes-checkpoints` | As-is lanes + checkpoints | As-is capture |
| 005 | `005-stable-flow-observability` | **Core**: stable stack skills, sessions↔Spec Kit, lane human-confirm, preflight | Implemented |
| 006 | `006-observability-hooks-epic` | Token usage per session and agent. Taken over by 020 stage 2, which reads the logs of the hosts | Taken over by 020 |
| 007 | `007-basic-session-ui` | **Separate**: basic local UI (sessions, checkpoints, agent data) | Implemented |
| 008 | `008-install-wizard` | **Separate**: wizard to install/verify full toolchain + packs | Draft — separate; setup agent (FR-009–FR-017) in progress: `/pipeline-setup` skill and `reins setup detect\|record\|summary` built, Windows and live host runs open |
| 009 | `009-pipeline-flow-refresh` | Lane workflows, dashboard, Spec Kit readiness | Implemented |
| 010 | `010-speckit-branch-format` | Branch-format preset/skill + `packages.yml` / `agentic-tool speckit-packages` | Implemented |
| 011 | `011-speckit-tasks-beads` | Beads-first tasks presets (`br` graph, render, grill, implement sync) | Implemented; the link to `br` repaired, `reins` claims and closes the issues; open: a lane with a real model, Windows and Linux (T047) |
| 012 | `012-preserve-user-overlays` | Preserve user skills/agents/hooks across tool update | Implemented |
| 013 | `013-speckit-design-context` | Spec Kit extension: architecture scan, ADRs/RFCs, readonly critique hooks | Implemented |
| 014 | `014-dynamic-agent-dispatch` | Discovered lanes, role registry, engine-driven step cards, isolated agent briefs | Implementing — 6 open (Windows and live runs) |
| 015 | _(no directory yet)_ `lean-spec-kit` | Smaller Spec Kit artifacts (volume, per 014 FR-050) | Planned |
| 016 | `016-session-memory` | Typed memory from session/run handoffs and from existing Claude Code / GitHub Copilot chats (import, human-accepted); recall before asking the human | Draft |
| 017 | `017-local-review` | Local PR-style agent–human review in its own session; verdict gates the lane. Feature owner role with a tool-checked dossier, independent of implementer and reviewer | Draft |
| 018 | `018-gate-learning` | Record every human gate decision with the agents' recommendations, sealed shadow predictions with agreement metrics, then automation gate by gate on evidence. The dashboard for all projects is 020 | Implementing — stage 1 (decision records, `gates decisions`) built; T012, T013 and T015 done with stated gaps, T014 open (another session); stages 2 and 3 outlined, not started |
| 019 | `019-secret-leak-protection` | gitleaks at step done and pre-commit, built-in secret patterns in the Claude Code hooks, human-only allowlist | Implemented |
| 020 | `020-project-dashboard` | Dashboard in React, Vite and Tailwind over all workspaces and their repos: live status, what waits on the human; read-only | Implementing: stage 1 built, Windows check open (T009); stage 2 (usage and cost) built, checks on a real Copilot run and on Windows open (T015) |
| 021 | `021-workspace-routing` | `reins` installed once in a workspace of several repositories: repo table, tasks routed to a repo, git, secret and review checks in each repo | Implementing: all five steps built (repo table, checks per repo, routing, review and map per repo, one copy of the workspace per session), not yet used in a real workspace |
| 022 | `022-approvals` | Queue of what waits on the human, partial approval with comments, answers in the web dashboard signed with a passkey (or an SSH key in a terminal), the console as an equal way; later extensions for Claude Code and GitHub Copilot | Implementing: step 1 built (`reins queue`, a review answered file by file in the chat or a terminal), not yet used in a live chat; passkey tried on macOS (a key in Apple Passwords counts), step 2 built (`reins key`, answers signed with an SSH key in a terminal) (a key with Touch ID was made and signed on macOS on 2026-12-25); step 3 built (answers in the dashboard; the owner went through two review rounds and the final gate on macOS on 2026-12-25 with a real passkey in Apple Passwords and Touch ID, all three signatures valid), with comments on a line, a file or the whole change |
| 023 | `023-step-sessions` | Long steps in a host session of their own instead of a subagent, forks for side work only; no other session can answer a gate | Draft |
| 024 | `024-dotnet-11` | `reins` on .NET 11, as a version of its own: programs start much faster on macOS | Planned, after 022 step 5 |

Constitution: `.specify/memory/constitution.md`

Suggested dependency order when prioritizing: **008** (wizard) and/or **005** (stability) → **007** (basic UI) → **006** (tokens/hooks).

Order of the current work (owner, 2026-12-23: one after another): **021** step 2 (checks per repo, done) → **011** T038–T046 (tasks through beads, done) → **021** step 3 (routing, done) → **021** step 4 (review and map per repo, done) → **020** stage 2 with **006** (usage and cost, built). → **022** step 1 (queue and review by file, built). Next: **022** step 2 (passkey, SSH key) → step 3 (answers in the dashboard) → step 4 (an approval without reading: marks, `unread`, haste) → step 5 (extensions for Claude Code and GitHub Copilot). **023** step 1 (no other session answers a gate) comes first, right after the rendered Markdown of 022 step 4; its other steps, for Claude Code and Copilot, come right after the diagrams of 022 step 4 (owner, 2026-12-26). Then the pattern of haste and the way back from a fault (022 step 4), then 022 step 5. After that is finished and released on .NET 10: **024**, the move to .NET 11, as a version of its own (owner, 2026-12-27).
