import { describe, expect, test } from 'vitest'
import { normalizeHub } from '../api/normalize'
import type { AttemptUsage, Session, Step, Sum, UsageAmount, UsageRow, Workspace } from '../api/types'
import { hub, workspaceNamed } from '../fixtures'
import {
  byAttempt, cardsOf, defaultUsageView, emptySum, groupBy, groups, inRange, isPartial, laterWithoutData, measures, rangeOf, rankBy, readUsageView, sessionModels, sessionParts, sliceOf,
  spenders, sumOf, timeline, uncollected, utcDay,
} from './usage'
import type { Period, Range } from './usage'

const madeAt = Date.parse(hub.generated_at)
const all = hub.workspaces
const slice = (period: Period, from = all) => sliceOf(from, rangeOf(period, madeAt))

const same = (a: Sum, b: Sum) => {
  for (const key of Object.keys(a) as (keyof Sum)[]) {
    if (a[key] === null || b[key] === null) expect([key, a[key]]).toEqual([key, b[key]])
    else expect(a[key]).toBeCloseTo(b[key], 5)
  }
}
const plus = (...sums: Sum[]): Sum => sums.reduce((a, b) => {
  const add = (x: number | null, y: number | null) => (x === null ? y : y === null ? x : x + y)
  return Object.fromEntries((Object.keys(a) as (keyof Sum)[]).map((k) => [k, add(a[k], b[k])])) as unknown as Sum
}, emptySum())

const amount = (x: Partial<UsageAmount> = {}): UsageAmount => ({
  day: '2026-12-22', host: 'claude', model: 'm', calls: 1, input: 1, cache_read: 0, cache_write: 0, output: 0, reasoning: null, credits: null, usd: null, ...x,
})

describe('periods', () => {
  test('7 days are the day of the data and the six before it, in UTC', () => {
    expect(rangeOf('7d', madeAt)).toEqual({ from: '2026-12-16', to: '2026-12-22' })
    expect(rangeOf('30d', madeAt)).toEqual({ from: '2026-11-23', to: '2026-12-22' })
    expect(rangeOf('all', madeAt)).toEqual({ from: null, to: '2026-12-22' })
    // Late in the evening west of Greenwich it is the next day already.
    expect(rangeOf('7d', Date.parse('2026-12-22T23:30:00-05:00')).to).toBe('2026-12-23')
    expect(utcDay('2026-12-22T23:30:00-05:00')).toBe('2026-12-23')
    expect(utcDay('soon')).toBeNull()
  })

  test('both ends count, and an unknown day is only in "all"', () => {
    const range = rangeOf('7d', madeAt)
    expect(['2026-12-15', '2026-12-16', '2026-12-22', null].map((d) => inRange(d, range))).toEqual([false, true, true, false])
    expect(inRange(null, rangeOf('all', madeAt))).toBe(true)
  })

  test('the numbers change with the period', () => {
    const tokens = (['7d', '30d', 'all'] as const).map((p) => slice(p).total.sum.tokens)
    expect(tokens[0]).toBeGreaterThan(0)
    expect(tokens[1]).toBe(tokens[0]! + workspaceNamed('platform').usage.total.tokens)
    expect(tokens[2]).toBe(tokens[1]! + workspaceNamed('inventory').usage.total.tokens)
    expect((['7d', '30d', 'all'] as const).map((p) => slice(p).total.sum.credits)).toEqual([null, 45.89, 45.89])
    expect((['7d', '30d', 'all'] as const).map((p) => slice(p).total.cards)).toEqual([27, 31, 33])
  })
})

describe('sums', () => {
  test('in "all" the rows and cards of a workspace are its total', () => {
    for (const w of all) {
      const { total } = slice('all', [w])
      same(total.sum, w.usage.total)
      expect([total.cards, total.lacking]).toEqual([w.usage.cards, w.usage.cards_without_data])
    }
  })

  test('credits and dollars stay apart, and what is missing is counted', () => {
    const sum = sumOf([amount({ usd: 1.5 }), amount({ calls: 4 }), amount({ host: 'copilot', credits: 2, calls: 3 }), amount({ host: 'copilot', calls: 7 })])
    expect(sum).toMatchObject({ usd: 1.5, credits: 2, calls: 15, calls_without_usd: 4, calls_without_credits: 7 })
    expect(sumOf([amount()])).toMatchObject({ usd: null, credits: null, calls_without_usd: 1, calls_without_credits: 0 })
    expect(sumOf([])).toEqual(emptySum())
  })

  test.each(['7d', '30d', 'all'] as const)('every split of %s adds up to its total', (period) => {
    const s = slice(period)
    for (const g of groups) {
      const parts = groupBy(s, g, 'tokens')
      same(plus(...parts.map((p) => p.sum)), s.total.sum)
      if (g !== 'model') expect([parts.reduce((n, p) => n + p.cards, 0), parts.reduce((n, p) => n + p.lacking, 0)]).toEqual([s.total.cards, s.total.lacking])
    }
    const { first, later, orchestration } = byAttempt(s)
    same(plus(first, later, orchestration), s.total.sum)
    same(plus(...timeline(s).buckets.map((b) => b.sum)), s.total.sum)
    same(plus(...spenders(all, s.range, 'tokens').sessions.map((x) => x.sum)), s.total.sum)
    const mainChats = sumOf(all.flatMap((w) => w.sessions.flatMap((x) => x.usage.orchestration.filter((a) => inRange(a.day, s.range)))))
    same(orchestration, mainChats)
    same(plus(...spenders(all, s.range, 'tokens').steps.map((x) => x.sum), mainChats), s.total.sum)
  })

  test('the parts and the models of a session add up to its total', () => {
    for (const s of all.flatMap((w) => w.sessions)) {
      const { steps, earlier, orchestration } = sessionParts(s)
      same(plus(steps.sum, earlier.sum, orchestration), s.usage.total)
      expect([steps.cards + earlier.cards, steps.lacking + earlier.lacking]).toEqual([s.usage.cards, s.usage.cards_without_data])
      same(plus(...sessionModels(s).map((m) => m.sum)), s.usage.total)
    }
  })
})

