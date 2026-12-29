# Contract: Hub JSON

**Producer**: `reins dashboard --json`, `GET /api/hub`, and the data block of the generated page. **Consumer**: `web/`.

Field names are snake_case. A field listed here is always present; `null` means "not known". Times are ISO 8601 UTC. Adding a field keeps `version`; removing or changing one raises it.

```ts
type RollupStatus = 'unavailable' | 'failed' | 'waiting_on_gate' | 'in_progress' | 'idle'

interface Hub {
  version: 1
  generated_at: string
  tool_version: string
  registry_path: string
  workspaces: Workspace[]      // registry order
  attention: Attention[]       // oldest `since` first, unknown last; temporary workspaces excluded
  keys: SigningKey[]           // 022: the keys that sign the human's answers, the same as `reins key list --json`
  problems: string[]           // unreadable registry or list of keys
}

interface SigningKey {
  name: string
  kind: 'ssh_key' | 'passkey'
  added: string
  store: string                // where it is kept, in words
  fingerprint: string
}

interface Counts {
  sessions: number
  in_progress: number
  waiting_on_gate: number
  failed: number               // failed + refused
  completed: number            // completed + closed
  legacy: number               // FR-011
  secret_events: number
}

interface Workspace {
  id: string                   // 12 hex characters of SHA-256 of the normalized path
  name: string                 // manifest `project.name`, else registry hint, else folder name
  path: string
  registered_at: string | null
  source: string | null
  temporary: boolean
  availability: 'ok' | 'path_unavailable' | 'not_installed' | 'manifest_error'
  status: RollupStatus         // `unavailable` only for path_unavailable; not_installed and manifest_error follow their sessions
  counts: Counts
  updated_at: string | null    // newest session change
  host: string[]
  tracker: string | null
  packs: string[]
  agents: string[]
  dispatch: string | null      // orchestration.dispatch
  spec_kit: 'ok' | 'not_initialized' | 'cli_missing' | 'degraded_disabled' | null
  constitution: boolean
  vision: string | null
  skills: { shared: string[]; agents: { agent: string; skills: string[] }[]; custom: string[] }
  gate_decisions: { count: number; replaced: number; per_gate: { gate: string; kind: string; count: number; answers: Record<string, number> }[] }  // `count` and `per_gate`: the answers that hold now; `replaced`: older ones that a later one replaced (022)
  repos: Repo[]                // manifest order; at least one
  sessions: Session[]          // newest first; those of the session copies too, each name once
  copies: SessionCopy[]        // spec 021 FR-028
  usage: WorkspaceUsage
  lane_only: boolean           // spec 025: every change of an agent goes through a lane
  bypasses: Bypass[]           // spec 025: chats the human freed from that rule, newest first; empty with the rule off and none before
  problems: string[]
}

interface Bypass {
  chat: string                 // the first 8 characters of its id
  host: 'claude' | 'copilot' | null  // null: given in a terminal and not used yet
  begun: string
  ended: string | null         // null: still open
  how: 'chat' | 'terminal'     // `reins off` in the chat, or `reins lane-only bypass`
  files_total: number
  files: string[]              // paths in the workspace that an edit tool changed, at most 200 for a chat
}

interface Repo {
  id: string                   // `workspace.repos[].id`; `.` for an install without a repo table
  path: string                 // relative to the workspace
  role: string | null
  packs: string[]
  depends_on: string[]         // Repo.id
  own_install: string | null   // Workspace.id when this repo is registered as an install of its own (FR-005)
  git: { branch: string | null; head: string | null; changed_files: number; read_at: string } | null
  status: RollupStatus         // of the steps routed here; `unavailable` when the folder is missing
  current: { session: string; key: string; state: string }[]
  problems: string[]
}

// A copy of the workspace for one session, made of git worktrees (`reins worktree`)
interface SessionCopy {
  path: string
  session: string | null       // the session it was made for
  repos: {
    path: string               // relative to the copy; `.` is the folder of the copy itself
    repo: string | null        // Repo.id; null for the folder itself in a workspace with a repo table
    branch: string | null
    changed_files: number | null
    problem: string | null     // git state not known
  }[]                          // empty when the folder cannot be read
  problem: string | null       // half-made, being removed, damaged or away (the text names the command that helps), or no answer in time
}

// Every field of one `reins runs --snapshot` session, unchanged, plus:
interface Session extends SnapshotSession {
  updated_at: string | null
  repos: string[]              // Repo.id, from its steps; empty when nothing was routed
  copy: string | null          // the folder of its session copy; null: it works in the workspace folder
  review: Review | null        // the newest review round (022); null: no review yet
  usage: SessionUsage
  tasks: Task[] | null         // the tasks of the accepted plan, in its order; null: no plan of tasks was accepted yet, or it cannot be read
  // and on every entry of `steps` (in the snapshot too): way: 'subagent' | 'session' | null (null for a gate and a run of an older tool); session: CardSession | null; older_sessions: CardSession[] (of older attempts, or after the card was done, that still work)
  // and on every entry of `steps`: usage: AttemptUsage[] | null (the attempts of the card; null for a gate)
  // and on every entry of `steps` and `current`: repo: string | null (the repo its card was routed to, else the one its
  // declared files lie in; null for files of the workspace itself and for files in several repos)
}

// One item of `outputs.parallel_tasks` of the accepted tasks handoff of the current engine run.
interface Task {
  id: string
  title: string                // '' when the plan gives none
  files: string[]              // what the plan lets it change
  repo: string | null          // as for a step
  work_kind: 'feature' | 'fix' | 'refactor' | 'docs' | null
  state: 'waiting' | 'ready' | 'in_progress' | 'failed' | 'in_review' | 'done'
                               // in_progress: a card of it is out. in_review: its implement card was accepted and the lane has a review the human has not
                               // approved. done: accepted, and the review is approved, the run completed, or the lane has no review.
                               // waiting: not started, and something in `waits_for` is open. ready: not started, nothing in `waits_for` is open
  waits_for: { id: string; why: 'tracker' | 'files'; open: boolean }[]
                               // other tasks of the plan only. tracker: the exported issues of beads (`.beads/issues.jsonl`) say so; files: `step next` held its card
                               // back for the other one (`batch_serialized`). open: that task has no accepted implement card. Nothing is guessed: [] can also mean that nobody wrote an order down
  keys: string[]               // keys of its entries in `steps`, in their order
}

// What is written down about the newest review round (022). No file is looked at and no git is run, so a file that changed
// since is found by `reins review parts` and not here.
interface Review {
  round: number
  review_id: string
  opened_at: string | null
  verdict: 'approved' | 'changes_requested' | 'unread' | null  // unread: files are, no change is asked for, and the same round takes the next answer
  verdict_at: string | null
  verdict_from: 'chat' | 'terminal' | 'ssh_key' | 'passkey' | 'verdict_lost' | 'verdict_not_readable' | 'not_as_recorded' | 'signature_not_valid' | 'signature_not_checked' | 'cli' | 'arv' | null  // chat, terminal: answered file by file; cli, arv: for the whole round; ssh_key, passkey: signed, either of them; signature_not_valid: the verdict file says it is signed, and that does not hold, so `verdict` is null and the round is open; not_as_recorded: the same for a verdict file that does not agree with the decision record of the round; verdict_lost: the round was answered, says the decision record, and the verdict file is not there; verdict_not_readable: there is one that holds no verdict; with these two `verdict` is null as well; signature_not_checked: that could not be found out, and the verdict counts
  verdict_problem: string | null  // why the answer does not count, or, for signature_not_checked, why that could not be found out
  verdict_back: string | null  // the command that makes a missing or differing verdict file again from the signed record; null when there is none that counts, and while it would be refused
  verdict_new_round: string | null  // the command for a new round, when the answer does not count and this round takes no other one: a fix of it was given out, or it is of an earlier run
  answer_waiting: boolean      // answered in the chat, not stored yet
  limit_reached: boolean       // no fix goes out for this round until the human allows one more
  unread: number               // files that are unread in an answer that left the round open; 0 else
  parts: { number: number; path: string; repo: string | null; state: 'open' | 'approved' | 'changes' | 'changed' | 'unread'; approved_in: number | null; note: string | null; marks: Mark[]; loss: { name: string; text: string }[] }[] | null  // at most 300, the marked ones first; `marks` empty: `rest ok` covers the file; `loss`: what is lost, the way back, a copy, of a destructive one. null: nobody listed them yet, or a verdict for the whole round
  parts_total: number | null
  marks: { looked: boolean; notes: string[] }  // looked false: nobody looked for marks (an older reins opened the round), or they cannot be read; notes: what else is to know, such as marks a rule of the human took away
  comments: { id: string; kind: 'change' | 'remark'; path: string /* '' for the whole change */; repo: string | null; lines: string | null; text: string; reply: { done: boolean; missing: string[] /* repos without an answer to a change for the whole change: not done */; text: string } | null }[]
}

// The host session of a card that is out (023). No link: the hooks do not tell the id the desktop app has for it.
interface CardSession {
  host: 'claude' | 'copilot'
  state: 'not_started' | 'did_not_start' | 'working' | 'asked_for_permission' | 'turn_over' | 'ended' | 'stopped' | 'unknown'
  since: string | null         // for a session that works its last sign
  why: string | null           // for ended, did_not_start and unknown
  title: string                // the title or name it was started with
  open: string | null          // in words, with the command for a terminal; null: nothing to open
  open_command: string | null  // the command alone, when one runs as it stands
  stop: string | null          // null: it is over, or no program is known
  stop_command: string | null
}

interface Mark { kind: 'destructive' | 'access' | 'money' | 'business logic' | 'migration' | 'structure' | 'finding'; text: string /* in words, with the kind and the line */; by: 'reins' | 'rule' | 'agent' | 'finding' }

interface Attention {
  kind: 'gate' | 'failed' | 'refused' | 'session' | 'usage_limit' | 'key_change'  // session: the session of a card needs the human (023); the last two are warnings: nothing waits
  workspace: string            // Workspace.id; empty for a key_change, like `session` and `folder`
  repo: string | null          // Repo.id
  session: string
  key: string | null           // gate id or step key; null for a usage_limit; the name of the key for a key_change, null when all were removed
  since: string | null
  answer_recorded: string | null  // the human already answered in chat; the tool has not consumed it yet. `review`: an answer by file; `changes_requested`: the agent goes on
  detail: string | null        // error or refusal text; for a usage_limit the limits that are exceeded
  // 022
  id: string                   // 8 hex characters; the same as long as the item asks the same question. Another engine run or review round, a round that got its answer, and a step that failed again are other questions
  asked: string
  how: string                  // the words or the command that answer it; at a review gate without a round of this run, that the review is opened first
  blocks: string               // what stands still until then
  folder: string               // where its commands are run
  later: { until: string | null, note: string | null, at: string } | null  // put off with `reins queue later`; hides nothing
}
```

