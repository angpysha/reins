Drawn by an agent on 2026-12-26 for round 1, from src/Agentic.Tool/Hooks.fs. Nobody checked it. It is no part of what you approve. Whether it is still right: `reins review diagram shell-guard`.

```mermaid
flowchart TD
  call[Shell command of the agent] --> check{Checked in time?}
  check -- no --> open{Session in progress here?}
  open -- yes --> late[Blocked: could not be checked]
  open -- no --> free[Runs]
  check -- yes --> hook{Runs a hook of reins?}
  hook -- yes --> stop[Blocked, with the reason]
  hook -- no --> starts{Starts or feeds a Claude Code session?}
  starts -- yes --> stop
  starts -- no --> human{Command of the human only?}
  human -- yes --> stop
  human -- no --> state{Names the run state?}
  state -- yes --> stop
  state -- no --> free
```

## Parts

- Checked in time?: `src/Agentic.Tool/Hooks.fs:1197`
- Session in progress here?: `src/Agentic.Tool/Hooks.fs:1202`
- Blocked: could not be checked: `src/Agentic.Tool/Hooks.fs:1207-1209`
- Runs a hook of reins?: `src/Agentic.Tool/Hooks.fs:423`
- Starts or feeds a Claude Code session?: `src/Agentic.Tool/Hooks.fs:425`
- Command of the human only?: `src/Agentic.Tool/Hooks.fs:428`
- Names the run state?: `src/Agentic.Tool/Hooks.fs:432-437`
- Blocked, with the reason: `src/Agentic.Tool/Hooks.fs:446`

## Left out

- the checks for secrets, which come before this one
- words handed to reins through xargs, and writes into the folder of a review round: both are blocked too