test('a later attempt without data is counted in its period', () => {
  const sessions = all.flatMap((w) => w.sessions)
  expect(laterWithoutData(sessions, rangeOf('7d', madeAt))).toBe(2)
  expect(laterWithoutData(sessions, { from: '2026-12-20', to: '2026-12-22' })).toBe(1)
})

describe('splits', () => {
  test('a repo is the repo of its workspace, and the main chat is not "no repo"', () => {
    const s = slice('all')
    const repos = groupBy(s, 'repo', 'tokens')
    expect(repos.filter((r) => r.name === 'Workspace folder').length).toBeGreaterThan(1)
    const shop = repos.filter((r) => r.note === 'Shop')
    expect(shop.map((r) => r.name).sort()).toEqual(['In no single repo', 'Orchestration (the main chat)', 'shop-api', 'shop-web'])
    expect(shop.find((r) => r.name === 'shop-api')?.to).toEqual({ kind: 'repo', workspace: workspaceNamed('Shop').id, repo: 'shop-api' })
  })

  test('a workspace that lacks all data is listed, not left out', () => {
    expect(groupBy(slice('7d'), 'workspace', 'usd').find((g) => g.name === 'notifications')).toMatchObject({ cards: 1, lacking: 1, sum: { calls: 0 } })
  })
})

describe('rankings', () => {
  test('by the chosen measure, those without it last', () => {
    const { sessions } = spenders(all, rangeOf('30d', madeAt), 'credits')
    expect(sessions[0]?.session.session).toBe('20261203-rate-limits')
    expect(spenders(all, rangeOf('30d', madeAt), 'usd').sessions.map((x) => x.sum.usd)).toEqual([...sessions.map((x) => x.sum.usd)].sort((a, b) => (b ?? -1) - (a ?? -1)))
    for (const m of measures) {
      const values = spenders(all, rangeOf('all', madeAt), m).steps.map((x) => (m === 'tokens' ? x.sum.tokens : x.sum[m]) ?? -1)
      expect(values).toEqual([...values].sort((a, b) => b - a))
    }
  })

  test('a measure without numbers in the period is not used', () => {
    expect(rankBy('credits', slice('7d').total.sum)).toBe('usd')
    expect(rankBy('credits', slice('30d').total.sum)).toBe('credits')
    expect(rankBy(null, slice('30d', [workspaceNamed('platform')]).total.sum)).toBe('credits')
    expect(rankBy('usd', emptySum())).toBe('tokens')
  })

  test('a step counts only its calls in the period', () => {
    const range: Range = { from: '2026-12-04', to: '2026-12-22' }
    const step = spenders([workspaceNamed('platform')], range, 'credits').steps.find((x) => x.card.key === 'fan__impl__0')
    expect(step?.sum.credits).toBe(6.18)
  })
})

test('sessions without data are named; those without any work are not', () => {
  const { missing, damaged } = uncollected(all, rangeOf('7d', madeAt))
  expect(missing.map((x) => x.session.session)).toEqual(['20261222-invoice-export'])
  expect(damaged.map((x) => x.session.session)).toEqual(['20261222-weekly-digest'])
  expect(uncollected(all, { from: '2027-01-01', to: '2027-01-07' })).toEqual({ missing: [], damaged: [] })
})

