# Contract: `speckit-tools/packages.yml`

**Path**: `{AI_PIPELINE_HOME}/speckit-tools/packages.yml`  
**Format**: YAML  
**Schema version**: `version: 1`

## Example

```yaml
version: 1
packages:
  - id: branch-format
    kind: preset
    source: local
    path: presets/branch-format

  - id: some-community-preset
    kind: preset
    source: community

  - id: org-extension
    kind: extension
    source: enterprise
    catalog:
      name: acme
      url: https://example.com/spec-kit/extensions-catalog.json
      install_allowed: true

  - id: demo-bundle
    kind: bundle
    source: local
    includes:
      - branch-format
```

## Field rules

| Field | Required | Notes |
|-------|----------|-------|
| `version` | yes | Integer; v1 = `1` |
| `packages[].id` | yes | Unique |
| `packages[].kind` | yes | `preset` \| `extension` \| `workflow` \| `bundle` |
| `packages[].source` | yes | `local` \| `community` \| `enterprise` |
| `packages[].path` | if local (non-bundle) | Relative to `speckit-tools/` preferred |
| `packages[].catalog` | if enterprise | `name`, `url`, optional `install_allowed` |
| `packages[].includes` | if bundle | Ordered child ids present in the same file |

## Semantics

- List = **desired install/update set**, not exclusive inventory.
- Missing from list ≠ uninstall.
- `branch-format` MUST be present as local preset in the shipped catalog file.