### Usage (stage 2, FR-033, FR-035, FR-036)

Read from `usage.json` and the run records, see [usage-json.md](usage-json.md). Days are UTC. No chat id and no mark is in these numbers; the only chat ids in the document are those `reins` gave to sessions of Copilot, in the text that opens them.

```ts
interface Sum {
  calls: number
  tokens: number                    // input + cache_read + cache_write + output
  input: number                     // not cached
  cache_read: number
  cache_write: number
  output: number                    // reasoning included
  credits: number | null            // Copilot AI credits as logged: measured. null: no call has any
  usd: number | null                // Claude Code at API list price: estimated. null: no call has a price
  calls_without_credits: number     // Copilot calls that `credits` lacks
  calls_without_usd: number         // Claude Code calls that `usd` lacks
}

interface UsageAmount {             // one per day, host and model
  day: string                       // yyyy-mm-dd
  host: 'claude' | 'copilot'
  model: string
  calls: number
  input: number
  cache_read: number
  cache_write: number
  output: number
  reasoning: number | null          // the part of output, when the host tells it
  credits: number | null            // null for host claude, or not known
  usd: number | null                // null for host copilot, or no known price
}

interface AttemptUsage {
  attempt: number                   // 1, 2, 3 … goes on counting after a human's --retry, unlike `attempt` of the step
  agent: string
  dispatched_at: string | null
  link: 'exact' | 'by_time' | 'none' // none: unavailable, never to be shown as zero
  why: string | null                // for `none`, a text for people; exactly "not collected yet" when no collection has this attempt
  from: string | null               // first and last model call
  to: string | null
  amounts: UsageAmount[]
  agents: AgentUsage[]              // who made the calls of this attempt, by start; empty: not known (an older usage.json, a host that does not tell)
}

// An agent that worked on an attempt: the card's own (`parent` null), and the ones it started. Their amounts are parts of the attempt's.
interface AgentUsage {
  id: string                        // the same in all attempts of the session; says nothing about the host's own id
  parent: string | null             // `id` of the agent of the same attempt that started it
  agent: string                     // its type; '' when the host does not tell
  title: string | null              // the short name it was started with; null: none, or left out because it looked like a secret
  from: string | null               // its first message, and its last model call
  to: string | null
  amounts: UsageAmount[]
}

interface SessionUsage {
  state: 'collected' | 'not_collected' | 'damaged'
  collected_at: string | null
  cards: number                     // agent cards, those of earlier engine runs too; no gates
  cards_without_data: number        // cards with at least one attempt with link `none`
  total: Sum                        // all cards and the orchestration
  later_attempts: Sum               // part of `total`: every attempt after the first
  orchestration: UsageAmount[]      // the main chat, belongs to no card
  earlier_cards: { key: string; repo: string | null; attempts: AttemptUsage[] }[] // cards of earlier engine runs: they are not in `steps`. Right after `step next --fresh` too, before the next collection
  over_limits: string[]             // a text per limit of the manifest that is exceeded
  problems: string[]                // from the collection
}

interface WorkspaceUsage {
  total: Sum
  cards: number
  cards_without_data: number
  limits: { session_tokens: number | null; session_usd: number | null; session_credits: number | null }
  rows: UsageRow[]                  // they add up to `total`: filter by day and group as you like
  card_counts: {                    // the cards behind the rows, for "n of m cards have no data" in a period
    day: string | null              // of the first dispatch
    repo: string | null
    agent: string
    cards: number
    without_data: number
  }[]
}

interface UsageRow {                // one per day, repo, agent, host, model and later_attempt
  day: string
  repo: string | null               // Repo.id; null: the card lies in no single repo. Orchestration: `.` without a repo table, else null
  agent: string | null              // null: orchestration
  host: 'claude' | 'copilot'
  model: string
  later_attempt: boolean
  calls: number
  input: number
  cache_read: number
  cache_write: number
  output: number
  credits: number | null
  usd: number | null
  calls_without_credits: number
  calls_without_usd: number
}
```

