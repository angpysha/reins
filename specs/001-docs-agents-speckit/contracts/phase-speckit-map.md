# Contract: Phase ↔ Spec Kit Command Map

**Owner**: `core/skills/spec-kit/SKILL.md` (authoritative after migration)  
**Consumers**: `core/rules/spec-kit.mdc`, agents, docs (link only), constitution (principles)

| Phase | Agent | Spec Kit | Canonical artifact |
|------:|-------|----------|--------------------|
| Adapt / intake | stack-selector / intake | `/speckit.constitution` | `.specify/memory/constitution.md` |
| 1 Intake | coordinator | branch `NNN-slug` + `/speckit.specify` | `specs/…/spec.md` |
| 2 Business grilling | ba-analyst | `/speckit.clarify` | updated `spec.md` |
| 3 PO check | coordinator + human | — | decision record / session note |
| 4 Requirements | ba-analyst | `/speckit.specify` | `spec.md` (+ REQ supplement) |
| 5 Design | architect | `/speckit.plan` (+ checklist) | `plan.md` (+ SDD/TDD/ADR) |
| 6 Planning | team-lead | `/speckit.tasks` → analyze → taskstoissues | `tasks.md` |
| 7 Implementation | developer | `/speckit.implement` | code + task checkoffs |
| 8 Testing | tester | `/speckit.analyze`; then converge | TEST supplement; converge gaps |
| 8.5 Security | security-reviewer | — (against spec + constitution) | security notes |
| 9 Review + docs | human + tech-writer | confirm converge | published `docs/sdlc/` |
| 10 Closeout | coordinator | — | PR / issue close |

## Lane minima (must not contradict skipped phases)

| Lane | Spec Kit minimum |
|------|------------------|
| full | constitution (once) + specify + clarify + plan + tasks + implement + analyze/converge |
| fast | light specify + tasks + implement + analyze/converge |
| short | tasks (+ light specify if needed) + implement |
| micro | implement only (tasks optional if trivial) |
| spike | optional light specify; no delivery implement required |

## Normative rules

1. SDLC supplements MUST NOT contradict Spec Kit artifacts.
2. `/speckit.analyze` MUST be green before the matching gate when Spec Kit enabled.
3. If Spec Kit unavailable → **SPEC-KIT DEGRADED** + same gates.
