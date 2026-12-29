// The hub document: specs/020-project-dashboard/contracts/hub-json.md. The run part of a session is what
// src/Agentic.Tool/RunView.fs writes. Times are ISO 8601 UTC; `null` means "not known".

/** A known word, or one a newer tool may send. It is always safe to show as text. */
export type Open<T extends string> = T | (string & {})

export type RollupStatus = 'unavailable' | 'failed' | 'waiting_on_gate' | 'in_progress' | 'idle'
export type Availability = 'ok' | 'path_unavailable' | 'not_installed' | 'manifest_error'
export type SpecKitStatus = 'ok' | 'not_initialized' | 'cli_missing' | 'degraded_disabled'
export type AttentionKind = 'gate' | 'failed' | 'refused' | 'usage_limit' | 'key_change' | 'session'

/** `sessionStatus` in RunView.fs. */
export type SessionStatus =
  | 'completed'
  | 'superseded'
  | 'released'
  | 'closed'
  | 'refused'
  | 'failed'
  | 'waiting_on_gate'
  | 'in_progress'
  | 'none'

/** `stateName` in RunState.fs. */
export type StepState = 'opened' | 'dispatched' | 'closed' | 'rejected' | 'failed' | 'aborted' | 'stale'
/** `gateState` in RunView.fs. */
export type GateState = 'approved' | 'rejected' | 'pending' | 'not reached'
export type LockState = 'none' | 'locked' | 'refused' | 'unreadable'

export interface Hub {
  version: number
  generated_at: string
  tool_version: string
  registry_path: string
  workspaces: Workspace[]
  attention: Attention[]
  /** Spec 022: the keys that sign the human's answers. */
  keys: SigningKey[]
  problems: string[]
}

export interface SigningKey {
  name: string
  kind: Open<'ssh_key' | 'passkey'>
  added: string | null
  /** Where the key is kept, in words. */
  store: string
  fingerprint: string
}

export interface Counts {
  sessions: number
  in_progress: number
  waiting_on_gate: number
  failed: number
  completed: number
  legacy: number
  secret_events: number
}

export interface AgentSkills {
  agent: string
  skills: string[]
}

export interface Skills {
  shared: string[]
  agents: AgentSkills[]
  custom: string[]
}

export interface GateDecisionCount {
  gate: string
  kind: string
  count: number
  answers: Record<string, number>
}

export interface GateDecisions {
  /** Those that hold now, here and in `per_gate`. */
  count: number
  /** Older ones that a later one replaced. */
  replaced: number
  per_gate: GateDecisionCount[]
}

export interface Workspace {
  id: string
  name: string
  path: string
  registered_at: string | null
  source: string | null
  temporary: boolean
  availability: Open<Availability>
  status: Open<RollupStatus>
  counts: Counts
  updated_at: string | null
  host: string[]
  tracker: string | null
  packs: string[]
  agents: string[]
  dispatch: string | null
  spec_kit: Open<SpecKitStatus> | null
  constitution: boolean
  vision: string | null
  skills: Skills
  gate_decisions: GateDecisions
  repos: Repo[]
  /** Those of the session copies too. */
  sessions: Session[]
  copies: SessionCopy[]
  usage: WorkspaceUsage
  /** Every change of an agent goes through a lane (spec 025). */
  lane_only: boolean
  /** Newest first. */
  bypasses: Bypass[]
  problems: string[]
}

/** A chat that the human freed from the rule that every change goes through a lane. */
export interface Bypass {
  /** The first 8 characters of its id. */
  chat: string
  /** Null: given in a terminal and not used yet. */
  host: string | null
  begun: string
  /** Null: still open. */
  ended: string | null
  how: Open<'chat' | 'terminal'>
  files_total: number
  /** At most 200 for a chat. */
  files: string[]
}

/** A copy of the workspace for one session, made of git worktrees (`reins worktree`). */
export interface SessionCopy {
  path: string
  session: string | null
  repos: CopyRepo[]
  problem: string | null
}

