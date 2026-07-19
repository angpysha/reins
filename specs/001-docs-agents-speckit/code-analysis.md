# Code Analysis: Agentic.Tool vs Docs / Spec Kit

**Date**: 2026-07-19  
**Branch**: `ai-pipleine-refactor`  
**Feeds**: `001` research, `003-agentic-tool` spec

## Verdict

Spec Kit is **skill/docs + install stub + verify warning**. The F# tool does **not**
run `specify init` or `/speckit.*`. After `apply`, the ready manifest rewrite
**drops `spec_kit`** (and other stub fields), so verify often cannot see Spec Kit
config on ready repos.

## CLI surface (`Program.fs`)

| Command | Role |
|---------|------|
| `install` | Minimal scaffold, stub manifest, host projection, codesearch (non-fatal) |
| `apply` | Extract catalog from recommendation → sync → verify |
| `sync` | `.agents` → host folders |
| `verify` | Structure + ready checks + optional Spec Kit warn |
| `checkpoint *` | `_code_agent/` session store |
| `toon encode` | JSON → TOON |
| `version` | Package VERSION |

## Apply always-on skills

Includes `spec-kit`, `sdlc-orchestrator`, `checkpoint`, `project-intake`, grilling
stack, contract skills, `api-local-test`, `azure-devops-cli`, etc.
(`Apply.fs` `alwaysSkills`).

## Critical gaps (docs vs code)

| Docs / skills claim | Code reality |
|---------------------|--------------|
| Spec Kit backbone every phase | Convention only — no automation |
| Adapt seeds constitution | Agent instruction; tool never calls Spec Kit |
| Manifest keeps `spec_kit` | Install writes it; **`updateManifestReady` omits it** |
| Install is adapt-skill-only | Also copies project-intake, spec-kit skill, 4 rules, scripts |
| Windsurf parity | Fewer host skills; sync skips rules |

## Key citations

- Ready manifest rewrite (drops `spec_kit`): `src/Agentic.Tool/Apply.fs` ~150–252
- Always-on skills: `Apply.fs` ~20
- Verify Spec Kit check: `scripts/verify-pipeline.ps1` ~102–109
- Template `spec_kit`: `pipeline.manifest.template.json` ~70–76
- Install next steps (manual specify): `Program.fs` install path

## Implications for migration (`001`)

1. Content consolidation (map, agents, docs) is necessary but **not sufficient**.
2. Preserving `spec_kit` on apply is a **code fix** owned primarily by `003` FR-007.
3. Docs must stop implying the tool initializes Spec Kit automatically.
