# Separate `update` command with a settings guard

`install` was reused for refreshes and `apply` rebuilt `pipeline.manifest.json` from scratch,
silently resetting PR/tracker/test settings and override lists. `install` is now initial-only;
`update` re-runs the installer steps behind a guard: snapshot settings files to
`.agents/.backup/<ts>/`, refresh, then restore every user value the refresh changed or removed
(tool-owned manifest keys and filling empty defaults are allowed; explicit CLI flags win). The
manifest is merged, not rebuilt, and recommendation values only win when the recommendation
changed (re-adapt), tracked by `adapt.recommendation_hash`.

**Status**: accepted
