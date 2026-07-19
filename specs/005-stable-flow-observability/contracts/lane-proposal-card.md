# Contract: Lane Proposal Card

**Producer**: coordinator / sdlc-orchestrator (before specialists)  
**Consumer**: human (must reply with explicit lane)

## Required fields

| Field | Description |
|-------|-------------|
| recommended | One of `spike\|micro\|short\|fast\|full` |
| alternatives | Other viable lanes with one-line why |
| rationale | Why recommended is cheapest safe |
| relative_cost | Phases/effort comparison (not token meters) |
| risks_if_wrong | What breaks if heavier/lighter wrongly chosen |
| ask | Explicit prompt: reply with lane id to confirm |

## Rules

1. MUST NOT write `flow:` / `lane_status=confirmed` until human names a lane.
2. “Just do it” / vague assent without a lane id → re-ask.
3. Human may override recommendation; record `lane_decision_source` accordingly.
4. After confirm: tag tracker (`br` when beads) with `flow:{lane}` and update session.

## Example (chat shape)

```text
Lane proposal
- Recommended: short — … 
- Alternatives: micro (…), fast (…)
- Relative cost: short ≈ phases 6–10; full adds 1–5
- Risks if wrong: …
Reply with one of: spike | micro | short | fast | full
```
