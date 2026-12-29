import type { AttemptUsage, CardCount, Session, Step, Sum, UsageAmount, UsageRow, Workspace } from '../api/types'
import { repoName } from './hub'
import type { Route } from './route'
import { humanize } from './status'

// Sums, periods and rankings of what the agents spent. Two rules hold everywhere (FR-031, FR-032): what is not known is
// null or counted next to the sum, never zero, and AI credits and dollars are never added up or compared.

// ---------------------------------------------------------------------------
// What the reader chose
// ---------------------------------------------------------------------------

export const periods = ['7d', '30d', 'all'] as const
export type Period = (typeof periods)[number]
export const groups = ['workspace', 'repo', 'agent', 'model'] as const
export type Group = (typeof groups)[number]
export const measures = ['usd', 'credits', 'tokens'] as const
export type Measure = (typeof measures)[number]

export interface UsageView {
  period: Period
  group: Group
  /** What the lists are ranked by. Null: the first measure that has numbers. */
  rank: Measure | null
  temporary: boolean
}

export const defaultUsageView: UsageView = { period: '30d', group: 'workspace', rank: null, temporary: false }

/** A stored view with every bad value replaced by its default. */
export function readUsageView(raw: unknown): UsageView {
  const o = typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>) : {}
  return {
    period: periods.find((p) => p === o.period) ?? defaultUsageView.period,
    group: groups.find((g) => g === o.group) ?? defaultUsageView.group,
    rank: measures.find((m) => m === o.rank) ?? null,
    temporary: o.temporary === true,
  }
}

// ---------------------------------------------------------------------------
// Days
// ---------------------------------------------------------------------------

const DAY_MS = 86_400_000
const dayOf = (ms: number) => new Date(ms).toISOString().slice(0, 10)
const addDays = (day: string, n: number) => dayOf(Date.parse(day) + n * DAY_MS)

/** The UTC day of a time of the document. */
export function utcDay(iso: string | null): string | null {
  const at = iso === null ? NaN : Date.parse(iso)
  return Number.isNaN(at) ? null : dayOf(at)
}

export interface Range {
  /** First day, or null for everything. */
  from: string | null
  /** The day the data was made. */
  to: string
}

/** 7 days are the day the data was made and the six before it. */
export function rangeOf(period: Period, madeAt: number): Range {
  const to = dayOf(madeAt)
  return { from: period === 'all' ? null : addDays(to, period === '7d' ? -6 : -29), to }
}

/** A day that is not known is only in "all". */
export const inRange = (day: string | null, range: Range) => range.from === null || (day !== null && day >= range.from)

// ---------------------------------------------------------------------------
// Sums
// ---------------------------------------------------------------------------

export const emptySum = (): Sum => ({
  calls: 0, tokens: 0, input: 0, cache_read: 0, cache_write: 0, output: 0, credits: null, usd: null, calls_without_credits: 0, calls_without_usd: 0,
})

function add(sum: Sum, x: UsageAmount | UsageRow): void {
  sum.calls += x.calls
  sum.input += x.input
  sum.cache_read += x.cache_read
  sum.cache_write += x.cache_write
  sum.output += x.output
  sum.tokens += x.input + x.cache_read + x.cache_write + x.output
  if (x.credits !== null) sum.credits = (sum.credits ?? 0) + x.credits
  if (x.usd !== null) sum.usd = (sum.usd ?? 0) + x.usd
  if ('calls_without_usd' in x) {
    sum.calls_without_credits += x.calls_without_credits
    sum.calls_without_usd += x.calls_without_usd
  } else {
    if (x.host === 'copilot' && x.credits === null) sum.calls_without_credits += x.calls
    if (x.host === 'claude' && x.usd === null) sum.calls_without_usd += x.calls
  }
}

export function sumOf(items: Iterable<UsageAmount | UsageRow>): Sum {
  const sum = emptySum()
  for (const x of items) add(sum, x)
  return sum
}

/** A sum, and how many of the cards behind it lack data. */
export interface Tally {
  sum: Sum
  cards: number
  /** Cards with at least one attempt without data. */
  lacking: number
}

const emptyTally = (): Tally => ({ sum: emptySum(), cards: 0, lacking: 0 })