- Credits and dollars are two numbers and are never added up. Dollars are "an estimate at API list price, not a bill".
- A sum over several rows adds up `credits` and `usd` that are not `null`, and says how many calls it lacks (`calls_without_credits`, `calls_without_usd`) and how many cards have no data.
- The most expensive sessions and steps of a period come from `sessions[].usage.orchestration`, `sessions[].usage.earlier_cards` and `sessions[].steps[].usage`: every amount has its day.
- Collecting changes neither `updated_at` nor the status of a session.

Rules:

- An unreadable session still has every field: `null` and empty lists next to its `status` and `problems`.
- Entries of `secret_events` are the exception to "always present": their fields differ per event type, as in the snapshot.
- In an install without a repo table everything belongs to repo `.`, so the status of that repo is the status of the workspace.
- A repo with its own install stays a full entry in `workspaces[]`. `own_install` points at it, and the page shows it inside the repo instead of at the top level. Its attention items carry its own workspace id.

- The sessions of a copy count for the workspace: `counts`, `status`, `updated_at`, `usage`, `attention`, and `status` and `current` of the repos. `git` of a repo is always the state in the workspace folder. Commands for a session are run in `copy`, else in `path` of the workspace.
- `lane_only` and `bypasses` of a workspace are those of its session copies too. A `reins off` is in `bypasses` from the first change on, when it is known that the human typed it. What an agent changes with the rule off, or by a command, is not in `files`.
- A session copy is never a workspace of its own. A registered one is left out when its workspace is there, else it stays with a problem line that names the workspace.
- A session folder that lies in the workspace and in a copy (it came with a commit) is the workspace's, except the session a copy was made for.
- A document has time limits, 8 s for the workspaces, 4 s for the session copies and 4 s for git. What is late is `path_unavailable`, a copy with a `problem`, or `git: null` with a problem line, and the next request picks it up.

