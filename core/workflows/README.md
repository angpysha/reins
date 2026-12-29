# Lane workflow packages

Source packages for Spec Kit `specify workflow` lane drivers (`pipeline-spike` …
`pipeline-full`).

## Install into a target repo

After adapt recommendation exists:

```bash
reins update            # or: reins apply
# copies core/workflows/pipeline-* → .specify/workflows/pipeline-*
```

Or manually:

```bash
specify workflow add --dev /path/to/ai-dev-pipeline/core/workflows/pipeline-short
```

## Run after the lane is confirmed

The human names the lane. Only a lane with `self_start: true` in `lane.yml` (`micro`) may be confirmed by
the agent itself (`lane_decision_source=agent_self_start`); `step next` refuses that for any other.

A lane run is started and advanced only through the tool. Do not call
`specify workflow run` or `specify workflow resume` directly: that skips the run
lock and the gate ledger.

```bash
reins step next <session> --spec "…"
reins step next <session>
```

A gate is answered by the human in the host chat with the gate word (for example
`approve` or `reject`), never with a `-i spec_verdict=…` input.

See `specs/014-dynamic-agent-dispatch/contracts/agent-step-and-cli.md`.
