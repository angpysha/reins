import type {
  AgentUsage, Attention, AttemptUsage, CardSession, Counts, CurrentCard, Gate, GitState, Hub, Repo, Review, SecretEvent, Session, SessionCopy, SessionUsage, Snapshot, Step, Sum, Task, TokenCounts,
  UsageAmount, Workspace, WorkspaceUsage,
} from './types'

// The document is data from files of many projects and maybe of a newer tool. Everything the UI reads goes through
// here once, so a missing field shows as "not known" and never breaks a page. RunView.fs itself leaves most session
// fields out when it cannot read a session (it then writes only session, status and problems).

type Obj = Record<string, unknown>

const isObj = (v: unknown): v is Obj => typeof v === 'object' && v !== null && !Array.isArray(v)
const obj = (v: unknown): Obj => (isObj(v) ? v : {})
const str = (v: unknown, or = ''): string => (typeof v === 'string' ? v : typeof v === 'number' ? String(v) : or)
const optStr = (v: unknown): string | null => (typeof v === 'string' ? v : typeof v === 'number' ? String(v) : null)
const num = (v: unknown): number => (typeof v === 'number' && Number.isFinite(v) ? v : 0)
/** For an amount that may be unknown: null must never turn into zero. */
const optNum = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null)
const list = <T>(v: unknown, item: (o: Obj) => T): T[] => (Array.isArray(v) ? v.filter(isObj).map(item) : [])
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : [])

const tokenCounts = (o: Obj): TokenCounts => ({
  calls: num(o.calls),
  input: num(o.input),
  cache_read: num(o.cache_read),
  cache_write: num(o.cache_write),
  output: num(o.output),
})

const sum = (o: Obj): Sum => ({
  ...tokenCounts(o),
  tokens: num(o.tokens),
  credits: optNum(o.credits),
  usd: optNum(o.usd),
  calls_without_credits: num(o.calls_without_credits),
  calls_without_usd: num(o.calls_without_usd),
})

const amount = (o: Obj): UsageAmount => ({
  ...tokenCounts(o),
  day: str(o.day),
  host: str(o.host),
  model: str(o.model),
  reasoning: optNum(o.reasoning),
  credits: optNum(o.credits),
  usd: optNum(o.usd),
})

const agentUsage = (o: Obj): AgentUsage => ({
  id: str(o.id),
  parent: optStr(o.parent),
  agent: str(o.agent),
  title: optStr(o.title),
  from: optStr(o.from),
  to: optStr(o.to),
  amounts: list(o.amounts, amount),
})

const attempt = (o: Obj): AttemptUsage => ({
  attempt: num(o.attempt),
  agent: str(o.agent),
  dispatched_at: optStr(o.dispatched_at),
  link: str(o.link, 'none'),
  why: optStr(o.why),
  from: optStr(o.from),
  to: optStr(o.to),
  amounts: list(o.amounts, amount),
  agents: list(o.agents, agentUsage),
})

/** A document of a tool without usage has none of these fields: the session is then "not collected". */
const sessionUsage = (o: Obj): SessionUsage => ({
  state: str(o.state, 'not_collected'),
  collected_at: optStr(o.collected_at),
  cards: num(o.cards),
  cards_without_data: num(o.cards_without_data),
  total: sum(obj(o.total)),
  later_attempts: sum(obj(o.later_attempts)),
  orchestration: list(o.orchestration, amount),
  earlier_cards: list(o.earlier_cards, (c) => ({ key: str(c.key), repo: optStr(c.repo), attempts: list(c.attempts, attempt) })),
  over_limits: strings(o.over_limits),
  problems: strings(o.problems),
})

const workspaceUsage = (o: Obj): WorkspaceUsage => {
  const limits = obj(o.limits)
  return {
    total: sum(obj(o.total)),
    cards: num(o.cards),
    cards_without_data: num(o.cards_without_data),
    limits: { session_tokens: optNum(limits.session_tokens), session_usd: optNum(limits.session_usd), session_credits: optNum(limits.session_credits) },
    rows: list(o.rows, (r) => ({
      ...tokenCounts(r),
      day: str(r.day),
      repo: optStr(r.repo),
      agent: optStr(r.agent),
      host: str(r.host),
      model: str(r.model),
      later_attempt: r.later_attempt === true,
      credits: optNum(r.credits),
      usd: optNum(r.usd),
      calls_without_credits: num(r.calls_without_credits),
      calls_without_usd: num(r.calls_without_usd),
    })),
    card_counts: list(o.card_counts, (c) => ({
      day: optStr(c.day),
      repo: optStr(c.repo),
      agent: str(c.agent),
      cards: num(c.cards),
      without_data: num(c.without_data),
    })),
  }
}

const counts = (o: Obj): Counts => ({
  sessions: num(o.sessions),
  in_progress: num(o.in_progress),
  waiting_on_gate: num(o.waiting_on_gate),
  failed: num(o.failed),
  completed: num(o.completed),
  legacy: num(o.legacy),
  secret_events: num(o.secret_events),
})