export interface CopyRepo {
  /** `.` is the folder of the copy itself. */
  path: string
  /** Null: not in the repo table. */
  repo: string | null
  branch: string | null
  changed_files: number | null
  problem: string | null
}

export interface GitState {
  branch: string | null
  head: string | null
  changed_files: number
  read_at: string
}

export interface RepoCurrent {
  session: string
  key: string
  state: Open<StepState | 'waiting on gate'>
}

export interface Repo {
  id: string
  path: string
  role: string | null
  packs: string[]
  depends_on: string[]
  own_install: string | null
  git: GitState | null
  status: Open<RollupStatus>
  current: RepoCurrent[]
  problems: string[]
}

/** An open card: a run that is still out, or a gate that waits for the human (`agent` is then empty). */
export interface CurrentCard {
  kind: Open<'agent' | 'gate'>
  key: string
  step_id: string
  role: string
  agent: string
  state: Open<StepState | 'waiting on gate'>
  repo: string | null
}

export interface Step {
  key: string
  step_id: string
  task: string | null
  role: string
  agent: string
  tier: Open<'simple' | 'strong'>
  state: Open<StepState>
  attempt: number
  refusals: number
  opened_at: string
  dispatched_at: string | null
  closed_at: string | null
  duration_s: number | null
  result: string | null
  gate_outcome: string | null
  error: string | null
  /** How the last attempt runs, or ran; null for a gate and for a run of an older tool. */
  way: Open<'subagent' | 'session'> | null
  /** Its host session while the card is out; null when it runs in none. */
  session: CardSession | null
  /** Sessions of its older attempts, or of the card after it was done, that still work. */
  older_sessions: CardSession[]
  repo: string | null
  /** The attempts of the card; null for a gate. */
  usage: AttemptUsage[] | null
}

/** The session of a card (023). The texts are for a human; a terminal command in them follows `in a terminal:`. */
export interface CardSession {
  host: Open<'claude' | 'copilot'>
  state: Open<CardSessionState>
  since: string | null
  why: string | null
  title: string
  /** null: there is nothing to open, or to stop. */
  open: string | null
  /** The command alone, to copy; null when there is none that runs as it stands. */
  open_command: string | null
  stop: string | null
  stop_command: string | null
}
export type CardSessionState = 'not_started' | 'did_not_start' | 'working' | 'asked_for_permission' | 'turn_over' | 'ended' | 'stopped' | 'unknown'

export interface Gate {
  gate: string
  state: Open<GateState>
  verdict: string | null
  source: Open<'human-attested' | 'sender-unknown' | 'unattested' | 'step done'> | null
  at: string | null
  /** The human's answer recorded in chat that the tool has not consumed yet. */
  answer_recorded: string | null
  answer_at: string | null
}

/** Only `at` and `type` are always there: RunView.fs leaves a field out instead of writing null. */
export interface SecretEvent {
  at: string
  type: Open<'secret_seen' | 'secret_detected' | 'secret_scan_failed'>
  agent?: string
  tool?: string
  rule?: string
  key?: string
  file?: string
  line?: number | string
  commit?: string
  reason?: string
}

export interface Ended {
  how: Open<'completed' | 'superseded' | 'released'>
  at: string
}

/** One session of `reins runs --snapshot`. */
export interface SnapshotSession {
  session: string
  status: Open<SessionStatus>
  session_status: string | null
  workflow_id: string | null
  engine_run_id: string | null
  engine_status: string | null
  twin_status: string | null
  engine_error: string | null
  lock: Open<LockState>
  attest: Open<'hook' | 'none'> | null
  /** The lane format before agent steps; shown as a legacy session, see `isLegacySession`. */
  legacy: boolean
  ended: Ended | null
  current: CurrentCard[]
  steps: Step[]
  gates: Gate[]
  secret_events: SecretEvent[]
  report: boolean
  runs_total: number
  problems: string[]
}

