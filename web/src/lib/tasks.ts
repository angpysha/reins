import type { AttemptUsage, Session, Step, Sum, Task } from '../api/types'
import { ownAgents } from './agents'
import { hasNoData, sumOf } from './usage'

// The tasks of the plan: columns of the board, layers of the graph. Every shape of data must end: ids can be given twice,
// orders can form a circle, and a task can wait for one that is not in the plan.

export const byId = (tasks: Task[]): Map<string, Task> => {
  const found = new Map<string, Task>()
  for (const t of tasks) if (!found.has(t.id)) found.set(t.id, t)
  return found
}

/** `T3`, `T3 and T5`, `T1, T3 and T5`. */
export const andList = (words: string[]): string => (words.length < 2 ? (words[0] ?? '') : `${words.slice(0, -1).join(', ')} and ${words.at(-1)}`)

// ---------------------------------------------------------------------------
// Board
// ---------------------------------------------------------------------------

export const columns = ['waiting', 'ready', 'in_progress', 'in_review', 'done'] as const
export type ColumnKey = (typeof columns)[number] | 'other'

export interface Column {
  key: ColumnKey
  tasks: Task[]
}

/** The five columns, in the order of the plan. A failed task stands first in "In progress"; a state this page does not know gets a column of its own. */
export function boardColumns(tasks: Task[]): Column[] {
  const of = (state: string) => tasks.filter((t) => t.state === state)
  const out: Column[] = columns.map((key) => ({ key, tasks: key === 'in_progress' ? [...of('failed'), ...of(key)] : of(key) }))
  const other = tasks.filter((t) => t.state !== 'failed' && !columns.some((c) => c === t.state))
  return other.length > 0 ? [...out, { key: 'other', tasks: other }] : out
}

export interface TaskWork {
  /** The newest of its steps; null: not started. */
  step: Step | null
  sum: Sum
  /** Attempts without data. */
  lacking: number
  /** Agents its own agents started; null: not known. */
  started: number | null
}

export const stepsOf = (s: Session, t: Task): Step[] => t.keys.map((k) => s.steps.find((x) => x.key === k)).filter((x) => x !== undefined)

export function taskWork(s: Session, t: Task): TaskWork {
  const steps = stepsOf(s, t)
  const attempts = steps.flatMap((x) => x.usage ?? [])
  const step = steps.reduce<Step | null>((a, b) => (a === null || b.opened_at >= a.opened_at ? b : a), null)
  return { step, sum: sumOf(attempts.flatMap((a) => a.amounts)), lacking: attempts.filter(hasNoData).length, started: startedIn(steps) }
}

function startedIn(steps: Step[]): number | null {
  const ids = new Set<string>()
  let known = false
  for (const x of steps) {
    const attempts: AttemptUsage[] = x.usage ?? []
    const own = ownAgents(attempts)
    for (const a of attempts) {
      for (const g of a.agents) {
        known = true
        if (!own.has(g.id)) ids.add(`${x.key}\0${g.id}`)
      }
    }
  }
  return known ? ids.size : null
}

// ---------------------------------------------------------------------------
// Graph
// ---------------------------------------------------------------------------

export interface Edge {
  /** The task that is waited for. */
  from: string
  to: string
  open: boolean
  why: string
}

/** Every order between two tasks of the plan, once. */
export function edgesOf(tasks: Task[]): Edge[] {
  const known = byId(tasks)
  const out = new Map<string, Edge>()
  for (const t of known.values()) {
    for (const w of t.waits_for) {
      const key = JSON.stringify([w.id, t.id])
      if (w.id !== t.id && known.has(w.id) && !out.has(key)) out.set(key, { from: w.id, to: t.id, open: w.open, why: w.why })
    }
  }
  return [...out.values()]
}

const group = <T>(items: T[], key: (x: T) => string): Map<string, T[]> => {
  const out = new Map<string, T[]>()
  for (const x of items) out.set(key(x), [...(out.get(key(x)) ?? []), x])
  return out
}

/** For every task, all that can be reached from it along the edges. */
function reaches(ids: string[], next: Map<string, Edge[]>): Map<string, Set<string>> {
  return new Map(
    ids.map((id) => {
      const seen = new Set<string>()
      const todo = [id]
      while (todo.length > 0) {
        for (const e of next.get(todo.pop()!) ?? []) {
          if (seen.has(e.to)) continue
          seen.add(e.to)
          todo.push(e.to)
        }
      }
      return [id, seen]
    }),
  )
}

export const box = { width: 208, height: 72, gapX: 56, gapY: 20, pad: 16 }
/** The height a long arrow keeps free where it passes a layer. */
const lane = 12

export interface Placed {
  task: Task
  x: number
  y: number
}

export interface TaskGraph {
  /** Tasks with an order, placed left to right. */
  placed: Placed[]
  arrows: { from: string; to: string; open: boolean; path: string }[]
  /** Arrows that follow from others and are not drawn. */
  implied: number
  /** Tasks without any order. */
  loose: Task[]
  /** Tasks that wait for each other, so none of them can come first. */
  circles: string[][]
  /** The longest chain, first to last. */
  chain: string[]
  width: number
  height: number
}

