import { describe, expect, test } from 'vitest'
import { normalizeHub } from '../api/normalize'
import type {
  AgentSkills, AgentUsage, Attention, AttemptUsage, Bypass, CardCount, CardSession, CopyRepo, Counts, CurrentCard, EarlierCard, Ended, Gate, GateDecisionCount, GateDecisions, GitState, Hub, Repo,
  RepoCurrent, Review, ReviewComment, ReviewMark, ReviewPart, SecretEvent, Session, SessionCopy, SessionUsage, SigningKey, Skills, Step, Sum, Task, TaskWait, TokenCounts, UsageAmount, UsageLimits, UsageRow, Workspace, WorkspaceUsage,
} from '../api/types'
import { cardsOf, emptySum, hasNoData, sumOf, utcDay } from '../lib/usage'
import { hub, reports } from './index'

// Every field of the contract, on every object. The compiler keeps these lists equal to the types.
const keysOf = <T>(fields: Record<keyof T, true>) => Object.keys(fields).sort()
const H = keysOf<Hub>({ version: true, generated_at: true, tool_version: true, registry_path: true, workspaces: true, attention: true, keys: true, problems: true })
const KY = keysOf<SigningKey>({ name: true, kind: true, added: true, store: true, fingerprint: true })
const W = keysOf<Workspace>({
  id: true, name: true, path: true, registered_at: true, source: true, temporary: true, availability: true, status: true, counts: true,
  updated_at: true, host: true, tracker: true, packs: true, agents: true, dispatch: true, spec_kit: true, constitution: true, vision: true,
  skills: true, gate_decisions: true, repos: true, sessions: true, copies: true, usage: true, lane_only: true, bypasses: true, problems: true,
})
const BY = keysOf<Bypass>({ chat: true, host: true, begun: true, ended: true, how: true, files_total: true, files: true })
const CO = keysOf<SessionCopy>({ path: true, session: true, repos: true, problem: true })
const CR = keysOf<CopyRepo>({ path: true, repo: true, branch: true, changed_files: true, problem: true })
const C = keysOf<Counts>({ sessions: true, in_progress: true, waiting_on_gate: true, failed: true, completed: true, legacy: true, secret_events: true })
const R = keysOf<Repo>({ id: true, path: true, role: true, packs: true, depends_on: true, own_install: true, git: true, status: true, current: true, problems: true })
const G = keysOf<GitState>({ branch: true, head: true, changed_files: true, read_at: true })
const RC = keysOf<RepoCurrent>({ session: true, key: true, state: true })
const S = keysOf<Session>({
  session: true, status: true, session_status: true, workflow_id: true, engine_run_id: true, engine_status: true, twin_status: true,
  engine_error: true, lock: true, attest: true, legacy: true, ended: true, current: true, steps: true, gates: true, secret_events: true,
  report: true, runs_total: true, problems: true, updated_at: true, repos: true, copy: true, review: true, usage: true, tasks: true,
})
const TA = keysOf<Task>({ id: true, title: true, files: true, repo: true, work_kind: true, state: true, waits_for: true, keys: true })
const TW = keysOf<TaskWait>({ id: true, why: true, open: true })
const RV = keysOf<Review>({
  round: true, review_id: true, opened_at: true, verdict: true, verdict_at: true, verdict_from: true, verdict_problem: true, verdict_back: true, verdict_new_round: true, answer_waiting: true, limit_reached: true, unread: true, parts: true, parts_total: true, marks: true, comments: true,
})
const RP = keysOf<ReviewPart>({ number: true, path: true, repo: true, state: true, approved_in: true, note: true, marks: true, loss: true })
const MK = keysOf<ReviewMark>({ kind: true, text: true, by: true })
const RM = keysOf<ReviewComment>({ id: true, kind: true, path: true, repo: true, lines: true, text: true, reply: true })
const SC = keysOf<CurrentCard>({ kind: true, key: true, step_id: true, role: true, agent: true, state: true, repo: true })
const ST = keysOf<Step>({
  key: true, step_id: true, task: true, role: true, agent: true, tier: true, state: true, attempt: true, refusals: true, opened_at: true,
  dispatched_at: true, closed_at: true, duration_s: true, result: true, gate_outcome: true, error: true, way: true, session: true, older_sessions: true, repo: true, usage: true,
})
const CS = keysOf<CardSession>({ host: true, state: true, since: true, why: true, title: true, open: true, open_command: true, stop: true, stop_command: true })
const GA = keysOf<Gate>({ gate: true, state: true, verdict: true, source: true, at: true, answer_recorded: true, answer_at: true })
const E = keysOf<Ended>({ how: true, at: true })
const A = keysOf<Attention>({ kind: true, workspace: true, repo: true, session: true, key: true, since: true, answer_recorded: true, detail: true, id: true, asked: true, how: true, blocks: true, folder: true, later: true })
const SK = keysOf<Skills>({ shared: true, agents: true, custom: true })
const SA = keysOf<AgentSkills>({ agent: true, skills: true })
const GD = keysOf<GateDecisions>({ count: true, replaced: true, per_gate: true })
const GP = keysOf<GateDecisionCount>({ gate: true, kind: true, count: true, answers: true })
const tokens: Record<keyof TokenCounts, true> = { calls: true, input: true, cache_read: true, cache_write: true, output: true }
const SUM = keysOf<Sum>({ ...tokens, tokens: true, credits: true, usd: true, calls_without_credits: true, calls_without_usd: true })
const UA = keysOf<UsageAmount>({ ...tokens, day: true, host: true, model: true, reasoning: true, credits: true, usd: true })
const AU = keysOf<AttemptUsage>({ attempt: true, agent: true, dispatched_at: true, link: true, why: true, from: true, to: true, amounts: true, agents: true })
const AG = keysOf<AgentUsage>({ id: true, parent: true, agent: true, title: true, from: true, to: true, amounts: true })
const EC = keysOf<EarlierCard>({ key: true, repo: true, attempts: true })
const SU = keysOf<SessionUsage>({
  state: true, collected_at: true, cards: true, cards_without_data: true, total: true, later_attempts: true, orchestration: true, earlier_cards: true, over_limits: true, problems: true,
})
const WU = keysOf<WorkspaceUsage>({ total: true, cards: true, cards_without_data: true, limits: true, rows: true, card_counts: true })
const UL = keysOf<UsageLimits>({ session_tokens: true, session_usd: true, session_credits: true })
const UR = keysOf<UsageRow>({ ...tokens, day: true, repo: true, agent: true, host: true, model: true, later_attempt: true, credits: true, usd: true, calls_without_credits: true, calls_without_usd: true })
const CC = keysOf<CardCount>({ day: true, repo: true, agent: true, cards: true, without_data: true })
// RunView.fs leaves these out instead of writing null, so each event type has its own set.
const SE: (keyof SecretEvent)[] = ['at', 'type', 'agent', 'tool', 'rule', 'key', 'file', 'line', 'commit', 'reason']