describe('over time', () => {
  const at = (...days: string[]): Workspace => {
    const w = workspaceNamed('billing')
    const row: UsageRow = { ...w.usage.rows[0]!, calls: 1 }
    return { ...w, usage: { ...w.usage, card_counts: [], rows: days.map((day) => ({ ...row, day })) } }
  }

  test('every day has a bar, also one without calls', () => {
    const { unit, buckets } = timeline(slice('7d'))
    expect(unit).toBe('day')
    expect(buckets.map((b) => b.from)).toEqual(['2026-12-16', '2026-12-17', '2026-12-18', '2026-12-19', '2026-12-20', '2026-12-21', '2026-12-22'])
    expect(buckets.map((b) => b.sum.calls > 0)).toEqual([false, false, false, true, false, false, true])
    expect(timeline(slice('30d')).buckets).toHaveLength(30)
  })

  test('many days become weeks from Monday, then months', () => {
    const weeks = timeline(slice('all', [at('2026-10-21', '2026-12-22')]))
    expect(weeks.unit).toBe('week')
    expect(weeks.buckets[0]).toMatchObject({ from: '2026-10-19', to: '2026-10-25' })
    expect(weeks.buckets.at(-1)).toMatchObject({ from: '2026-12-21', to: '2026-12-27' })
    const months = timeline(slice('all', [at('2024-01-31', '2026-12-22')]))
    expect(months.unit).toBe('month')
    expect(months.buckets).toHaveLength(36)
    expect(months.buckets[1]).toMatchObject({ from: '2024-02-01', to: '2024-02-29' })
  })

  test('a day that is not one does not break the chart', () => {
    const { buckets } = timeline(slice('all', [at('', '0001-01-01', '2026-13-40', '2026-12-22')]))
    expect(buckets).toHaveLength(1)
    expect(buckets[0]?.sum.calls).toBe(1)
  })

  test('a day that lacks something says so', () => {
    const day = (d: string) => timeline(slice('7d')).buckets.find((b) => b.from === d)!
    expect(isPartial(day('2026-12-19'), 'usd')).toBe(true)
    expect(isPartial(day('2026-12-17'), 'usd')).toBe(false)
    expect(isPartial({ sum: { ...emptySum(), calls_without_usd: 1 }, cards: 1, lacking: 0 }, 'credits')).toBe(false)
  })
})

test('a stored view with bad values falls back to the defaults', () => {
  expect(readUsageView(null)).toEqual(defaultUsageView)
  expect(readUsageView({ period: '1d', group: 'constructor', rank: 3, temporary: 'yes' })).toEqual(defaultUsageView)
  expect(readUsageView({ period: 'all', group: 'model', rank: 'credits', temporary: true })).toEqual({ period: 'all', group: 'model', rank: 'credits', temporary: true })
})

test('a document without usage reads as "not collected", with nothing turned into zero dollars', () => {
  const old = normalizeHub(JSON.parse(JSON.stringify(hub, (key, value: unknown) => (key === 'usage' ? undefined : value))))!
  const shop = old.workspaces[0]!
  expect(shop.usage).toMatchObject({ rows: [], card_counts: [], limits: { session_usd: null } })
  expect(shop.usage.total.usd).toBeNull()
  expect(shop.sessions[0]?.usage.state).toBe('not_collected')
  expect(shop.sessions[0]?.steps[0]?.usage).toBeNull()
  expect(uncollected([shop], rangeOf('all', madeAt)).missing).toHaveLength(2)
})

test('100 sessions with 1,200 cards are added up quickly', () => {
  const day = (i: number) => `2026-${String(1 + (i % 12)).padStart(2, '0')}-${String(1 + (i % 28)).padStart(2, '0')}`
  const base = workspaceNamed('Shop')
  const session: Session = base.sessions[0]!
  const step: Step = session.steps[0]!
  const sessions = Array.from({ length: 100 }, (_, s): Session => ({
    ...session,
    session: `s${s}`,
    steps: Array.from({ length: 12 }, (_, c): Step => ({
      ...step,
      key: `k${c}`,
      usage: [1, 2, 3].map((n): AttemptUsage => ({
        attempt: n, agent: `agent-${c % 4}`, dispatched_at: `${day(s + c)}T10:00:00Z`, link: 'exact', why: null, from: null, to: null, agents: [],
        amounts: [amount({ day: day(s + c), model: `m${n}`, usd: 1 }), amount({ day: day(s + c), host: 'copilot', credits: 1 })],
      })),
    })),
  }))
  const rows = sessions.flatMap((s) => cardsOf(s).flatMap((c) => c.attempts.flatMap((a) => a.amounts.map((x): UsageRow => {
    const { reasoning: _, ...rest } = x
    return { ...rest, repo: 'shop-api', agent: a.agent, later_attempt: a.attempt > 1, calls_without_credits: 0, calls_without_usd: 0 }
  }))))
  const big: Workspace = { ...base, sessions, usage: { ...base.usage, rows } }
  const start = performance.now()
  const s = slice('all', [big])
  for (const g of groups) groupBy(s, g, 'usd')
  timeline(s)
  const found = spenders([big], s.range, 'usd')
  uncollected([big], s.range)
  const took = performance.now() - start
  expect(found.steps).toHaveLength(1200)
  expect(s.total.sum).toMatchObject({ calls: 7200, usd: 3600, credits: 3600 })
  // About 10 ms on a laptop; the limit only catches work that grows with the square of the data.
  expect(took).toBeLessThan(500)
})
