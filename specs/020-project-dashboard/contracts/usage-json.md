# Contract: usage.json

**Writer**: `reins usage collect` and `step done` (020 FR-027). **Reader**: `reins usage show`, the hub document. **Place**: `_code_agent/<session>/usage.json`.

```ts
interface Usage {
  version: 1
  collected_at: string
  runs: Run[]                        // every agent card, also of earlier engine runs of the session; no gates
  orchestration: Amount[]            // main chat of the session, one entry per day, host and model
  sources: Source[]                  // for reading on: no path of a project, no text
  problems: string[]                 // for example a log that is gone or cannot be read
}

interface Run {
  key: string
  archive: string | null             // folder in runs.archive/ of an earlier engine run; null for the current one
  repo: string | null                // the listed repo of the card (021)
  attempts: Attempt[]                // at least one
}

interface Attempt {
  attempt: number                    // `n` of the run record: goes on counting after a human's --retry
  mark: string | null                // the mark of the run record; null for a run from before it had one
  agent: string
  dispatched_at: string | null
  link: 'exact' | 'by_time' | 'none'
  why: string | null                 // for `none`
  from: string | null                // first and last model call
  to: string | null
  amounts: Amount[]                  // one per day, host and model; empty with `none`
  agents?: Agent[]                   // who made the calls, by start; absent in a file of an older reins
}

interface Agent {                    // an agent of the attempt: the card's own, or one that was started by another
  id: string                         // hash of the name of its log; for Copilot, whose logs all have one name, of the chat and that name
  parent: string | null              // id of the one that started it, when that one worked on the attempt too
  agent: string                      // its type
  title: string | null               // the short name it was started with (FR-038)
  from: string | null
  to: string | null
  amounts: Amount[]
}

interface Amount {
  day: string                        // UTC, yyyy-mm-dd
  host: 'claude' | 'copilot'
  model: string                      // the model's own name; "unknown" when the log has no plain one
  calls: number
  input: number                      // not cached. Copilot counts the cache in its input: it is taken out here
  cache_read: number
  cache_write: number
  cache_write_1h: number | null      // the part of cache_write kept for an hour; null for Copilot, which does not say
  output: number                     // reasoning included
  reasoning: number | null           // the part of output, when the host tells it
  tokens: 'measured'
  credits: number | null             // Copilot AI credits as logged
  usd: number | null                 // calculated, web searches included; null when one call has no known price
  usd_basis: 'estimated' | 'unavailable'
  price_from: string | null          // valid-from date of the prices used, the latest one
}

interface Source {
  host: string
  chat: string
  file: string                       // file name only
  size: number
  read_to: number                    // bytes read
  head: string                       // hash of the first bytes; another one means: read from the start
}
```

Rules:

