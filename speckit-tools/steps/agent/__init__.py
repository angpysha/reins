"""`agent` step type. Pauses until an external handoff is stamped `accepted: true`.

Layout: <project_root>/_code_agent/<session>/runs/<key>/{card,handoff}.json
The engine never sees agent output; it only reads the stamped handoff.
"""

from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Any

from specify_cli.workflows.base import StepBase, StepContext, StepResult, StepStatus


def _safe(key: str) -> str:
    """Directory-safe key: only [A-Za-z0-9_-]; ':', '/', '\\', '.' and others become '__'."""
    return re.sub(r"[^A-Za-z0-9_-]", "__", key) or "_"


def _failed(error: str, out: dict[str, Any] | None = None) -> StepResult:
    return StepResult(status=StepStatus.FAILED, output=out or {}, error=error)


class AgentStep(StepBase):
    type_key = "agent"

    def execute(self, config: dict[str, Any], context: StepContext) -> StepResult:
        step_id = config.get("id", "?")
        role = config.get("role")
        try:
            session = (context.inputs or {}).get("session")
            if not session or not re.fullmatch(r"[A-Za-z0-9_.-]+", str(session)) or str(session).startswith("."):
                return _failed("Missing or invalid input 'session'")
            key = _safe(str(step_id))
            run_dir = Path(context.project_root or ".") / "_code_agent" / str(session) / "runs" / key
            handoff = run_dir / "handoff.json"
            card = run_dir / "card.json"

            if handoff.is_file():
                try:
                    data = json.loads(handoff.read_text(encoding="utf-8"))
                except ValueError:
                    data = None
                if isinstance(data, dict) and data.get("accepted") is True:
                    out = {"key": key, "role": role, "handoff_path": str(handoff)}
                    outputs = data.get("outputs")
                    for k, v in (outputs if isinstance(outputs, dict) else {}).items():
                        out.setdefault(k, v)
                    if data.get("result") != "done":
                        return _failed(f"Agent step {step_id!r} reported result={data.get('result')!r}", out)
                    return StepResult(status=StepStatus.COMPLETED, output=out)
                # unparsable or unstamped handoff: stay paused

            run_dir.mkdir(parents=True, exist_ok=True)
            if not card.is_file():
                card_doc = {
                    "run_id": context.run_id,
                    "step_id": step_id,
                    "key": key,
                    "role": role,
                    "command": config.get("command"),
                    "retry_cap": config.get("retry_cap"),
                    "item": context.item,
                    "inside_fan_out": context.inside_fan_out,
                    "task": config.get("task"),
                    "handoff_path": str(handoff),
                }
                card.write_text(json.dumps(card_doc, indent=2), encoding="utf-8")
            out = {"key": key, "role": role, "card_path": str(card), "handoff_path": str(handoff)}
            return StepResult(status=StepStatus.PAUSED, output=out)
        except Exception as exc:  # never let an exception escape into the engine thread
            return _failed(f"{type(exc).__name__}: {exc}")

    def validate(self, config: dict[str, Any]) -> list[str]:
        errors = super().validate(config)
        sid = config.get("id", "?")
        role = config.get("role")
        if not isinstance(role, str) or not role.strip():
            errors.append(f"Agent step {sid!r} is missing 'role' (one non-empty string).")
        command = config.get("command")
        if command is not None and (not isinstance(command, str) or not command.strip()):
            errors.append(f"Agent step {sid!r}: 'command' must be a non-empty string.")
        cap = config.get("retry_cap")
        if cap is not None and (isinstance(cap, bool) or not isinstance(cap, int) or cap < 0):
            errors.append(f"Agent step {sid!r}: 'retry_cap' must be a non-negative integer.")
        return errors
