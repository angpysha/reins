import type { AgentUsage, AttemptUsage, Session, Step, Sum, UsageAmount } from '../api/types'
import { compact } from './number'
import { stepState } from './status'
import type { StatusView } from './status'
import { formatDuration } from './time'
import { emptySum, isHumanStep, sumOf } from './usage'

// Who worked in a session: the main chat, the cards it handed out, and the agents those started. The document does not say
// how an agent that was started ended, so nothing here says it either.

/** An attempt of a card. */
export interface AttemptNode {
  usage: AttemptUsage
  /** Its place among the attempts of the card, from 0; the numbers start again after a retry by the human. */
  index: number
  last: boolean
}

interface Base {
  key: string
  children: AgentNode[]
  /** The node that started it; null: not known. */
  startedBy: Node | null
  from: string | null
  to: string | null
  /** Its own calls, without those of the agents it started. */
  own: Sum
  models: string[]
}

export interface MainNode extends Omit<Base, 'children'> {
  kind: 'main'
  children: CardNode[]
}

export interface CardNode extends Base {
  kind: 'card'
  /** Null: a card of an earlier engine run, of which only its use is known. */
  step: Step | null
  card: string
  agent: string
  task: { id: string; title: string } | null
  attempts: AttemptNode[]
  /** Everything the card used, the agents it started included. */
  all: Sum
}

export interface AgentNode extends Base {
  kind: 'agent'
  card: CardNode
  agent: string
  title: string | null
  /** The card is still out with the attempt this agent worked on, so it may work too. */
  mayWork: boolean
}

export type Node = MainNode | CardNode | AgentNode

/**
 * The ids of the card's own agents, one per attempt. The document marks them by having no `parent`; an agent whose parent
 * worked on another attempt has none either, so the known one, then the type of the card goes first.
 */
export function ownAgents(attempts: AttemptUsage[]): Set<string> {
  const own = new Set<string>()
  for (const a of attempts) {
    const roots = a.agents.filter((g) => g.parent === null)
    const found = roots.find((g) => own.has(g.id)) ?? roots.find((g) => g.agent === a.agent) ?? roots[0]
    if (found) own.add(found.id)
  }
  return own
}

const modelsOf = (amounts: UsageAmount[]) => [...new Set(amounts.map((x) => x.model || 'Model not named'))]
const earliest = (xs: (string | null)[]) => xs.reduce((a, b) => (a === null || (b !== null && b < a) ? b : a), null)
const latest = (xs: (string | null)[]) => xs.reduce((a, b) => (a === null || (b !== null && b > a) ? b : a), null)
/** By start; what has no time goes last. */
const byStart = (a: { from: string | null }, b: { from: string | null }) => (a.from === b.from ? 0 : a.from === null ? 1 : b.from === null || a.from < b.from ? -1 : 1)

export const isOut = (s: Pick<Step, 'state'>) => s.state === 'dispatched' || s.state === 'stale'

function cardNode(main: MainNode, key: string, step: Step | null, name: string, agent: string, usage: AttemptUsage[], task: CardNode['task']): CardNode {
  const own = ownAgents(usage)
  // An attempt whose agents are not known has only a whole.
  const mine = usage.flatMap((a) => (a.agents.length === 0 ? a.amounts : a.agents.filter((g) => own.has(g.id)).flatMap((g) => g.amounts)))
  const node: CardNode = {
    kind: 'card', key, step, card: name, agent, task, children: [], startedBy: main,
    attempts: usage.map((u, index) => ({ usage: u, index, last: index === usage.length - 1 })),
    from: usage[0]?.dispatched_at ?? step?.dispatched_at ?? null,
    to: step?.closed_at ?? latest(usage.map((a) => a.to)),
    own: sumOf(mine),
    models: modelsOf(mine),
    all: sumOf(usage.flatMap((a) => a.amounts)),
  }

  // One agent can work on several attempts; it is one node.
  const found = new Map<string, { node: AgentNode; parent: string | null; amounts: UsageAmount[] }>()
  usage.forEach((a, i) => {
    const mayWork = step !== null && isOut(step) && i === usage.length - 1
    for (const g of a.agents) {
      if (own.has(g.id)) continue
      const old = found.get(g.id)
      if (old) {
        old.amounts.push(...g.amounts)
        old.parent ??= g.parent
        Object.assign(old.node, { from: earliest([old.node.from, g.from]), to: latest([old.node.to, g.to]), title: old.node.title ?? g.title, mayWork: old.node.mayWork || mayWork })
      } else {
        found.set(g.id, { parent: g.parent, amounts: [...g.amounts], node: agentNode(node, `${key}/${g.id}`, g, mayWork) })
      }
    }
  })
  for (const { node: n, parent, amounts } of found.values()) {
    n.own = sumOf(amounts)
    n.models = modelsOf(amounts)
    const by = parent === null ? undefined : own.has(parent) ? node : found.get(parent)?.node
    if (by && !leadsTo(by, n)) {
      n.startedBy = by
      by.children.push(n)
    } else node.children.push(n)
  }
  node.children.sort(byStart)
  for (const { node: n } of found.values()) n.children.sort(byStart)
  return node
}

