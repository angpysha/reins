---
name: docs-publish
description: Session artifacts versus published docs/sdlc/ after Phase 9 approval. Load when you sync docs after the SDLC docs were published.
applies_to: [docs]
---

# Session → published docs

Working SDLC artifacts live under `_code_agent/{session}/artifacts/sdlc/` during the run.
After human Phase 9 approval, `publish-sdlc.ps1` (`.agents/scripts/sdlc-gates/`, see `closeout-pr`) copies finals into
`docs/sdlc/`. You then sync **user-facing** docs (README, API reference) against the
published tree — do not edit session copies after publish.