const git = (o: Obj): GitState => ({
  branch: optStr(o.branch),
  head: optStr(o.head),
  changed_files: num(o.changed_files),
  read_at: str(o.read_at),
})

const repo = (o: Obj): Repo => ({
  id: str(o.id),
  path: str(o.path),
  role: optStr(o.role),
  packs: strings(o.packs),
  depends_on: strings(o.depends_on),
  own_install: optStr(o.own_install),
  git: isObj(o.git) ? git(o.git) : null,
  status: str(o.status, 'unknown'),
  current: list(o.current, (c) => ({ session: str(c.session), key: str(c.key), state: str(c.state) })),
  problems: strings(o.problems),
})

const card = (o: Obj): CurrentCard => ({
  kind: str(o.kind),
  key: str(o.key),
  step_id: str(o.step_id),
  role: str(o.role),
  agent: str(o.agent),
  state: str(o.state),
  repo: optStr(o.repo),
})

const cardSession = (o: Obj): CardSession => ({
  host: str(o.host),
  state: str(o.state, 'unknown'),
  since: optStr(o.since),
  why: optStr(o.why),
  title: str(o.title),
  open: optStr(o.open),
  open_command: optStr(o.open_command),
  stop: optStr(o.stop),
  stop_command: optStr(o.stop_command),
})

const step = (o: Obj): Step => ({
  key: str(o.key),
  step_id: str(o.step_id),
  task: optStr(o.task),
  role: str(o.role),
  agent: str(o.agent),
  tier: str(o.tier),
  state: str(o.state, 'unknown'),
  attempt: num(o.attempt),
  refusals: num(o.refusals),
  opened_at: str(o.opened_at),
  dispatched_at: optStr(o.dispatched_at),
  closed_at: optStr(o.closed_at),
  duration_s: optNum(o.duration_s),
  result: optStr(o.result),
  gate_outcome: optStr(o.gate_outcome),
  error: optStr(o.error),
  way: optStr(o.way),
  session: isObj(o.session) ? cardSession(o.session) : null,
  older_sessions: list(o.older_sessions, cardSession),
  repo: optStr(o.repo),
  usage: Array.isArray(o.usage) ? list(o.usage, attempt) : null,
})

const gate = (o: Obj): Gate => ({
  gate: str(o.gate),
  state: str(o.state, 'unknown'),
  verdict: optStr(o.verdict),
  source: optStr(o.source),
  at: optStr(o.at),
  answer_recorded: optStr(o.answer_recorded),
  answer_at: optStr(o.answer_at),
})

const secretEvent = (o: Obj): SecretEvent => {
  const e: SecretEvent = { at: str(o.at), type: str(o.type) }
  for (const k of ['agent', 'tool', 'rule', 'key', 'file', 'line', 'commit', 'reason'] as const) {
    const v = optStr(o[k])
    if (v !== null) e[k] = v
  }
  return e
}

const review = (o: Obj): Review => ({
  round: num(o.round),
  review_id: str(o.review_id),
  opened_at: optStr(o.opened_at),
  verdict: optStr(o.verdict),
  verdict_at: optStr(o.verdict_at),
  verdict_from: optStr(o.verdict_from),
  verdict_problem: optStr(o.verdict_problem),
  verdict_back: optStr(o.verdict_back),
  verdict_new_round: optStr(o.verdict_new_round),
  answer_waiting: o.answer_waiting === true,
  limit_reached: o.limit_reached === true,
  unread: num(o.unread),
  parts: Array.isArray(o.parts)
    ? list(o.parts, (p) => ({ number: num(p.number), path: str(p.path), repo: optStr(p.repo), state: str(p.state, 'unknown'), approved_in: optNum(p.approved_in), note: optStr(p.note), marks: list(p.marks, (m) => ({ kind: str(m.kind, 'unknown'), text: str(m.text), by: str(m.by) })), loss: list(p.loss, (l) => ({ name: str(l.name), text: str(l.text) })) }))
    : null,
  parts_total: optNum(o.parts_total),
  marks: { looked: obj(o.marks).looked === true, notes: strings(obj(o.marks).notes) },
  comments: list(o.comments, (c) => ({
    id: str(c.id), kind: str(c.kind), path: str(c.path), repo: optStr(c.repo), lines: optStr(c.lines), text: str(c.text),
    reply: isObj(c.reply) ? { done: c.reply.done === true, missing: strings(c.reply.missing), text: str(c.reply.text) } : null,
  })),
})

const task = (o: Obj): Task => ({
  id: str(o.id),
  title: str(o.title),
  files: strings(o.files),
  repo: optStr(o.repo),
  work_kind: optStr(o.work_kind),
  state: str(o.state, 'unknown'),
  waits_for: list(o.waits_for, (x) => ({ id: str(x.id), why: str(x.why), open: x.open === true })),
  keys: strings(o.keys),
})