/** What a list can be ranked by. Null: there is no such number. */
export const amountOf = (sum: Sum, measure: Measure): number | null => (measure === 'tokens' ? (sum.calls > 0 ? sum.tokens : null) : sum[measure])

export const measuresOf = (sum: Sum): Measure[] => measures.filter((m) => m === 'tokens' || sum[m] !== null)

/** The chosen measure if it has numbers here, else the first that has. */
export function rankBy(chosen: Measure | null, sum: Sum): Measure {
  const all = measuresOf(sum)
  return all.find((m) => m === chosen) ?? all[0] ?? 'tokens'
}

function ranked<T extends { sum: Sum }>(items: T[], measure: Measure): T[] {
  const by = (m: Measure) => (a: T, b: T) => (amountOf(b.sum, m) ?? -1) - (amountOf(a.sum, m) ?? -1)
  return items.sort((a, b) => by(measure)(a, b) || by('tokens')(a, b))
}

// ---------------------------------------------------------------------------
// The part of the document a page shows
// ---------------------------------------------------------------------------

export interface Slice {
  range: Range
  workspaces: Workspace[]
  rows: { workspace: Workspace; row: UsageRow }[]
  counts: { workspace: Workspace; count: CardCount }[]
  total: Tally
  /** Cards without a day of first dispatch: in "all" they are counted, in a period they cannot be. */
  undated: number
}

export function sliceOf(workspaces: Workspace[], range: Range): Slice {
  const slice: Slice = { range, workspaces, rows: [], counts: [], total: emptyTally(), undated: 0 }
  for (const workspace of workspaces) {
    for (const row of workspace.usage.rows) {
      if (!inRange(row.day, range)) continue
      slice.rows.push({ workspace, row })
      add(slice.total.sum, row)
    }
    for (const count of workspace.usage.card_counts) {
      if (count.day === null) slice.undated += count.cards
      if (!inRange(count.day, range)) continue
      slice.counts.push({ workspace, count })
      slice.total.cards += count.cards
      slice.total.lacking += count.without_data
    }
  }
  return slice
}

export const orchestrationName = 'Orchestration (the main chat)'

export const hostName = (host: string) => (host === 'claude' ? 'Claude Code' : host === 'copilot' ? 'GitHub Copilot' : humanize(host))

export interface GroupTally extends Tally {
  key: string
  name: string
  note: string | null
  to: Route | null
}

type Place = Pick<GroupTally, 'key' | 'name' | 'note' | 'to'>

function placeOf(group: Group, w: Workspace, x: { repo: string | null; agent: string | null; host?: string; model?: string }): Place {
  if (group === 'workspace') return { key: w.id, name: w.name, note: null, to: { kind: 'workspace', workspace: w.id } }
  if (group === 'agent') return x.agent === null ? { key: 'main', name: orchestrationName, note: null, to: null } : { key: `agent ${x.agent}`, name: x.agent || 'Agent not named', note: null, to: null }
  if (group === 'model') return { key: `${x.host} ${x.model}`, name: x.model || 'Model not named', note: hostName(x.host ?? ''), to: null }
  if (x.repo === null) return { key: `${w.id} ${x.agent === null ? 'main' : 'none'}`, name: x.agent === null ? orchestrationName : 'In no single repo', note: w.name, to: null }
  const known = w.repos.some((r) => r.id === x.repo)
  return { key: `${w.id} repo ${x.repo}`, name: repoName(x.repo), note: w.name, to: known ? { kind: 'repo', workspace: w.id, repo: x.repo } : null }
}

/** The slice split one way, largest first. The groups add up to its total. */
export function groupBy(slice: Slice, group: Group, measure: Measure): GroupTally[] {
  const found = new Map<string, GroupTally>()
  const at = (place: Place): GroupTally => {
    let g = found.get(place.key)
    if (!g) found.set(place.key, (g = { ...place, ...emptyTally() }))
    return g
  }
  for (const { workspace, row } of slice.rows) add(at(placeOf(group, workspace, row)).sum, row)
  // A card does not belong to one model.
  if (group !== 'model') {
    for (const { workspace, count } of slice.counts) {
      const g = at(placeOf(group, workspace, count))
      g.cards += count.cards
      g.lacking += count.without_data
    }
  }
  return ranked([...found.values()].sort((a, b) => a.name.localeCompare(b.name)), measure)
}