`SnapshotSession` is defined by `src/Agentic.Tool/RunView.fs` and described in [014 run-tracking](../../014-dynamic-agent-dispatch/contracts/run-tracking.md).

## Routes (`--serve`)

| Route | Answer |
|---|---|
| `GET /` | the page, without data |
| `GET /api/about` | `program` (`reins dashboard`), `tool_version` as the server started with it, `registry_path`: by it `reins dashboard --open` knows a dashboard of the same user. Another program can say the same, so it is no proof |
| `GET /api/hub` | the document, `Cache-Control: no-store` |
| `GET /api/report?workspace=<Workspace.id>&session=<name>` | `report.md` as `text/plain`, first 64 KB cut between two characters; 404 when the workspace, the session or the file is unknown, or when the file is a link out of the session folder |
| `GET /api/review?workspace&session[&round]` | the files of a review round (the newest without `round`): `round`, `verdict`, `verdict_problem`, `parts`, `comments` as in `Session.review`, and `open`, `closed` (why it takes no answer), `seen` (one hash for all that is shown; it goes back with the answer), `changes` (one hash for the changes and their numbers alone; an answer does not alter it), `repos [{id, path}]`, `by_rest` (numbers of the files that only `rest ok` approved, in an answer that is stored), `went_on` (that answer goes on from an earlier one to the same round, which had unread files), `earlier {round, comments}` (asked for in the round before) `since {round, answered, problems, files [{number, path, repo, state, shown, whole, said, note, other}]}` (what became of the files since the last answer; null when there is none or the round takes no answer; `answered` says how that answer was given; `state` is `same`, `changed`, `not_shown` (it changed where no diff looks), `deleted`, `restored`, `new`, `back` (as before the whole change), `unlisted` (not in the round either, and not as before the change) or `unknown`; `whole`: the whole change is what to show first; `said`: what that answer says of the file when it is no `ok` of its own; a file that is not in the round any more has a number after the last one; `other` is the same file under another name) and `notes` (what the package leaves out, and what no diff shows) |
| `GET /api/review/change?workspace&session&round&part&changes[&view=since]` | the change of one file by its number: `number`, `path`, `kind` (`text`, `binary`, `too_large`, `none`), `patch` (the section of `diff.patch`, with `view=since` of `since.patch`; null unless `text`), `why` |
| `GET /api/review/file?workspace&session&round&part&changes` | the whole of one file of the round, for its rendered view: `number`, `path`, `kind`, `content` (null unless `text`), `why`, as for a file of a gate. Only when git's hash of the bytes on disk is the whole hash in the diff of the round; 409 else, also for a round of before whose diff names only the first signs of it, for a link and for a path that leaves the workspace |
| `GET /api/gate?workspace&session&gate` | `gate`, `question`, `options`, `answered`, `seen`, `files [{number, path}]`, `not_listed [{step, path}]`: what the steps since the last answered gate handed over and `files` does not have, `not_read [key]`: the runs whose record cannot be read, so theirs may be missing. Both are no part of `seen` and empty for the final review gate |
| `GET /api/gate/file?workspace&session&gate&file&seen` | one file of the gate by its number: `number`, `path`, `kind`, `content` (null unless `text`), `why` |
| `GET /api/diagrams?workspace&session` | `diagrams [{number, request, about, at, file, path, says [], faults [], warning, parts [{name, place, exists, line, why}], left_out [], source}]`: the diagrams a human asked for (022 FR-035), the newest first, at most 50. `warning`: what an editor may load or run, or what is no plain Mermaid. `source` is the text of an agent's file; the page shows it as text and draws nothing. In no `seen` and no `changes`, so one that comes or goes makes no answer invalid; 409 when a link leads to the folder |
| `POST /api/window` | `{workspace, session, seen, round, answer}` or `{workspace, session, seen, gate, verdict}`; answers `{port, expires}`: the window at `http://localhost:<port>/#/sign`. It stores nothing |
| `POST /api/later` | `{item, until, note}`: what `reins queue later` does |
| anything else | 404; another method: 405; a foreign `Host`: 403 |