const session = (o: Obj): Session => ({
  session: str(o.session),
  status: str(o.status, 'none'),
  session_status: optStr(o.session_status),
  workflow_id: optStr(o.workflow_id),
  engine_run_id: optStr(o.engine_run_id),
  engine_status: optStr(o.engine_status),
  twin_status: optStr(o.twin_status),
  engine_error: optStr(o.engine_error),
  lock: str(o.lock, 'none'),
  attest: optStr(o.attest),
  legacy: o.legacy === true,
  ended: isObj(o.ended) ? { how: str(o.ended.how), at: str(o.ended.at) } : null,
  current: list(o.current, card),
  steps: list(o.steps, step),
  gates: list(o.gates, gate),
  secret_events: list(o.secret_events, secretEvent),
  report: o.report === true,
  runs_total: num(o.runs_total),
  problems: strings(o.problems),
  updated_at: optStr(o.updated_at),
  repos: strings(o.repos),
  copy: optStr(o.copy),
  review: isObj(o.review) ? review(o.review) : null,
  usage: sessionUsage(obj(o.usage)),
  tasks: Array.isArray(o.tasks) ? list(o.tasks, task) : null,
})

const copy = (o: Obj): SessionCopy => ({
  path: str(o.path),
  session: optStr(o.session),
  repos: list(o.repos, (r) => ({
    path: str(r.path),
    repo: optStr(r.repo),
    branch: optStr(r.branch),
    changed_files: optNum(r.changed_files),
    problem: optStr(r.problem),
  })),
  problem: optStr(o.problem),
})

const workspace = (o: Obj): Workspace => {
  const skills = obj(o.skills)
  const decisions = obj(o.gate_decisions)
  return {
    id: str(o.id),
    name: str(o.name) || str(o.path) || str(o.id),
    path: str(o.path),
    registered_at: optStr(o.registered_at),
    source: optStr(o.source),
    temporary: o.temporary === true,
    availability: str(o.availability, 'ok'),
    status: str(o.status, 'unknown'),
    counts: counts(obj(o.counts)),
    updated_at: optStr(o.updated_at),
    host: strings(o.host),
    tracker: optStr(o.tracker),
    packs: strings(o.packs),
    agents: strings(o.agents),
    dispatch: optStr(o.dispatch),
    spec_kit: optStr(o.spec_kit),
    constitution: o.constitution === true,
    vision: optStr(o.vision),
    skills: {
      shared: strings(skills.shared),
      agents: list(skills.agents, (a) => ({ agent: str(a.agent), skills: strings(a.skills) })),
      custom: strings(skills.custom),
    },
    gate_decisions: {
      count: num(decisions.count),
      replaced: num(decisions.replaced),
      per_gate: list(decisions.per_gate, (g) => ({
        gate: str(g.gate),
        kind: str(g.kind),
        count: num(g.count),
        answers: Object.fromEntries(Object.entries(obj(g.answers)).map(([k, v]) => [k, num(v)])),
      })),
    },
    repos: list(o.repos, repo),
    sessions: list(o.sessions, session),
    copies: list(o.copies, copy),
    usage: workspaceUsage(obj(o.usage)),
    lane_only: o.lane_only === true,
    bypasses: list(o.bypasses, (b) => ({
      chat: str(b.chat),
      host: optStr(b.host),
      begun: str(b.begun),
      ended: optStr(b.ended),
      how: str(b.how),
      files_total: num(b.files_total),
      files: strings(b.files),
    })),
    problems: strings(o.problems),
  }
}

const attention = (o: Obj): Attention => ({
  kind: str(o.kind),
  workspace: str(o.workspace),
  repo: optStr(o.repo),
  session: str(o.session),
  key: optStr(o.key),
  since: optStr(o.since),
  answer_recorded: optStr(o.answer_recorded),
  detail: optStr(o.detail),
  id: str(o.id),
  asked: str(o.asked),
  how: str(o.how),
  blocks: str(o.blocks),
  folder: str(o.folder),
  later: isObj(o.later) ? { until: optStr(o.later.until), note: optStr(o.later.note), at: optStr(o.later.at) } : null,
})

/** The hub document with every field present, or null when `raw` is not one. */
export function normalizeHub(raw: unknown): Hub | null {
  if (!isObj(raw) || !Array.isArray(raw.workspaces)) return null
  return {
    version: num(raw.version),
    generated_at: str(raw.generated_at),
    tool_version: str(raw.tool_version),
    registry_path: str(raw.registry_path),
    workspaces: list(raw.workspaces, workspace),
    attention: list(raw.attention, attention),
    keys: list(raw.keys, (o) => ({ name: str(o.name), kind: str(o.kind), added: optStr(o.added), store: str(o.store), fingerprint: str(o.fingerprint) })),
    problems: strings(raw.problems),
  }
}

/** The content of a filled data block, or null when it is not one. */
export function normalizeSnapshot(raw: unknown): Snapshot | null {
  if (!isObj(raw)) return null
  const hub = normalizeHub(raw.hub)
  if (!hub) return null
  const reports = Object.entries(obj(raw.reports)).filter((e): e is [string, string] => typeof e[1] === 'string')
  return { hub, reports: Object.fromEntries(reports) }
}