/** First attempts, later attempts and the main chat: together the total. */
export function byAttempt(slice: Slice): { first: Sum; later: Sum; orchestration: Sum } {
  const out = { first: emptySum(), later: emptySum(), orchestration: emptySum() }
  for (const { row } of slice.rows) add(row.agent === null ? out.orchestration : row.later_attempt ? out.later : out.first, row)
  return out
}

// ---------------------------------------------------------------------------
// Sessions and steps
// ---------------------------------------------------------------------------

/** A step for a human or a gate has no agent that could spend anything. */
export const isHumanStep = (s: Pick<Step, 'role' | 'agent'>) => s.role === 'gate' || s.role === 'human' || s.agent === 'human' || s.agent === ''

export interface Card {
  key: string
  repo: string | null
  agent: string
  /** From an earlier engine run: it is not among the steps. */
  earlier: boolean
  attempts: AttemptUsage[]
}

export function cardsOf(s: Session): Card[] {
  const cards: Card[] = []
  for (const x of s.steps) if (x.usage !== null) cards.push({ key: x.key, repo: x.repo, agent: x.usage[0]?.agent ?? x.agent, earlier: false, attempts: x.usage })
  for (const x of s.usage.earlier_cards) cards.push({ key: x.key, repo: x.repo, agent: x.attempts[0]?.agent ?? '', earlier: true, attempts: x.attempts })
  return cards
}

export const hasNoData = (a: AttemptUsage) => a.link === 'none'
const startedOn = (c: Card) => utcDay(c.attempts[0]?.dispatched_at ?? null)

function addInRange(sum: Sum, amounts: UsageAmount[], range: Range): void {
  for (const x of amounts) if (inRange(x.day, range)) add(sum, x)
}

export interface SessionTally extends Tally {
  workspace: Workspace
  session: Session
}

export interface StepTally {
  workspace: Workspace
  session: Session
  card: Card
  sum: Sum
  /** Attempts without data. */
  lacking: number
}

/** Every session and step with calls in the range, largest first. */
export function spenders(workspaces: Workspace[], range: Range, measure: Measure): { sessions: SessionTally[]; steps: StepTally[] } {
  const sessions: SessionTally[] = []
  const steps: StepTally[] = []
  for (const workspace of workspaces) {
    for (const session of workspace.sessions) {
      const all: SessionTally = { workspace, session, ...emptyTally() }
      addInRange(all.sum, session.usage.orchestration, range)
      for (const card of cardsOf(session)) {
        const lacking = card.attempts.filter(hasNoData).length
        if (inRange(startedOn(card), range)) {
          all.cards += 1
          if (lacking > 0) all.lacking += 1
        }
        const step: StepTally = { workspace, session, card, sum: emptySum(), lacking }
        for (const a of card.attempts) {
          addInRange(step.sum, a.amounts, range)
          addInRange(all.sum, a.amounts, range)
        }
        if (step.sum.calls > 0) steps.push(step)
      }
      if (all.sum.calls > 0) sessions.push(all)
    }
  }
  return { sessions: ranked(sessions, measure), steps: ranked(steps, measure) }
}

/** What makes up one session. `steps`, `earlier` and `orchestration` together are its total. */
export function sessionParts(s: Session): { steps: Tally; earlier: Tally; orchestration: Sum } {
  const of = (earlier: boolean): Tally => {
    const cards = cardsOf(s).filter((c) => c.earlier === earlier)
    return { sum: sumOf(cards.flatMap((c) => c.attempts.flatMap((a) => a.amounts))), cards: cards.length, lacking: cards.filter((c) => c.attempts.some(hasNoData)).length }
  }
  return { steps: of(false), earlier: of(true), orchestration: sumOf(s.usage.orchestration) }
}

const lackingLater = (c: Card, range: Range) => c.attempts.filter((a) => a.attempt > 1 && hasNoData(a) && inRange(utcDay(a.dispatched_at), range)).length

/** Later attempts without data: no row tells of them, so a sum of later attempts must say so. */
export function laterWithoutData(sessions: Session[], range: Range): number {
  let n = 0
  for (const s of sessions) for (const c of cardsOf(s)) n += lackingLater(c, range)
  return n
}

export interface ModelSum {
  host: string
  model: string
  sum: Sum
}

