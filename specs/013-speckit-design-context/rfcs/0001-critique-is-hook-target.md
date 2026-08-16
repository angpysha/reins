# RFC-0001: Critique command is the hook target (scan stays manual)

**Status**: accepted  
**Feature**: `specs/013-speckit-design-context`  
**Date**: 2026-08-16

## Context

Hooks bind a command name, not flags. If `after_plan` pointed at scan, optional confirmation
could still rewrite ADRs without a human intending a write. The user required a readonly
critic that only proposes, and a separate scan that produces documents.

## Decision

`after_plan` and `before_tasks` hooks invoke `speckit.design-context.critique` (`optional: true`).
Scan is manual (or recommended by critique). Critique never writes files.

## Alternatives

- One command with `--readonly` — agents would still write files; hooks cannot pass flags reliably.
- Mandatory scan after every plan — violates “recommendation” and Principle II.

## Consequences

Tasks agents must treat missing `design-context.md` as “run critique/scan first”, not as
permission to invent architecture.
