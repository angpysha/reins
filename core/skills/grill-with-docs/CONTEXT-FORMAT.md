# CONTEXT.md Format

Domain glossary for this repository. Used by the **grill-with-docs** skill during Phase 2
and optionally Phase 5. Not a spec — definitions only.

Adapted from [mattpocock/skills — CONTEXT-FORMAT](https://github.com/mattpocock/skills/blob/main/skills/engineering/grill-with-docs/CONTEXT-FORMAT.md).

## Structure

```md
# {Context Name}

{One or two sentence description of what this context is and why it exists.}

## Language

**Order**:
{A one or two sentence description of the term}
_Avoid_: Purchase, transaction

**Invoice**:
A request for payment sent to a customer after delivery.
_Avoid_: Bill, payment request

**Customer**:
A person or organization that places orders.
_Avoid_: Client, buyer, account
```

## Rules

- **Be opinionated.** Pick one canonical term; list others under `_Avoid_`.
- **Keep definitions tight.** One or two sentences. What it IS, not what it does.
- **Project/domain terms only.** General programming concepts (timeout, retry, DTO) do not belong.
- **No implementation.** No libraries, schemas, or API shapes — those live in SDD/TDD/ADR.
- **Group under subheadings** when natural clusters emerge.

## Single vs multi-context repos

**Single context:** one `CONTEXT.md` at repo root.

**Multiple contexts:** `CONTEXT-MAP.md` at root:

```md
# Context Map

## Contexts

- [Ordering](./src/ordering/CONTEXT.md) — receives and tracks customer orders
- [Billing](./src/billing/CONTEXT.md) — invoices and payments

## Relationships

- **Ordering → Billing**: `OrderPlaced` events; Billing generates invoices
```

Infer structure: `CONTEXT-MAP.md` → multi; root `CONTEXT.md` only → single; neither → create
root `CONTEXT.md` lazily on first resolved term.

## Pipeline mapping

| Grill phase | What goes in CONTEXT.md |
|-------------|-------------------------|
| Phase 2 (BA) | Business/domain terms from functional grilling |
| Phase 5 (architect) | Bounded-context names and ubiquitous language only |
| REQ / SDD | Link to terms; do not duplicate full glossary |