export function sessionModels(s: Session): ModelSum[] {
  const found = new Map<string, ModelSum>()
  for (const x of [...cardsOf(s).flatMap((c) => c.attempts.flatMap((a) => a.amounts)), ...s.usage.orchestration]) {
    const key = `${x.host} ${x.model}`
    let m = found.get(key)
    if (!m) found.set(key, (m = { host: x.host, model: x.model, sum: emptySum() }))
    add(m.sum, x)
  }
  return ranked([...found.values()], 'tokens')
}

/** Work was done for the session, so usage could be known. A legacy or empty session has nothing to collect. */
export const couldHaveUsage = (s: Session) => s.usage.state === 'damaged' || s.usage.cards > 0 || s.steps.some((x) => !isHumanStep(x))

export interface SessionRef {
  workspace: Workspace
  session: Session
}

/** Sessions with work in the range that the numbers know nothing about. */
export function uncollected(workspaces: Workspace[], range: Range): { missing: SessionRef[]; damaged: SessionRef[] } {
  const out: { missing: SessionRef[]; damaged: SessionRef[] } = { missing: [], damaged: [] }
  for (const workspace of workspaces) {
    for (const session of workspace.sessions) {
      if (session.usage.state === 'collected' || !couldHaveUsage(session)) continue
      const days = [...session.steps.map((x) => utcDay(x.dispatched_at ?? x.opened_at)), utcDay(session.updated_at)]
      if (days.some((d) => inRange(d, range))) out[session.usage.state === 'damaged' ? 'damaged' : 'missing'].push({ workspace, session })
    }
  }
  return out
}

/** Nothing of this workspace was ever collected: its zeros mean "not known". */
export const isCollected = (w: Workspace) => w.usage.rows.length > 0 || w.sessions.some((s) => s.usage.state === 'collected')

// ---------------------------------------------------------------------------
// Over time
// ---------------------------------------------------------------------------

export interface Bucket extends Tally {
  from: string
  to: string
}

export interface Timeline {
  unit: 'day' | 'week' | 'month'
  /** Without gaps: a day without calls has a sum of nothing. */
  buckets: Bucket[]
}

/** Bars that still fit side by side on a phone. */
const MOST = 45

const realDay = (day: string | null): day is string => day !== null && /^2\d{3}-\d{2}-\d{2}$/.test(day) && !Number.isNaN(Date.parse(day))

/** The slice per day, or per week (from Monday) or month when there are too many days. */
export function timeline(slice: Slice): Timeline {
  const days = [...slice.rows.map((r) => r.row.day), ...slice.counts.map((c) => c.count.day)].filter(realDay)
  const first = slice.range.from ?? days.reduce((a, b) => (b < a ? b : a), slice.range.to)
  const last = days.reduce((a, b) => (b > a ? b : a), slice.range.to)
  const span = (Date.parse(last) - Date.parse(first)) / DAY_MS + 1
  const unit = span <= MOST ? 'day' : span <= MOST * 7 ? 'week' : 'month'
  const start = (day: string) =>
    unit === 'day' ? day : unit === 'month' ? `${day.slice(0, 7)}-01` : addDays(day, -((new Date(day).getUTCDay() + 6) % 7))
  const after = (from: string) => (unit === 'day' ? addDays(from, 1) : unit === 'week' ? addDays(from, 7) : start(addDays(from, 31)))
  const buckets = new Map<string, Bucket>()
  for (let from = start(first); from <= last; from = after(from)) buckets.set(from, { from, to: addDays(after(from), -1), ...emptyTally() })
  for (const { row } of slice.rows) {
    const b = realDay(row.day) ? buckets.get(start(row.day)) : undefined
    if (b) add(b.sum, row)
  }
  for (const { count } of slice.counts) {
    const b = realDay(count.day) ? buckets.get(start(count.day)) : undefined
    if (!b) continue
    b.cards += count.cards
    b.lacking += count.without_data
  }
  return { unit, buckets: [...buckets.values()] }
}

/** The bucket spent more than its bar shows. */
export const isPartial = (b: Tally, measure: Measure) =>
  b.lacking > 0 || (measure === 'usd' && b.sum.calls_without_usd > 0) || (measure === 'credits' && b.sum.calls_without_credits > 0)