- A field listed here is always present; `null` means "not known" and is never shown as zero.
- The file is written whole, by a rename. A reader that finds a damaged file treats it as absent and says so.
- A call that was counted stays counted when its log is gone.
- A call without an id, a time, or its input and output tokens is left out and counted in `problems`. It is not a call with zero tokens.
- An id of a cloud or a gateway can hold an account number, a project or a name somebody chose: only the model's own name is taken out of it (`arn:.../us.anthropic.claude-opus-5-5-v1:0` gives `claude-opus-5-5`), else it is `unknown`. Such a call has no `usd`: a cloud has prices of its own.
- "Measured" is what the log holds. On real chats the total Claude Code itself keeps for a chat was often a few per cent higher (median 5 %). The log holds no line for the difference, and its cause is not established.
- Calls are deduplicated over all files of the chat before they are added up. What is needed to continue without counting twice (ids of calls) are kept in the per-user state folder (`runs/<project-id>/<session>/session.usage.json`), not in this file.
- When that state is lost, the numbers of the file are compared with what the logs still give. Per attempt (by its mark, else by card, number and time) and for the orchestration, the higher amount of each day, host and model stands. Such numbers are kept in the new state, so every later collection has them, also after the card moved to the archive. As long as one is in use `problems` says that they may be too low: work of the same day, host and model that came after the loss does not add to them.
- The state belongs to the session whose attempts it names. When none of them is in the run records any more, it is another session with the same name, and it starts from nothing.
- The file, its `.tmp` and `.usage.lock` are written outside the session lock, so that no `step` command waits for a collection. `step done` therefore leaves them out of its comparison of the protected files, for every session of the workspace: a collection can end while another `step done` compares, and a process can end between the rename and its line in the journal, and a good handoff would be refused. No decision depends on what is in them. The write hook still refuses an agent that writes `usage.json`.
- `.usage.lock` is stale after 10 minutes, also when its process is alive. The lock of the session has no such limit.
- Run records from before 020 FR-026 have no `attempts`. For a card on Claude Code they are recovered when the file is written, and the run record stays as it is: the times come from `run_dispatched` and `handoff_rejected` in `events.jsonl` and from the run record, the chat from the per-user state (`chat.json` and the answers of the human). When the state names several chats, it is the one named both before and after the time, else it is not known. Such an attempt has no mark. It is `exact` when a message to an agent of its type names the folder of the card (`_code_agent/<session>/runs/<key>/`) while the attempt is out, and no other card fits; a message that names another card before that changes nothing. Else it is `by_time` or `none`. In an agent that was given a mark the folder says nothing. The per-user state keeps the name of such a card as a hash.
- The file is not written for a session without any `attempts`, recorded or recovered.

Whose a call is (FR-029):

- Claude Code, an agent whose text has the mark of an attempt: that attempt, `exact`, until the next mark in the same file. What this agent starts is part of the attempt.
- An agent without a mark, or one that goes on after `step done` of its card: `by_time`, only when exactly one attempt of the same agent type fits whose mark is found nowhere, and only one agent fits that attempt. Else `none`. The same agent in several files (a resumed chat, a renamed project folder) is one agent.
- An agent that another agent started, when the logs do not say which one: not counted, with the number of its calls in `problems`.
- The main chat: the session whose `step` command comes next in that chat, not before the session was opened. After its last command nothing is counted, so work of another kind in the same chat stays out.
- A chat that was resumed or forked into a new one has the old messages in it, and another session may work there. A call counts once in the workspace: the next `step` command over all chats that hold it decides. The other sessions are known by their stored state, no log of theirs is read. A collection also counts the orchestration of those sessions again and corrects their `usage.json`, so neither the order nor the number of collections matters.
- When a session was opened: `created` in `state.json`, but not before its folder was made and not after its first card. With a day only, or without `created`, the folder says when. When the folder is newer than the first card (a copy, a file system that does not keep when a folder was made) it is the first card, and `problems` says so.
- Copilot CLI, a headless run: started with a chat id of its own (`agent_chat`), so the whole chat is the attempt, `exact`. Such a chat is never orchestration, also when its agent ran `step done` itself.
- Copilot, the chat of the orchestrator, in the CLI or the desktop app: by time as above. GitHub documents that both keep the record of a chat under `~/.copilot/session-state/`; the app itself has not been tried. Its log does not tell the calls of its subagents apart, so they are counted under orchestration and `problems` says so. A version that logs only a total per chat gives nothing for the orchestration, with a line in `problems`.
- Any other host: `none`.
- Not looked at: sessions of another workspace in the same chat, and an orchestrator that is itself a subagent.
- What remains of calls in two sessions: (1) as long as the session with the earlier command was never collected, or its per-user state is lost, the other one has the call; (2) two collections at the same moment can both count it until one of the sessions is collected again; (3) numbers that are kept after a loss (above) do not give a call back; (4) an agent without a mark that stands in the chats of two sessions, and fits a card of each by time, counts in both; (5) a `step done` that runs out of time before it corrects the file of the other session leaves the call in both, and a later collection ends that: `problems` does not name it. With more than about twenty sessions that share calls one `step done` never gets to all of them; `reins usage collect <session>` has no time limit and corrects them at once.