const agentNode = (card: CardNode, key: string, g: AgentUsage, mayWork: boolean): AgentNode => ({
  kind: 'agent', key, card, agent: g.agent, title: g.title, children: [], startedBy: null, from: g.from, to: g.to, own: emptySum(), models: [], mayWork,
})

/** Damaged data can name agents that started each other. */
function leadsTo(from: Node, to: Node): boolean {
  for (let n: Node | null = from; n !== null; n = n.startedBy) if (n === to) return true
  return false
}

/** Main chat, cards in the order they were handed out, agents by start. */
export function agentTree(s: Session): MainNode {
  const main: MainNode = { kind: 'main', key: 'main', children: [], startedBy: null, from: null, to: null, own: sumOf(s.usage.orchestration), models: modelsOf(s.usage.orchestration) }
  const tasks = new Map((s.tasks ?? []).flatMap((t) => t.keys.map((k) => [k, { id: t.id, title: t.title }] as const)))
  s.usage.earlier_cards.forEach((c, i) => main.children.push(cardNode(main, `earlier/${i}/${c.key}`, null, c.key, c.attempts[0]?.agent ?? '', c.attempts, null)))
  for (const x of s.steps) {
    if (isHumanStep(x)) continue
    main.children.push(cardNode(main, `step/${x.key}`, x, x.key, x.agent, x.usage ?? [], tasks.get(x.key) ?? (x.task === null ? null : { id: x.task, title: '' })))
  }
  main.children.sort(byStart)
  main.from = main.children[0]?.from ?? null
  return main
}

export const cardKey = (step: string) => `step/${step}`

/** The tree as a list, every node after the one that started it. */
export function flatten(root: Node): Node[] {
  const out: Node[] = []
  const todo: Node[] = [root]
  while (todo.length > 0) {
    const n = todo.pop()!
    out.push(n)
    for (let i = n.children.length - 1; i >= 0; i--) todo.push(n.children[i]!)
  }
  return out
}

/** Why an attempt has no usage when nobody has collected it (contracts/hub-json.md). Any other reason was found by a collection. */
const notCollected = 'not collected yet'

/** Attempts of which it is not known who worked on them, and for how many of these another collection may tell. */
export function unknownAgents(root: MainNode): { attempts: number; of: number; collectable: number } {
  let of = 0
  let attempts = 0
  let collectable = 0
  for (const c of root.children) {
    // A card without any record of its attempts is one that is not known.
    if (c.attempts.length === 0) {
      of += 1
      attempts += 1
      collectable += 1
    }
    for (const { usage: a } of c.attempts) {
      of += 1
      if (a.agents.length > 0 || (a.link !== 'none' && a.amounts.length === 0)) continue
      attempts += 1
      // Numbers without agents were collected by an older tool.
      if (a.amounts.length > 0 || a.why === notCollected) collectable += 1
    }
  }
  return { attempts, of, collectable }
}

// ---------------------------------------------------------------------------
// In words
// ---------------------------------------------------------------------------

/** The name of a node: the type of its agent. */
export const nodeName = (n: Node) => (n.kind === 'main' ? 'Main chat' : n.agent || 'Agent not named')

/** `T3 Limit the upload route`, or the key of the step. */
export const cardTitle = (c: CardNode) => (c.task === null ? c.card : [c.task.id, c.task.title].filter(Boolean).join(' '))

/** `developer on T3`; null: not known. */
export function startedByName(n: Node): string | null {
  const by = n.startedBy
  if (by === null || by.kind === 'main') return by && nodeName(by)
  const card = by.kind === 'card' ? by : by.card
  return `${nodeName(by)} on ${card.task?.id ?? card.card}`
}

const earlierRun: StatusView = { label: 'Earlier run', tone: 'neutral', icon: 'history', hint: 'The session was started again since. How this card ended is not in this document' }

/** The attempt the card is at now. */
export const isNewest = (c: CardNode, a: AttemptNode) => c.step !== null && a.last && a.usage.attempt >= c.step.attempt