const has = (o: object, keys: string[]) => expect(Object.keys(o).sort()).toEqual(keys)
const sessions = hub.workspaces.flatMap((w) => w.sessions.map((s) => ({ w, s })))

const hasAttempt = (a: AttemptUsage) => {
  has(a, AU)
  a.amounts.forEach((x) => has(x, UA))
  for (const g of a.agents) {
    has(g, AG)
    g.amounts.forEach((x) => has(x, UA))
  }
}

/** Equal but for the last digits of a sum of fractions. */
function same(a: Sum, b: Sum) {
  const { usd, credits, ...rest } = a
  expect(rest).toEqual({ ...rest, ...Object.fromEntries(Object.entries(b).filter(([k]) => k !== 'usd' && k !== 'credits')) })
  for (const [x, y] of [[usd, b.usd], [credits, b.credits]] as const) {
    if (x === null || y === null) expect(x).toBe(y)
    else expect(x).toBeCloseTo(y, 5)
  }
}

describe('fixture', () => {
  test('every object has exactly the fields of the contract', () => {
    has(hub, H)
    hub.attention.forEach((a) => has(a, A))
    hub.keys.forEach((k) => has(k, KY))
    for (const w of hub.workspaces) {
      has(w, W)
      has(w.counts, C)
      has(w.skills, SK)
      w.skills.agents.forEach((x) => has(x, SA))
      has(w.usage, WU)
      has(w.usage.total, SUM)
      has(w.usage.limits, UL)
      w.usage.rows.forEach((x) => has(x, UR))
      w.usage.card_counts.forEach((x) => has(x, CC))
      has(w.gate_decisions, GD)
      w.gate_decisions.per_gate.forEach((x) => has(x, GP))
      w.bypasses.forEach((x) => has(x, BY))
      for (const c of w.copies) {
        has(c, CO)
        c.repos.forEach((r) => has(r, CR))
      }
      for (const r of w.repos) {
        has(r, R)
        if (r.git) has(r.git, G)
        r.current.forEach((c) => has(c, RC))
      }
    }
    for (const { s } of sessions) {
      has(s, S)
      if (s.ended) has(s.ended, E)
      if (s.review) {
        has(s.review, RV)
        s.review.parts?.forEach((p) => {
          has(p, RP)
          p.marks.forEach((m) => has(m, MK))
        })
        s.review.comments.forEach((c) => has(c, RM))
      }
      s.current.forEach((c) => has(c, SC))
      s.tasks?.forEach((t) => {
        has(t, TA)
        t.waits_for.forEach((x) => has(x, TW))
      })
      s.steps.forEach((x) => {
        has(x, ST)
        if (x.session) has(x.session, CS)
        for (const c of x.older_sessions) has(c, CS)
        x.usage?.forEach(hasAttempt)
      })
      has(s.usage, SU)
      has(s.usage.total, SUM)
      has(s.usage.later_attempts, SUM)
      s.usage.orchestration.forEach((x) => has(x, UA))
      s.usage.earlier_cards.forEach((c) => {
        has(c, EC)
        c.attempts.forEach(hasAttempt)
      })
      s.gates.forEach((g) => has(g, GA))
      for (const e of s.secret_events) {
        expect(SE).toEqual(expect.arrayContaining(Object.keys(e)))
        expect(Object.keys(e)).toEqual(expect.arrayContaining(['at', 'type']))
      }
    }
  })

  test('the parts agree with each other', () => {
    for (const w of hub.workspaces) {
      expect(w.repos.length).toBeGreaterThan(0)
      const count = (...st: string[]) => w.sessions.filter((s) => st.includes(s.status)).length
      expect(w.counts).toEqual({
        sessions: w.sessions.length,
        in_progress: count('in_progress'),
        waiting_on_gate: count('waiting_on_gate'),
        failed: count('failed', 'refused'),
        completed: count('completed'),
        legacy: w.sessions.filter((s) => s.legacy || (s.status === 'none' && s.session_status !== null)).length,
        secret_events: w.sessions.reduce((n, s) => n + s.secret_events.length, 0),
      })
      for (const s of w.sessions) if (s.copy !== null) expect(w.copies.map((c) => [c.path, c.session])).toContainEqual([s.copy, s.session])
      for (const r of w.repos) {
        const current = w.sessions.flatMap((s) => s.current.filter((c) => c.repo === r.id).map((c) => ({ session: s.session, key: c.key, state: c.state })))
        expect(r.current).toEqual(current)
        if (r.own_install) expect(hub.workspaces.some((x) => x.id === r.own_install)).toBe(true)
      }
    }
    const gates = sessions.filter(({ w }) => !w.temporary).flatMap(({ w, s }) => s.gates.filter((g) => g.state === 'pending').map((g) => `${w.id}/${s.session}/${g.gate}/${g.answer_recorded}`))
    expect(hub.attention.filter((a) => a.kind === 'gate').map((a) => `${a.workspace}/${a.session}/${a.key}/${a.answer_recorded}`).sort()).toEqual(gates.sort())
    const since = hub.attention.map((a) => a.since)
    expect(since).toEqual([...since].sort())
  })

  test('usage adds up: attempts and main chat to the session, sessions to the rows, rows to the total', () => {
    for (const w of hub.workspaces) {
      const main = w.repos.some((r) => r.id === '.') ? '.' : null
      const count = { cards: 0, lacking: 0 }
      const rows = new Map<string, UsageAmount[]>()
      const cards = new Map<string, { cards: number; without_data: number }>()
      const add = (key: unknown[], xs: UsageAmount[]) => xs.forEach((x) => {
        const k = JSON.stringify([x.day, ...key, x.host, x.model])
        rows.set(k, [...(rows.get(k) ?? []), x])
      })
      for (const s of w.sessions) {
        const all = cardsOf(s)
        const amounts = all.flatMap((c) => c.attempts.flatMap((a) => a.amounts))
        same(sumOf([...amounts, ...s.usage.orchestration]), s.usage.total)
        same(sumOf(all.flatMap((c) => c.attempts.filter((a) => a.attempt > 1).flatMap((a) => a.amounts))), s.usage.later_attempts)
        const lacking = all.filter((c) => c.attempts.some(hasNoData)).length
        expect([s.usage.cards, s.usage.cards_without_data]).toEqual([all.length, lacking])
        count.cards += all.length
        count.lacking += lacking
        add([main, null, false], s.usage.orchestration)
        for (const c of all) {
          expect(c.attempts.length).toBeGreaterThan(0)
          const repo = c.repo ?? main
          for (const a of c.attempts) {
            expect(a.why === null).toBe(!hasNoData(a))
            if (hasNoData(a)) expect(a.amounts).toEqual([])
            add([repo, a.agent, a.attempt > 1], a.amounts)
          }
          const k = JSON.stringify([utcDay(c.attempts[0]!.dispatched_at), repo, c.attempts[0]!.agent])
          const old = cards.get(k) ?? { cards: 0, without_data: 0 }
          cards.set(k, { cards: old.cards + 1, without_data: old.without_data + (c.attempts.some(hasNoData) ? 1 : 0) })
        }
        if (s.usage.state !== 'collected') expect([s.usage.collected_at, s.usage.total]).toEqual([null, emptySum()])
      }
      same(sumOf(w.usage.rows), w.usage.total)
      expect([w.usage.cards, w.usage.cards_without_data]).toEqual([count.cards, count.lacking])
      expect(w.usage.rows).toHaveLength(rows.size)
      for (const r of w.usage.rows) same(sumOf([r]), sumOf(rows.get(JSON.stringify([r.day, r.repo, r.agent, r.later_attempt, r.host, r.model])) ?? []))
      expect(w.usage.card_counts.map(({ day, repo, agent, ...n }) => [JSON.stringify([day, repo, agent]), n]).sort()).toEqual([...cards].sort())
    }
    const over = sessions.filter(({ w, s }) => !w.temporary && ['failed', 'refused', 'in_progress', 'waiting_on_gate'].includes(s.status) && s.usage.over_limits.length > 0)
    expect(hub.attention.filter((a) => a.kind === 'usage_limit').map((a) => [a.workspace, a.session, a.key, a.since, a.detail]).sort())
      .toEqual(over.map(({ w, s }) => [w.id, s.session, null, s.usage.collected_at, s.usage.over_limits.join('; ')]).sort())
  })

  test('the agents of an attempt made all its calls, and their parents worked on it too', () => {
    for (const { s } of sessions) {
      for (const a of cardsOf(s).flatMap((c) => c.attempts)) {
        if (a.agents.length === 0) continue
        same(sumOf(a.agents.flatMap((g) => g.amounts)), sumOf(a.amounts))
        for (const g of a.agents) if (g.parent !== null) expect(a.agents.some((x) => x.id === g.parent)).toBe(true)
        expect(new Set(a.agents.map((g) => g.id)).size).toBe(a.agents.length)
        expect(a.agents.map((g) => g.from)).toEqual(a.agents.map((g) => g.from).sort())
      }
    }
  })

  test('the tasks agree with the steps and with each other', () => {
    for (const { s } of sessions) {
      for (const t of s.tasks ?? []) {
        const steps = t.keys.map((k) => s.steps.find((x) => x.key === k)!)
        for (const x of steps) expect(x.task).toBe(t.id)
        const accepted = (id: string) => ['in_review', 'done'].includes(s.tasks!.find((x) => x.id === id)!.state)
        for (const w of t.waits_for) expect(w.open).toBe(!accepted(w.id))
        if (t.state === 'waiting' || t.state === 'ready') expect([steps.length, t.waits_for.some((w) => w.open)]).toEqual([0, t.state === 'waiting'])
        else expect(steps.at(-1)!.state).toBe(t.state === 'in_progress' ? 'dispatched' : t.state === 'failed' ? 'failed' : 'closed')
      }
    }
    const tasks = sessions.flatMap(({ s }) => s.tasks ?? [])
    expect(new Set(tasks.map((t) => t.state))).toEqual(new Set(['waiting', 'ready', 'in_progress', 'failed', 'in_review', 'done']))
    expect(new Set(tasks.flatMap((t) => t.waits_for.map((w) => w.why)))).toEqual(new Set(['tracker', 'files']))
    expect(sessions.some(({ s }) => s.tasks === null)).toBe(true)
    expect(sessions.some(({ s }) => s.tasks?.length === 0)).toBe(true)
  })

  test('covers the cases of usage', () => {
    const cards = sessions.flatMap(({ s }) => cardsOf(s))
    const attempts = cards.flatMap((c) => c.attempts)
    const amounts = [...attempts.flatMap((a) => a.amounts), ...sessions.flatMap(({ s }) => s.usage.orchestration)]
    expect(new Set(attempts.map((a) => a.link))).toEqual(new Set(['exact', 'by_time', 'none']))
    expect(new Set(sessions.map(({ s }) => s.usage.state))).toEqual(new Set(['collected', 'not_collected', 'damaged']))
    const has = (host: string, field: 'usd' | 'credits', known: boolean) => expect(amounts.some((x) => x.host === host && (x[field] !== null) === known)).toBe(true)
    has('claude', 'usd', true)
    has('claude', 'usd', false)
    has('copilot', 'credits', true)
    has('copilot', 'credits', false)
    expect(attempts.some((a) => a.attempt > 1 && a.amounts.length > 0)).toBe(true)
    expect(cards.some((c) => c.earlier)).toBe(true)
    expect(sessions.some(({ s }) => s.usage.problems.length > 0)).toBe(true)
    expect(attempts.some((a) => new Set(a.amounts.map((x) => x.day)).size > 1)).toBe(true)
  })

  test('covers the cases the pages must handle', () => {
    expect(new Set(hub.workspaces.map((w) => w.availability))).toEqual(new Set(['ok', 'path_unavailable', 'not_installed', 'manifest_error']))
    expect(new Set(hub.attention.map((a) => a.kind))).toEqual(new Set(['gate', 'failed', 'refused', 'usage_limit', 'key_change', 'session']))
    expect(hub.attention.some((a) => a.answer_recorded)).toBe(true)
    expect(hub.attention.some((a) => a.later)).toBe(true)
    expect(new Set(hub.attention.map((a) => a.id)).size).toBe(hub.attention.length)
    const comments = sessions.flatMap(({ s }) => s.review?.comments ?? [])
    expect(new Set(comments.map((c) => `${c.kind} ${c.reply !== null}`))).toEqual(new Set(['change true', 'change false', 'remark false']))
    expect(hub.workspaces.some((w) => w.temporary)).toBe(true)
    expect(sessions.some(({ s }) => s.copy !== null)).toBe(true)
    expect(hub.workspaces.some((w) => w.copies.some((c) => c.problem !== null))).toBe(true)
    const types = new Set(sessions.flatMap(({ s }) => s.secret_events.map((e) => e.type)))
    expect(types).toEqual(new Set(['secret_seen', 'secret_detected', 'secret_scan_failed']))
    const withReport = sessions.filter(({ s }) => s.report).map(({ w, s }) => `${w.id}/${s.session}`)
    expect(Object.keys(reports)).toEqual(withReport)
  })

  test('is unchanged by reading it', () => {
    expect(normalizeHub(JSON.parse(JSON.stringify(hub)))).toEqual({
      ...hub,
      // `line` may be a number or text; the UI keeps it as text.
      workspaces: hub.workspaces.map((w) => ({
        ...w,
        sessions: w.sessions.map((s) => ({ ...s, secret_events: s.secret_events.map((e) => (e.line === undefined ? e : { ...e, line: String(e.line) })) })),
      })),
    })
  })
})