/** One changed file of a review round (022). */
export interface ReviewPart {
  number: number
  path: string
  repo: string | null
  state: Open<'open' | 'approved' | 'changes' | 'changed' | 'unread'>
  /** The round it was approved in. */
  approved_in: number | null
  note: string | null
  /** Why it wants an `ok` of its own; empty for a file that `rest ok` covers. */
  marks: ReviewMark[]
  /** Of a destructive change: what is lost, the way back, a copy. Else empty. */
  loss: { name: string; text: string }[]
}

export interface ReviewMark {
  kind: Open<'destructive' | 'access' | 'money' | 'business logic' | 'migration' | 'structure' | 'finding'>
  /** The mark in words, with its kind and its line. */
  text: string
  by: Open<'reins' | 'rule' | 'agent' | 'finding'>
}

export interface ReviewComment {
  id: string
  kind: Open<'change' | 'remark'>
  /** Empty for the whole change. */
  path: string
  repo: string | null
  lines: string | null
  text: string
  /** What the fix says about it; null: nothing yet. `missing`: the repos that gave no answer, so it is not done. */
  reply: { done: boolean; missing: string[]; text: string } | null
}

export interface Review {
  round: number
  review_id: string
  opened_at: string | null
  /** `unread`: files are, nothing is asked for, and the same round takes the next answer. */
  verdict: Open<'approved' | 'changes_requested' | 'unread'> | null
  verdict_at: string | null
  verdict_from: Open<'chat' | 'terminal' | 'ssh_key' | 'passkey' | 'verdict_lost' | 'verdict_not_readable' | 'not_as_recorded' | 'signature_not_valid' | 'signature_not_checked' | 'cli' | 'arv'> | null
  /** Why the answer to the round does not count (then there is no verdict), or why the signature could not be checked. */
  verdict_problem: string | null
  /** The command that makes the verdict file again from the signed record of the answer, where there is one that counts. */
  verdict_back: string | null
  /** The answer does not count and this round takes no other: the command that opens a new one. */
  verdict_new_round: string | null
  /** The human answered in the chat; the agent has not stored it yet. */
  answer_waiting: boolean
  /** No fix goes out for this round until the human allows one more. */
  limit_reached: boolean
  /** How many files are unread in an answer that left the round open. */
  unread: number
  /** Null: not known, nobody listed them yet. At most 300. */
  parts: ReviewPart[] | null
  parts_total: number | null
  /** `looked`: false when nobody looked for marks; `notes` says why, and what else is to know about them. */
  marks: { looked: boolean; notes: string[] }
  comments: ReviewComment[]
}

export interface Session extends SnapshotSession {
  updated_at: string | null
  repos: string[]
  /** The folder of the session copy it works in; null: the workspace itself. */
  copy: string | null
  /** The newest review round; null: no review yet. */
  review: Review | null
  usage: SessionUsage
  /** The tasks of the accepted plan, in its order. Null: no plan of tasks was accepted yet, or it cannot be read. */
  tasks: Task[] | null
}

/** One task of the plan. */
export interface Task {
  id: string
  /** Empty when the plan gives none. */
  title: string
  /** What the plan lets it change. */
  files: string[]
  repo: string | null
  work_kind: Open<'feature' | 'fix' | 'refactor' | 'docs'> | null
  state: Open<TaskState>
  /** Other tasks of the plan. Empty can also mean that nobody wrote an order down. */
  waits_for: TaskWait[]
  /** Keys of its entries in `steps`, in their order. */
  keys: string[]
}
export type TaskState = 'waiting' | 'ready' | 'in_progress' | 'failed' | 'in_review' | 'done'

export interface TaskWait {
  id: string
  /** `tracker`: its issues say so. `files`: the card was held back for the other one. */
  why: Open<'tracker' | 'files'>
  /** That task has no accepted implement card yet. */
  open: boolean
}