export function attemptState(c: CardNode, a: AttemptNode | null): StatusView {
  if (c.step === null) return earlierRun
  if (a === null || isNewest(c, a)) return stepState(c.step.state)
  // Refusals are only counted, so which attempt was refused is known when all older ones were.
  if (c.step.refusals >= c.attempts.length - 1) return stepState('rejected')
  return { label: 'Tried again', tone: 'neutral', icon: 'history', hint: 'The card was handed out again. Why is not written down' }
}

/** Something that is known to have happened. */
export interface Happening {
  /** Null: when is not known. */
  at: string | null
  text: string
  note: string | null
}

const amountText = (from: string | null, to: string | null, sum: Sum) =>
  [formatDuration(seconds(from, to)), sum.calls > 0 && `${compact(sum.tokens)} tokens`].filter(Boolean).join(', ')

/** What a node did, in order. Only what the document tells. */
export function happenings(n: Node, titles = true): Happening[] {
  // `sort`: where something without a time belongs.
  const out: (Happening & { sort: string | null })[] = []
  const say = (at: string | null, text: string, note: string | null = null, sort = at) => out.push({ at, text, note: note || null, sort })
  if (n.kind === 'main') {
    for (const c of n.children) {
      if (c.attempts.length === 0) say(c.from, `Handed out ${cardTitle(c)}`, `To ${nodeName(c)}`)
      for (const a of c.attempts) say(a.usage.dispatched_at, `Handed out ${cardTitle(c)}`, `To ${nodeName(c)}${c.attempts.length > 1 ? `, attempt ${a.usage.attempt}` : ''}`)
    }
  }
  if (n.kind === 'agent') say(n.from, 'Started', n.startedBy === null ? 'By whom is not known' : `By ${startedByName(n)}`)
  if (n.kind === 'card') {
    if (n.attempts.length === 0 && n.step) say(n.step.dispatched_at, 'Card handed out', `Attempt ${n.step.attempt}`)
    n.attempts.forEach((a, i) => {
      say(a.usage.dispatched_at, 'Card handed out', `Attempt ${a.usage.attempt}`)
      if (n.step && !isNewest(n, a)) say(null, attemptState(n, a).label, `Attempt ${a.usage.attempt}`, n.attempts[i + 1]?.usage.dispatched_at ?? null)
    })
  }
  if (n.kind !== 'main') {
    for (const c of n.children) {
      if (c.startedBy === n) say(c.from, `Started ${nodeName(c)}`, [titles && c.title, amountText(c.from, c.to, c.own)].filter(Boolean).join(', '))
    }
  }
  if (n.kind === 'agent') say(n.to, 'Last model call')
  if (n.kind === 'card' && n.step) {
    if (n.step.state === 'closed') say(n.step.closed_at, 'Handoff accepted')
    else say(null, stepState(n.step.state).label, n.step.error)
  }
  const time = (x: { sort: string | null }) => (x.sort === null ? Infinity : Date.parse(x.sort) || Infinity)
  // A refusal has the time of the next attempt and goes before it.
  return out.sort((a, b) => (time(a) === time(b) ? Number(b.at === null) - Number(a.at === null) : time(a) - time(b))).map(({ at, text, note }) => ({ at, text, note }))
}

// ---------------------------------------------------------------------------
// History
// ---------------------------------------------------------------------------

export type HistoryRow =
  | { key: string; node: CardNode; attempt: AttemptNode | null; at: string | null; to: string | null; sum: Sum }
  | { key: string; node: AgentNode; attempt: null; at: string | null; to: string | null; sum: Sum }

/** Every attempt of a card and every agent that was started, by start. The sums of all rows and the main chat are the total. */
export function historyOf(root: MainNode): HistoryRow[] {
  const rows: HistoryRow[] = []
  for (const n of flatten(root)) {
    if (n.kind === 'agent') rows.push({ key: n.key, node: n, attempt: null, at: n.from, to: n.to, sum: n.own })
    if (n.kind !== 'card') continue
    if (n.attempts.length === 0) rows.push({ key: n.key, node: n, attempt: null, at: n.from, to: n.to, sum: n.own })
    const own = ownAgents(n.attempts.map((a) => a.usage))
    for (const a of n.attempts) {
      const mine = a.usage.agents.filter((g) => own.has(g.id))
      rows.push({
        key: `${n.key}#${a.index}`, node: n, attempt: a, at: a.usage.dispatched_at ?? a.usage.from, to: a.usage.to,
        sum: sumOf(mine.length === 0 && a.usage.agents.length === 0 ? a.usage.amounts : mine.flatMap((g) => g.amounts)),
      })
    }
  }
  return rows.sort((a, b) => byStart({ from: a.at }, { from: b.at }))
}

