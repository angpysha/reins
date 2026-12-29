import { describe, expect, test } from 'vitest'
import type { AgentUsage, AttemptUsage, Session, Step } from '../api/types'
import { hub, workspaceNamed } from '../fixtures'
import {
  agentTree, attemptState, flatten, handful, happenings, historyOf, layoutTree, nodeBox, nodeName, ownAgents, seconds, startedByName, tokensByAgent, tokensByTask, unknownAgents,
} from './agents'
import type { CardNode } from './agents'

const media = workspaceNamed('media').sessions[0]!
const root = agentTree(media)
const cardOf = (key: string, tree = root) => tree.children.find((c) => c.card === key)!

const agent = (id: string, parent: string | null = null, over: Partial<AgentUsage> = {}): AgentUsage => ({
  id, parent, agent: 'Explore', title: null, from: '2026-12-22T10:00:00Z', to: '2026-12-22T10:05:00Z',
  amounts: [{ day: '2026-12-22', host: 'claude', model: 'm', calls: 1, input: 10, cache_read: 0, cache_write: 0, output: 0, reasoning: null, credits: null, usd: null }], ...over,
})
const attempt = (n: number, agents: AgentUsage[], over: Partial<AttemptUsage> = {}): AttemptUsage => ({
  attempt: n, agent: 'developer', dispatched_at: `2026-12-22T1${n}:00:00Z`, link: 'exact', why: null, from: null, to: null, agents, amounts: agents.flatMap((g) => g.amounts), ...over,
})
const withUsage = (usage: AttemptUsage[], over: Partial<Step> = {}): Session => ({ ...media, steps: [{ ...media.steps[3]!, ...over, attempt: usage.at(-1)!.attempt, usage }] })

describe('tree', () => {
  test('cards under the main chat, agents under the one that started them, at any depth', () => {
    expect(root.children.map((c) => c.card)).toEqual(['specify', 'plan', 'tasks', 'fan__impl__0', 'fan__impl__1', 'fan__impl__3', 'fan__impl__2', 'fan__impl__4', 'fan__impl__5', 'fan__impl__6'])
    const plan = cardOf('plan')
    expect(plan.children.map((a) => a.title)).toEqual(['Find the upload routes', 'Compare stores for the counters'])
    expect(plan.children[1]!.children.map(startedByName)).toEqual(['Explore on plan'])
    expect(plan.task).toBeNull()
    expect(cardOf('fan__impl__6').task).toEqual({ id: 'T3', title: 'Limit the upload route' })
  })

  test('nothing is counted twice: all nodes together are the total, in every session', () => {
    for (const s of hub.workspaces.flatMap((w) => w.sessions)) {
      const tree = agentTree(s)
      const own = flatten(tree).reduce((n, x) => n + x.own.tokens, 0)
      expect(own).toBe(s.usage.total.tokens)
      expect(historyOf(tree).reduce((n, x) => n + x.sum.tokens, tree.own.tokens)).toBe(own)
      expect(tokensByAgent(tree).reduce((n, x) => n + x.tokens, 0)).toBe(own)
      expect(new Set(flatten(tree).map((n) => n.key)).size).toBe(flatten(tree).length)
      expect(new Set(historyOf(tree).map((r) => r.key)).size).toBe(historyOf(tree).length)
    }
  })

  test('steps of a human are no cards, and cards of earlier runs are', () => {
    const search = agentTree(workspaceNamed('Shop').sessions[1]!)
    expect(search.children.some((c) => c.card === 'review-final')).toBe(false)
    expect(search.children.filter((c) => c.step === null)).toHaveLength(1)
    expect(attemptState(search.children.find((c) => c.step === null)!, null).label).toBe('Earlier run')
  })

  test('the own agent: without a parent, known from an attempt before, else of the type of the card', () => {
    expect([...ownAgents([attempt(1, [agent('late'), agent('own', null, { agent: 'developer' })])])]).toEqual(['own'])
    expect([...ownAgents([attempt(1, [agent('own', null, { agent: 'general-purpose' })]), attempt(2, [agent('late'), agent('own')])])]).toEqual(['own'])
    expect([...ownAgents([attempt(1, [])])]).toEqual([])
  })

  test('an agent of two attempts is one node with the sum of both', () => {
    const [c] = agentTree(withUsage([attempt(1, [agent('own'), agent('x', 'own')]), attempt(2, [agent('own'), agent('x', null, { to: '2026-12-22T12:30:00Z' })])])).children
    expect(c!.children).toHaveLength(1)
    expect(c!.children[0]).toMatchObject({ to: '2026-12-22T12:30:00Z', own: { tokens: 20 } })
    expect(startedByName(c!.children[0]!)).toBe('developer on T1')
    expect(c!.own.tokens).toBe(20)
  })

  test('who started an agent is not made up, and a circle ends', () => {
    const [c] = agentTree(withUsage([attempt(1, [agent('own'), agent('lost', 'gone'), agent('a', 'b'), agent('b', 'a'), agent('self', 'self')])])).children
    expect(flatten(c!)).toHaveLength(5)
    expect(c!.children.map(startedByName)).toContain(null)
    expect(c!.children.every((x) => x.startedBy === null)).toBe(true)
  })

  test('says of how many attempts the agents are not known', () => {
    expect(unknownAgents(root)).toEqual({ attempts: 2, of: 13, collectable: 1 })
    // A card that has just gone out has no calls yet; that is no gap.
    expect(unknownAgents(agentTree(withUsage([attempt(1, [])])))).toEqual({ attempts: 0, of: 1, collectable: 0 })
    expect(unknownAgents(agentTree({ ...media, steps: [{ ...media.steps[0]!, usage: null }] }))).toEqual({ attempts: 1, of: 1, collectable: 1 })
  })
})

