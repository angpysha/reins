---
name: helm-expert
description: Lint and template the dotnet-app Helm chart at external/helm/charts/dotnet-app. Read/diff-first.
---

# Helm Expert — dotnet-app chart

Scope: `external/helm/charts/dotnet-app/` only.

```bash
helm lint external/helm/charts/dotnet-app
helm template dartpubrepo external/helm/charts/dotnet-app -f helm-config/values-local.yaml
```

`helm upgrade --install` requires explicit human approval.
