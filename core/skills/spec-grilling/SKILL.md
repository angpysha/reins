---
name: spec-grilling
description: Grilling session that writes every resolved answer into Spec Kit (spec.md, plan.md), the glossary and ADRs. Use for requirements or design interviews in the pipeline.
disable-model-invocation: true
---

Run a grilling session by invoking the `grilling` and `domain-modeling` skills (third-party, unmodified), and add the routing below.

## Where each answer is written

| Answer kind | Written to |
|---|---|
| Business or requirement answer | `spec.md` via `/speckit.clarify` (`/speckit.specify` when no spec exists) |
| Technical or design answer | `plan.md` via `/speckit.plan` |
| Domain term | `GLOSSARY.md` (domain-modeling format) |
| Hard-to-reverse decision | ADR under `docs/adr/`, linked from `plan.md` |

`spec.md` and `plan.md` are canonical; glossary and ADRs link to them and never contradict them.

## Rules

- Write after every round of questions, before asking the next round. Do not batch until the end.
- Facts the code can answer: look them up through the `code-search` skill instead of asking the human.
- In chat, cite the file path only (for example `specs/003-rate-limit/spec.md`), never paste full content.
- No secrets in spec, plan or glossary.

## By role

- `requirements`: business scope, users, acceptance criteria, edge cases, out-of-scope, chosen option and rejected alternatives per behaviour. Business language only, no stack.
- `design`: boundaries, data model, contracts, failure modes, migration impact, testing pointers, hard-to-reverse choices with chosen and rejected alternatives.

## Spec Kit unavailable

State **SPEC-KIT DEGRADED** and write equivalent content to the session folder (`_code_agent/{session}/artifacts/sdlc/`), keeping the same structure.

## Legacy

A repo with `CONTEXT.md` / `CONTEXT-MAP.md` from before the upstream rename: rename them to `GLOSSARY.md` / `GLOSSARY-MAP.md` on first touch and say so in the handoff.

Builds on grilling and domain-modeling by Matt Pocock (MIT), see `core/vendored.yml`.
