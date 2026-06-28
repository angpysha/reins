---
name: grill-with-docs
description: >-
  Relentless one-question-at-a-time grilling that stress-tests a plan against the domain
  glossary (CONTEXT.md), sharpens terminology, cross-checks code, and updates docs inline.
  Use in Phase 2 (business terms), Phase 5 (design + ADRs), and spike lane. Adapted from
  mattpocock/skills grill-with-docs.
---

# Grill with Docs

Interview relentlessly about every aspect of the **current plan or feature** until shared
understanding is reached. Walk the design tree branch by branch. **One question at a time** —
wait for the human before the next.

For each question, give your **recommended answer** when you have enough context.

If a question can be answered by exploring the repo, **explore first** (graphify-out, code,
existing SDLC docs) instead of asking.

**Origin:** adapted from [mattpocock/skills — grill-with-docs](https://github.com/mattpocock/skills/tree/main/skills/engineering/grill-with-docs).

Formats: [CONTEXT-FORMAT.md](./CONTEXT-FORMAT.md) · [ADR-FORMAT.md](./ADR-FORMAT.md)

---

## Where this skill fits in the pipeline

| When | Lane | Who invokes | What to grill | Docs updated |
|------|------|-------------|---------------|--------------|
| **Phase 2** — business grilling | full, fast, spike (lite) | `ba-analyst` (+ coordinator) | Functional options, edge cases, **domain language** | `CONTEXT.md` (glossary only); grilling Q&A → INTAKE / REQ |
| **Phase 5** — design | full, fast, short | `architect` | Technical alternatives, boundaries, trade-offs | `docs/sdlc/adr/`, SDD **Design Alternatives**; optional `CONTEXT.md` |
| **Spike** — exploration | spike | coordinator → BA or architect | “Should we build X?” options | `artifacts/spike/` + optional ADR if fork is hard to reverse |
| **Phase 6** — planning | full | `team-lead` *(rare)* | Cross-context boundaries before task split | ADR only when all three ADR criteria met |

**Do not use** during Phase 7 implementation (use code-plan + TL review) or Phase 8 testing.

### Phase 2 rules (with `ba-analyst`)

- Grill **business / behavioral** forks only — same as Phase 2 in `ba-analyst.md`.
- Use this skill for: terminology alignment, concrete user scenarios, glossary updates.
- **Do not** record implementation choices in `CONTEXT.md` or ADRs here.
- Output feeds REQ **Edge Cases** and functional option tables (chosen + rejected).

### Phase 5 rules (with `architect`)

- Primary home for **ADRs** — path from manifest: `artifacts.adr` → `docs/sdlc/adr/{n}-{slug}.md`.
- SDD **Design Alternatives** section captures grilling output; ADR when the three criteria below apply.
- Cross-reference code and graphify when stating how the system works today.

---

## Domain awareness

During exploration, read existing documentation:

### Single-context repo (most common)

```text
/
├── CONTEXT.md              # domain glossary (create lazily)
├── docs/sdlc/
│   ├── requirements/
│   ├── design/
│   └── adr/                # pipeline ADRs (manifest artifacts.adr)
└── src/
```

### Multi-context repo

If `CONTEXT-MAP.md` exists at the repo root, follow it to per-context `CONTEXT.md` and
context-local `docs/adr/` (system-wide ADRs still use `docs/sdlc/adr/` when part of SDLC).

Create files **lazily** — only when there is something to write.

---

## During the session

### Challenge against the glossary

When the human uses a term that conflicts with `CONTEXT.md`, call it out:
*"Your glossary defines 'cancellation' as X, but you seem to mean Y — which is it?"*

### Sharpen fuzzy language

Propose precise canonical terms: *"You said 'account' — Customer or User?"*

### Discuss concrete scenarios

Invent scenarios that probe edge cases and boundaries between concepts.

### Cross-reference with code

When the human states how something works, verify against the codebase. Surface contradictions.

### Update CONTEXT.md inline

When a **domain term** is resolved, update `CONTEXT.md` immediately — do not batch.
See [CONTEXT-FORMAT.md](./CONTEXT-FORMAT.md). **No implementation details** in CONTEXT.md.

### Offer ADRs sparingly

Only when **all three** are true:

1. **Hard to reverse** — meaningful cost to change later  
2. **Surprising without context** — future readers will ask "why?"  
3. **Real trade-off** — genuine alternatives existed  

Use [ADR-FORMAT.md](./ADR-FORMAT.md) and manifest path `docs/sdlc/adr/{n}-{slug}.md`.

---

## Coordinator handoff

After grilling:

1. Summarize decisions (chosen + rejected) in one short table.
2. Record artifact paths — do not paste full docs in chat.
3. `checkpoint output` with paths to updated CONTEXT.md / ADR / INTAKE section.
4. Proceed to gate (`validate-requirements` or `validate-design`) + human review.

---

## Constraints

- One question at a time.
- Paths not pastes — use checkpoints for long notes.
- Phase 2: business language only. Phase 5: technical design.
- Never store secrets in CONTEXT.md or ADRs.