/** Layers by the longest way from the start, few crossings, and room for the arrows that pass a layer. */
export function layoutTasks(tasks: Task[]): TaskGraph {
  const known = byId(tasks)
  const all = edgesOf(tasks)
  const ordered = new Set(all.flatMap((e) => [e.from, e.to]))
  const ids = [...known.keys()].filter((id) => ordered.has(id))
  const loose = tasks.filter((t) => !ordered.has(t.id))
  const reach = reaches(ids, group(all, (e) => e.from))

  // Two tasks that reach each other are in a circle. Without the edges inside circles the rest has an order.
  const inCircle = (a: string, b: string) => reach.get(a)!.has(b) && reach.get(b)!.has(a)
  const circles: string[][] = []
  for (const id of ids) if (inCircle(id, id) && !circles.some((c) => c.includes(id))) circles.push(ids.filter((x) => inCircle(id, x)))
  const edges = all.filter((e) => !inCircle(e.from, e.to))
  const before = group(edges, (e) => e.to)
  const after = group(edges, (e) => e.from)

  const layer = new Map<string, number>()
  const previous = new Map<string, string>()
  const missing = new Map(ids.map((id) => [id, before.get(id)?.length ?? 0]))
  const ready = ids.filter((id) => missing.get(id) === 0)
  ready.forEach((id) => layer.set(id, 0))
  for (let i = 0; i < ready.length; i++) {
    const id = ready[i]!
    for (const e of after.get(id) ?? []) {
      if ((layer.get(e.to) ?? 0) <= layer.get(id)!) {
        layer.set(e.to, layer.get(id)! + 1)
        previous.set(e.to, id)
      }
      missing.set(e.to, missing.get(e.to)! - 1)
      if (missing.get(e.to) === 0) ready.push(e.to)
    }
  }

  const chain: string[] = []
  for (let id = ids.reduce<string | undefined>((a, b) => (a === undefined || layer.get(b)! > layer.get(a)! ? b : a), undefined); id !== undefined; id = previous.get(id)) chain.unshift(id)

  // An arrow is left out when a longer way says the same.
  const later = reaches(ids, after)
  const drawn = edges.filter((e) => !(after.get(e.from) ?? []).some((x) => x.to !== e.to && later.get(x.to)!.has(e.to)))
  const rows: Slot[][] = Array.from({ length: Math.max(0, ...ids.map((id) => layer.get(id)! + 1)) }, () => [])
  const slots = new Map<string, Slot>()
  for (const id of ids) {
    const slot: Slot = { height: box.height, left: [], right: [], y: 0 }
    slots.set(id, slot)
    rows[layer.get(id)!]!.push(slot)
  }
  const ways = drawn.map((e) => {
    const way = [slots.get(e.from)!]
    for (let l = layer.get(e.from)! + 1; l < layer.get(e.to)!; l++) {
      const pass: Slot = { height: lane, left: [], right: [], y: 0 }
      rows[l]!.push(pass)
      way.push(pass)
    }
    way.push(slots.get(e.to)!)
    for (let i = 1; i < way.length; i++) {
      way[i]!.left.push(way[i - 1]!)
      way[i - 1]!.right.push(way[i]!)
    }
    return way
  })
  untangle(rows)

  const tall = (row: Slot[]) => row.reduce((n, s) => n + s.height + box.gapY, -box.gapY)
  const height = Math.max(0, ...rows.map(tall))
  for (const row of rows) {
    let y = box.pad + (height - tall(row)) / 2
    for (const s of row) {
      s.y = y
      y += s.height + box.gapY
    }
  }
  const xOf = (l: number) => box.pad + l * (box.width + box.gapX)
  return {
    placed: ids.map((id) => ({ task: known.get(id)!, x: xOf(layer.get(id)!), y: slots.get(id)!.y })),
    arrows: drawn.map((e, i) => ({ from: e.from, to: e.to, open: e.open, path: curve(ways[i]!, layer.get(e.from)!, xOf) })),
    implied: edges.length - drawn.length,
    loose,
    circles,
    chain,
    width: rows.length === 0 ? 0 : xOf(rows.length - 1) + box.width + box.pad,
    height: rows.length === 0 ? 0 : height + 2 * box.pad,
  }
}

/** A box, or the lane of an arrow that passes. */
interface Slot {
  height: number
  left: Slot[]
  right: Slot[]
  y: number
}

/** Puts every slot near the middle of its neighbours, a few times from both sides. */
function untangle(rows: Slot[][]): void {
  const at = new Map<Slot, number>()
  const number = (row: Slot[]) => row.forEach((s, i) => at.set(s, (i + 0.5) / row.length))
  rows.forEach(number)
  const sort = (row: Slot[], side: 'left' | 'right') => {
    const middle = new Map(row.map((s) => [s, s[side].length === 0 ? at.get(s)! : s[side].reduce((n, x) => n + at.get(x)!, 0) / s[side].length]))
    row.sort((a, b) => middle.get(a)! - middle.get(b)!)
    number(row)
  }
  for (let i = 0; i < 4; i++) {
    for (const row of rows) sort(row, 'left')
    for (const row of [...rows].reverse()) sort(row, 'right')
  }
  rows.forEach((row) => sort(row, 'left'))
}

/** From the right side of a box to the left side of another, straight through the layers in between. */
function curve(way: Slot[], first: number, xOf: (l: number) => number): string {
  const middle = (s: Slot) => Math.round(s.y + s.height / 2)
  let path = `M${xOf(first) + box.width} ${middle(way[0]!)}`
  for (let i = 1; i < way.length; i++) {
    const last = i === way.length - 1
    const x = xOf(first + i)
    const half = box.gapX / 2
    path += `C${x - half} ${middle(way[i - 1]!)} ${x - half} ${middle(way[i]!)} ${last ? x - 2 : x} ${middle(way[i]!)}`
    if (!last) path += `H${x + box.width}`
  }
  return path
}

/** What a task waits for and what waits for it, itself included. Circles too. */
export function relatedTo(edges: Edge[], id: string): Set<string> {
  const out = new Set([id])
  for (const e of edges) {
    if (e.from === id) out.add(e.to)
    if (e.to === id) out.add(e.from)
  }
  return out
}
