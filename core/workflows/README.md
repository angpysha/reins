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

A lane run is started and advanced only through the tool. Do not call
`specify workflow run` or `specify workflow resume` directly: that skips the run
lock and the gate ledger.

```bash
agentic-tool step next <session> --spec "…"
agentic-tool step next <session>
```

A gate is answered by the human in the host chat with the gate word (for example
`approve` or `reject`), never with a `-i spec_verdict=…` input.

See `specs/014-dynamic-agent-dispatch/contracts/agent-step-and-cli.md`.
