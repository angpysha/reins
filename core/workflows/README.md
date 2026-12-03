# Lane workflow packages

Source packages for Spec Kit `specify workflow` lane drivers (`pipeline-spike` …
`pipeline-full`).

## Install into a target repo

After adapt recommendation exists:

```bash
agentic-tool update            # or: agentic-tool apply
# copies core/workflows/pipeline-* → .specify/workflows/pipeline-*
```

Or manually:

```bash
specify workflow add --dev /path/to/ai-dev-pipeline/core/workflows/pipeline-short
```

## Run after human lane confirm

```bash
specify workflow run pipeline-short -i spec="…" -i integration=auto --json
specify workflow resume <run_id> -i spec_verdict=approve --json
```

See `specs/009-pipeline-flow-refresh/contracts/lane-workflow-packages.md`.