export interface Attention {
  kind: Open<AttentionKind>
  workspace: string
  repo: string | null
  session: string
  key: string | null
  since: string | null
  answer_recorded: string | null
  detail: string | null
  /** Stays the same for one question; `reins queue later` takes it. */
  id: string
  asked: string
  /** The words or the command that answer it. */
  how: string
  /** What stands still until then. */
  blocks: string
  folder: string
  /** The human put it off. It hides nothing. */
  later: { until: string | null; note: string | null; at: string | null } | null
}

// ---------------------------------------------------------------------------
// Usage (stage 2). Days are UTC. `credits` are measured, `usd` is an estimate at API list price; they are never added up.
// ---------------------------------------------------------------------------

export type UsageHost = 'claude' | 'copilot'
export type UsageLink = 'exact' | 'by_time' | 'none'
export type UsageState = 'collected' | 'not_collected' | 'damaged'

/** Token counts that every kind of usage has. */
export interface TokenCounts {
  calls: number
  /** Not cached. */
  input: number
  cache_read: number
  cache_write: number
  /** Reasoning included. */
  output: number
}

export interface Sum extends TokenCounts {
  /** input + cache_read + cache_write + output */
  tokens: number
  credits: number | null
  usd: number | null
  calls_without_credits: number
  calls_without_usd: number
}

/** One per day, host and model. */
export interface UsageAmount extends TokenCounts {
  day: string
  host: Open<UsageHost>
  model: string
  /** The part of output, when the host tells it. */
  reasoning: number | null
  credits: number | null
  usd: number | null
}

export interface AttemptUsage {
  attempt: number
  agent: string
  dispatched_at: string | null
  /** `none`: not available, never to be shown as zero. */
  link: Open<UsageLink>
  why: string | null
  from: string | null
  to: string | null
  amounts: UsageAmount[]
  /** Who made the calls, by start. Empty: not known. */
  agents: AgentUsage[]
}

/** An agent that worked on an attempt: the card's own, or one that was started. Its amounts are parts of the attempt's. */
export interface AgentUsage {
  /** The same in all attempts of the session. */
  id: string
  /** The agent of the same attempt that started it. */
  parent: string | null
  /** Its type; empty when the host does not tell. */
  agent: string
  /** The short name it was started with. */
  title: string | null
  from: string | null
  to: string | null
  amounts: UsageAmount[]
}

export interface EarlierCard {
  key: string
  repo: string | null
  attempts: AttemptUsage[]
}

export interface SessionUsage {
  state: Open<UsageState>
  collected_at: string | null
  cards: number
  /** Cards with at least one attempt without data. */
  cards_without_data: number
  total: Sum
  /** Part of `total`: every attempt after the first. */
  later_attempts: Sum
  /** The main chat; belongs to no card. */
  orchestration: UsageAmount[]
  /** Cards of earlier engine runs: they are not in `steps`. */
  earlier_cards: EarlierCard[]
  over_limits: string[]
  problems: string[]
}

export interface UsageLimits {
  session_tokens: number | null
  session_usd: number | null
  session_credits: number | null
}

/** One per day, repo, agent, host, model and `later_attempt`; they add up to `total`. */
export interface UsageRow extends TokenCounts {
  day: string
  /** Null: in no single repo. */
  repo: string | null
  /** Null: orchestration. */
  agent: string | null
  host: Open<UsageHost>
  model: string
  later_attempt: boolean
  credits: number | null
  usd: number | null
  calls_without_credits: number
  calls_without_usd: number
}

/** The cards behind the rows. */
export interface CardCount {
  /** Day of the first dispatch. */
  day: string | null
  repo: string | null
  agent: string
  cards: number
  without_data: number
}

export interface WorkspaceUsage {
  total: Sum
  cards: number
  cards_without_data: number
  limits: UsageLimits
  rows: UsageRow[]
  card_counts: CardCount[]
}

/** Content of the data block in a generated page. */
export interface Snapshot {
  hub: Hub
  reports: Record<string, string>
}
