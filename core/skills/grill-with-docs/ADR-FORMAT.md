# ADR Format (pipeline)

Architecture Decision Records for the SDLC pipeline. Path from `pipeline.manifest.json`:

```text
docs/sdlc/adr/{n}-{slug}.md
```

Example: `docs/sdlc/adr/0003-event-sourced-orders.md`

Adapted from [mattpocock/skills — ADR-FORMAT](https://github.com/mattpocock/skills/blob/main/skills/engineering/grill-with-docs/ADR-FORMAT.md).

## Template

```md
# {Short title of the decision}

{1-3 sentences: context, decision, and why.}
```

An ADR can be a single paragraph. Record **that** a decision was made and **why**.

## Optional sections

Only when they add value:

- **Status** — `proposed | accepted | deprecated | superseded by ADR-NNNN`
- **Considered Options** — when rejected alternatives are worth remembering
- **Consequences** — non-obvious downstream effects

Link parent REQ/SDD id in the first paragraph when the decision belongs to a feature.

## Numbering

Scan `docs/sdlc/adr/` for the highest `{n}` and increment. Use zero-padded 4 digits: `0001`.

Create `docs/sdlc/adr/` lazily on first ADR.

## When to offer an ADR (grill-with-docs)

All three must be true:

1. **Hard to reverse**
2. **Surprising without context**
3. **Real trade-off**

### Typical pipeline triggers (Phase 5)

- Architectural shape (monorepo, event sourcing, service boundaries)
- Integration patterns between contexts
- Technology with lock-in (database, bus, auth provider)
- Boundary decisions (“Customer owned here; others reference by ID”)
- Deliberate deviations from the obvious approach
- Constraints not visible in code (compliance, SLA contracts)

Skip ADRs for reversible library choices or obvious defaults.

## vs SDD Design Alternatives

| Artifact | Purpose |
|----------|---------|
| SDD **Design Alternatives** | All options considered for this feature’s design |
| **ADR** | Durable record of a **significant** decision that outlives one REQ |

Grilling in Phase 5 may produce both: alternatives in SDD, ADR when the three criteria pass.
