# Contract: Branch Format Skill CLI

**Skill**: `core/skills/branch-format`  
**Script**: `scripts/create-branch.ps1`  
**Runtime**: PowerShell 7+ (`pwsh`), git on PATH

## Invocation

```powershell
pwsh core/skills/branch-format/scripts/create-branch.ps1 `
  -Type <type> `
  -Description <text> `
  [-Week <1-53>] `
  [-Date <yyyy-MM-dd>] `
  [-DryRun] `
  [-AllowExisting]
```

After apply/sync, path may be `.agents/skills/branch-format/scripts/create-branch.ps1` or host projection under `.cursor/skills/...`.

## Parameters

| Name | Required | Description |
|------|----------|-------------|
| `-Type` | Yes (non-interactive) | Allowed set from [branch-name.md](./branch-name.md) |
| `-Description` | Yes (non-interactive) | Raw short description; normalized to slug |
| `-Week` | No | Explicit ISO week (1–53); mutually exclusive preference over `-Date` if both set → `-Week` wins |
| `-Date` | No | Compute ISO week from this date |
| `-DryRun` | No | Print branch name only; exit 0; no git changes |
| `-AllowExisting` | No | If local branch exists, `git checkout` it |

## Outputs

**Success (create)**:
- stdout includes `BRANCH_NAME: {full}`
- current git branch equals `{full}`
- exit `0`

**Success (dry-run)**:
- stdout includes `BRANCH_NAME: {full}`
- `DRY_RUN: true`
- exit `0`

**Failure**:
- Missing type/description → exit `1`, stderr explains missing params
- Invalid type/week → exit `1`
- Git error / unsafe state → exit non-zero; no invented alternate name format

## Agent protocol (SKILL.md)

1. Infer `-Type` / `-Description` from user context when unambiguous.
2. If either missing → ask the user (do not invent).
3. Prefer `-DryRun` first when verifying; then run without `-DryRun` after confirm if needed.
4. Never push unless the human explicitly asks.
5. Spec Kit `specs/NNN-slug` creation remains separate; do not rename feature dirs to match branch.
