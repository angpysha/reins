# Contract: Catalog Skill Ownership (Safe Refresh)

**Writers**: `Agentic.Tool` apply / catalog refresh  
**Readers**: verify, docs, conflict reports

## Package-owned set

Compute at apply time:

```text
package_owned = alwaysSkills(core) ∪ skills_from_applied_packs(recommendation)
```

Exact `alwaysSkills` list lives in `Apply.fs` (keep as single source; document in
implement tasks if extracted).

## Behavior

| Target skill dir name | Action on refresh |
|-----------------------|-------------------|
| ∈ package_owned | Overwrite from catalog (normal upgrade) |
| ∉ package_owned | **Preserve** (hand-added); never delete |
| Hand-added name ∈ package_owned (collision) | **Do not overwrite**; emit named conflict; exit non-zero unless `--force` (or equivalent acknowledge) |

## Sync

Host sync MUST still project preserved hand-added skills from `.agents/skills/{name}`
into the host skills area. MUST NOT delete host copies solely because they are absent
from the catalog package set.

## Reporting

Conflict report MUST include skill name and paths (catalog vs target). No silent
clobber.
