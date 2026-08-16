# Data Model: Spec Kit Branch Format & Package Install

**Feature**: `010-speckit-branch-format`  
**Date**: 2026-08-16

## Slice A — Branch naming (unchanged)

### BranchType / WeekNumber / ShortDescription / BranchName / BranchFormatSkillInvocation

See prior model: `{type}/{WW}-{slug}`, ISO week, allowed types, dry-run / create / checkout / conflict states.

## Slice B — Spec Kit packages

### PackageListFile

| Field | Rules |
|-------|--------|
| `path` | Canonical `speckit-tools/packages.yml` under pipeline home |
| `version` | Integer schema version (start at `1`) |
| `packages` | Array of PackageEntry (may be empty except recommended `branch-format`) |

### PackageEntry

| Field | Rules |
|-------|--------|
| `id` | Required string; unique within list |
| `kind` | `preset` \| `extension` \| `workflow` \| `bundle` |
| `source` | `local` \| `community` \| `enterprise` |
| `path` | Required when `source=local`; relative to `speckit-tools/` or absolute |
| `catalog.name` | Required when `source=enterprise` |
| `catalog.url` | Required when `source=enterprise` |
| `catalog.install_allowed` | Optional bool (default true) |
| `includes` | Required when `kind=bundle`: list of other package `id`s to install in order |

**Validation**:
- `local` ⇒ `path` present and resolvable
- `community` ⇒ no path required; id used for Spec Kit add
- `enterprise` ⇒ catalog name+url present
- Unknown kind/source ⇒ entry failure (batch continues)

### EnterpriseCatalogRef

| Field | Rules |
|-------|--------|
| `name` | Spec Kit catalog name (`--name`) |
| `url` | Catalog JSON URL |
| `kind_scope` | Derived from package kind (preset/extension/workflow catalog command family) |

### SpecKitPackagesRun

| Field | Rules |
|-------|--------|
| `command` | `list` \| `install` \| `update` |
| `target` | Workspace root (Spec Kit initialized for install/update) |
| `filter_id` | Optional single package id |
| `results` | List of EntryResult |

### EntryResult

| Field | Rules |
|-------|--------|
| `id` | Package id |
| `status` | `ok` \| `failed` \| `skipped` |
| `message` | Human-readable detail |
| `specify_exit` | Optional underlying exit code |

**Run outcome**: Overall exit `0` iff every attempted entry is `ok` (skipped only if filtered out). Failures do not stop siblings.

### WorkspacePackageSet (observed, not owned)

Installed Spec Kit packages discovered via `specify preset|extension|workflow list` for verification only. **Never** used as a prune set against `packages.yml`.

## Relationships

- PackageListFile **includes** PackageEntry `branch-format` (local preset).
- SpecKitPackagesRun **reads** PackageListFile; **invokes** Spec Kit; **does not delete** from WorkspacePackageSet.
- Branch Format Preset is both a filesystem package and a list entry.