describe('in words', () => {
  test('an older attempt is refused only when that is known', () => {
    const three = [attempt(1, []), attempt(2, []), attempt(3, [])]
    const labels = (refusals: number, state = 'closed') => {
      const c = agentTree(withUsage(three, { refusals, state })).children[0] as CardNode
      return c.attempts.map((a) => attemptState(c, a).label)
    }
    expect(labels(2)).toEqual(['Handoff refused', 'Handoff refused', 'Done'])
    expect(labels(1, 'failed')).toEqual(['Tried again', 'Tried again', 'Failed'])
  })

  test('what a card did, in order, with a refusal before the next attempt', () => {
    expect(happenings(cardOf('fan__impl__4')).map((x) => x.text)).toEqual(['Card handed out', 'Started Explore', 'Handoff refused', 'Card handed out', 'Handoff accepted'])
    expect(happenings(cardOf('fan__impl__5')).at(-1)).toMatchObject({ at: null, text: 'Failed' })
    expect(happenings(cardOf('fan__impl__4')).map((x) => x.note)).toContain('Where the 429 is written, 1 min, 264.6K tokens')
    expect(happenings(cardOf('fan__impl__4'), false).map((x) => x.note)).toContain('1 min, 264.6K tokens')
    expect(happenings(root)).toHaveLength(13)
    expect(happenings(cardOf('plan').children[1]!).map((x) => x.text)).toEqual(['Started', 'Started claude-code-guide', 'Last model call'])
  })

  test('the history goes by start, with every attempt and agent', () => {
    const rows = historyOf(root)
    expect(rows).toHaveLength(13 + 3 + 1 + 9)
    expect(rows.map((r) => r.at)).toEqual(rows.map((r) => r.at).sort())
    expect(rows.slice(0, 3).map((r) => nodeName(r.node))).toEqual(['ba-analyst', 'architect', 'Explore'])
  })

  test('a time that is not known gives no duration', () => {
    expect(seconds('2026-12-22T10:00:00Z', '2026-12-22T10:01:00Z')).toBe(60)
    expect([seconds(null, '2026-12-22T10:01:00Z'), seconds('2026-12-22T10:00:00Z', null), seconds('soon', 'later'), seconds('2026-12-22T10:01:00Z', '2026-12-22T10:00:00Z')]).toEqual([null, null, null, null])
  })

  test('tokens by task have what the cards of the task started', () => {
    const bars = tokensByTask(root)
    expect(bars.map((b) => b.key)).toEqual(['T5', 'T3', 'T10', 'T2', 'T1', 'T4', 'T11'])
    expect(bars.find((b) => b.key === 'T3')!.tokens).toBe(cardOf('fan__impl__6').all.tokens)
  })
})

describe('layout', () => {
  const nodes = (open: string[] = [], tree = root) => layoutTree(tree, new Set(open))

  test('all cards, and a handful of what each started until it is opened', () => {
    const t3 = cardOf('fan__impl__6')
    const shown = (l: ReturnType<typeof nodes>) => l.items.filter((x) => x.kind === 'node' && x.node.kind === 'agent' && x.node.startedBy === t3).length
    expect(t3.children).toHaveLength(8)
    expect(shown(nodes())).toBe(handful)
    expect(nodes().items.filter((x) => x.kind === 'more')).toMatchObject([{ hidden: 3 }])
    expect(shown(nodes([t3.key]))).toBe(8)
    expect(nodes([t3.key]).items.filter((x) => x.kind === 'more')).toMatchObject([{ hidden: 0 }])
  })

  test('nothing lies on anything else, and a big session is quick', () => {
    const steps = Array.from({ length: 48 }, (_, i): Step => ({
      ...media.steps[3]!, key: `k${i}`, usage: [attempt(1, [agent('own'), ...Array.from({ length: 8 }, (_, j) => agent(`a${j}`, j > 5 ? 'a0' : 'own'))])],
    }))
    const start = performance.now()
    const tree = agentTree({ ...media, steps })
    const layout = nodes(tree.children.map((c) => c.key), tree)
    expect(performance.now() - start).toBeLessThan(1000)
    const columns = new Map<number, number[]>()
    for (const x of layout.items) if (x.kind === 'node') columns.set(x.x, [...(columns.get(x.x) ?? []), x.y])
    for (const ys of columns.values()) {
      ys.sort((a, b) => a - b)
      ys.forEach((y, i) => i > 0 && expect(y - ys[i - 1]!).toBeGreaterThanOrEqual(nodeBox.height))
    }
    // The main chat stays near its first card, where the reader starts.
    expect(layout.items[0]).toMatchObject({ kind: 'node', node: { kind: 'main' } })
    expect(layout.items[0]!.y).toBeLessThan(600)
  })
})