/** Seconds between two times of the document; null when one is not known. */
export function seconds(from: string | null, to: string | null): number | null {
  const n = (Date.parse(to ?? '') - Date.parse(from ?? '')) / 1000
  return Number.isNaN(n) || n < 0 ? null : n
}

// ---------------------------------------------------------------------------
// Layout
// ---------------------------------------------------------------------------

export const nodeBox = { width: 224, height: 56, gapX: 48, gapY: 12, pad: 16 }

export interface NodeAt {
  kind: 'node'
  node: Node
  x: number
  y: number
}
/** The place of the button that shows the rest, or that hides it again. */
export interface MoreAt {
  kind: 'more'
  of: Node
  hidden: number
  x: number
  y: number
}

export interface TreeLayout {
  items: (NodeAt | MoreAt)[]
  lines: string[]
  width: number
  height: number
}

export const handful = 5

/** Left to right. Every node stands in the middle of what it started, but never far below the first of them. `open`: the nodes that show all. */
export function layoutTree(root: Node, open: ReadonlySet<string>): TreeLayout {
  const out: TreeLayout = { items: [], lines: [], width: 0, height: 0 }
  const rowHeight = nodeBox.height + nodeBox.gapY
  let bottom = nodeBox.pad
  const place = (node: Node, depth: number): number => {
    const x = nodeBox.pad + depth * (nodeBox.width + nodeBox.gapX)
    out.width = Math.max(out.width, x + nodeBox.width + nodeBox.pad)
    const at: NodeAt = { kind: 'node', node, x, y: 0 }
    out.items.push(at)
    // The cards are the page; only what they started is folded. One more is not worth a button.
    const many = node.kind !== 'main' && node.children.length > handful + 1
    const shown = many && !open.has(node.key) ? node.children.slice(0, handful) : node.children
    const ys = shown.map((c) => place(c, depth + 1))
    if (many) {
      const childX = x + nodeBox.width + nodeBox.gapX
      out.items.push({ kind: 'more', of: node, hidden: node.children.length - shown.length, x: childX, y: bottom })
      bottom += 32 + nodeBox.gapY
    }
    if (ys.length === 0) {
      at.y = bottom
      bottom += rowHeight
    } else at.y = Math.min((ys[0]! + ys.at(-1)!) / 2, ys[0]! + 3 * rowHeight)
    const middle = (y: number) => Math.round(y + nodeBox.height / 2)
    const turn = x + nodeBox.width + nodeBox.gapX / 2
    if (ys.length > 0) {
      const y = middle(at.y)
      out.lines.push(`M${x + nodeBox.width} ${y}H${turn}`)
      if (ys.length > 1 || middle(ys[0]!) !== y) out.lines.push(`M${turn} ${Math.min(y, middle(ys[0]!))}V${Math.max(y, middle(ys.at(-1)!))}`)
      for (const c of ys) out.lines.push(`M${turn} ${middle(c)}H${x + nodeBox.width + nodeBox.gapX}`)
    }
    return at.y
  }
  place(root, 0)
  out.height = bottom - nodeBox.gapY + nodeBox.pad
  return out
}

// ---------------------------------------------------------------------------
// Bars of the overview
// ---------------------------------------------------------------------------

export interface Bar {
  key: string
  name: string
  tokens: number
}

const largest = (sums: Map<string, Bar>) => [...sums.values()].filter((b) => b.tokens > 0).sort((a, b) => b.tokens - a.tokens || a.name.localeCompare(b.name))

/** Tokens by the type of the agent that made the calls; a card's own agent has the name of the card's. They add up to the total. */
export function tokensByAgent(root: MainNode): Bar[] {
  const sums = new Map<string, Bar>()
  for (const n of flatten(root)) {
    const key = n.kind === 'main' ? 'main' : `agent ${n.agent}`
    const name = n.kind === 'main' ? 'Main chat' : n.agent || 'Agent not named'
    const bar = sums.get(key) ?? { key, name, tokens: 0 }
    sums.set(key, { ...bar, tokens: bar.tokens + n.own.tokens })
  }
  return largest(sums)
}

/** Tokens by task, with everything its cards started. What belongs to no task is not in it. */
export function tokensByTask(root: MainNode): Bar[] {
  const sums = new Map<string, Bar>()
  for (const c of root.children) {
    if (c.task === null) continue
    const bar = sums.get(c.task.id) ?? { key: c.task.id, name: [c.task.id, c.task.title].filter(Boolean).join(' '), tokens: 0 }
    sums.set(c.task.id, { ...bar, tokens: bar.tokens + c.all.tokens })
  }
  return largest(sums)
}