The routes for an answer say 404 for what is not there and 409 for what changed since, with the reason as plain text. `text` ends at 400,000 characters. A POST without the origin of the page or without `application/json` is 403, over 64 KB 413, and one that is no JSON object or holds half of a sign 400.

The window for a signature is a server of its own that ends with its answer. It serves the same page, `GET` and `POST /api/answer` and `POST /api/answer/close`, only as `localhost`, and none of the routes above. These are not a contract for others: the page and the server are one build.

## Page data

The built page holds exactly one `<script id="reins-data" type="application/json">null</script>`.

- Served: unchanged (`null`), so the page fetches `/api/hub`.
- Generated: `null` is replaced by `{"hub": Hub, "reports": {"<Workspace.id>/<session>": string}}` with `<`, `>` and `&` written as `\u003c`, `\u003e` and `\u0026`.

The page is one file with script and style inlined. Routes are in the URL hash, so they work from disk: `#/`, `#/usage`, `#/w/<workspace>`, `#/w/<workspace>/repo/<repo>`, `#/w/<workspace>/session/<name>`; served only, `#/w/<workspace>/session/<name>/review/<round>`, `#/w/<workspace>/session/<name>/gate/<gate>`, and `#/sign` in a window.

Where the tool finds the page, first match: `<home>/webui/index.html` (package), `<home>/web/dist/index.html` (checkout). When there is none, `--serve` and `--generate-only` exit 2 and name the build command; `--json`, `--smoke`, `--detail` and `--register` still work.
