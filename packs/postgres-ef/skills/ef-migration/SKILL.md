---
name: ef-migration
description: EF Core migrations for Postgres metadata — add and script only by default; apply needs human approval.
---

# EF Migration (safe-by-default)

Read/script first. **Never apply** without human approval.

```bash
cd src/DartPubRepo.Infrastructure
dotnet ef migrations add <Name> --startup-project ../DartPubRepo.Api
dotnet ef migrations script --startup-project ../DartPubRepo.Api --idempotent -o /tmp/migration.sql
```

Review SQL before apply. See [.cursor/rules/migration-safety.mdc](../../rules/migration-safety.mdc).
