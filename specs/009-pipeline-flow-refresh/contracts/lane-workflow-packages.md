# Contract: Lane Workflow Packages

**Source**: `core/workflows/pipeline-*/workflow.yml`  
**Installed to**: target `.specify/workflows/<id>/`  
**Engine**: Spec Kit `specify workflow run|resume|status`

## Package ids (big bang — all required)

| Workflow id | Lane | v1 skeleton (normative intent) |
|-------------|------|--------------------------------|
| `pipeline-spike` | spike | `specify` → gate → stop (no `implement`) |
| `pipeline-micro` | micro | `specify` → gate → `implement` → gate → fixed verify shell |
| `pipeline-short` | short | `specify` → gate → `plan` → gate → `tasks` → `analyze` → gate → `implement` → converge loop → gate |
| `pipeline-fast` | fast | short-like core + tester-oriented gate after implement + analyze |
| `pipeline-full` | full | `specify` → gate → `clarify` → gate → `plan` → checklist → gate → `tasks` → `analyze` → gate → `implement` → converge while → optional security gate → final gate |

Exact step lists may tighten at implement time but MUST honor: spike has no implement;
lighter lanes omit heavier phases; **only** `command` / `gate` / fixed `shell` in v1.

## Inputs (common pattern)

```yaml
inputs:
  spec: { type: string, required: true }
  integration: { type: string, default: "auto" }
  # per-gate verdicts with "" for retry:
  # enum: ["", approve, reject]
```

## Safety

1. `shell.run` MUST be fixed strings (e.g. verify script path) — **no** agent stdout
   interpolation.
2. Gate `message` trusted text only; artifacts via `show_file` when needed.
3. Workflow `command` steps are the **sole** `/speckit.*` runners (no double-dispatch).

## Driver

After human lane confirm, coordinator runs:

```bash
specify workflow run pipeline-{lane} -i spec="..." -i integration=auto --json
```

Resume:

```bash
specify workflow resume <run_id> -i <verdict_input>=approve --json
```

Also exposed from dashboard (FR-018a).
