import { describe, expect, test } from 'vitest'
import type { Task } from '../api/types'
import { workspaceNamed } from '../fixtures'
import { andList, boardColumns, box, edgesOf, layoutTasks, relatedTo, taskWork } from './tasks'

const task = (id: string, waits: string[] = [], over: Partial<Task> = {}): Task => ({
  id, title: '', files: [], repo: null, work_kind: null, state: 'waiting', waits_for: waits.map((w) => ({ id: w, why: 'tracker', open: true })), keys: [], ...over,
})
const media = workspaceNamed('media').sessions[0]!
const at = (tasks: Task[]) => new Map(layoutTasks(tasks).placed.map((p) => [p.task.id, (p.x - box.pad) / (box.width + box.gapX)]))

test('lists in words', () => {
  expect([[], ['a'], ['a', 'b'], ['a', 'b', 'c']].map(andList)).toEqual(['', 'a', 'a and b', 'a, b and c'])
})

describe('board', () => {
  test('every task stands in one column, a failed one first', () => {
    const columns = boardColumns(media.tasks!)
    expect(columns.map((c) => [c.key, c.tasks.map((t) => t.id)])).toEqual([
      ['waiting', ['T6', 'T7', 'T8']], ['ready', ['T9']], ['in_progress', ['T10', 'T3']], ['in_review', ['T5']], ['done', ['T1', 'T2', 'T4', 'T11']],
    ])
  })

  test('a state this page does not know is not lost', () => {
    expect(boardColumns([task('a', [], { state: 'paused' })]).at(-1)).toMatchObject({ key: 'other', tasks: [{ id: 'a' }] })
  })

  test('a card counts all attempts once, and the agents that others started', () => {
    const work = (id: string) => taskWork(media, media.tasks!.find((t) => t.id === id)!)
    const attempts = media.steps.find((x) => x.key === 'fan__impl__4')!.usage!
    expect(work('T5').sum.calls).toBe(attempts.flatMap((a) => a.amounts).reduce((n, x) => n + x.calls, 0))
    expect([work('T5').started, work('T3').started, work('T1').started, work('T2').started]).toEqual([1, 9, 0, null])
    expect(work('T10').lacking).toBe(1)
    expect(work('T6')).toMatchObject({ step: null, started: null, lacking: 0 })
    expect(taskWork(media, task('x', [], { keys: ['gone'] })).step).toBeNull()
  })
})

describe('graph', () => {
  test('a task stands right of everything it waits for', () => {
    expect(Object.fromEntries(at(media.tasks!))).toEqual({ T1: 0, T2: 1, T4: 1, T9: 1, T3: 2, T5: 2, T10: 2, T6: 3, T8: 3, T7: 4 })
    const graph = layoutTasks(media.tasks!)
    expect(graph.loose.map((t) => t.id)).toEqual(['T11'])
    expect(graph.chain).toEqual(['T1', 'T2', 'T3', 'T6', 'T7'])
    expect(graph.arrows).toHaveLength(11)
  })

  test('no order at all: nothing is placed', () => {
    const graph = layoutTasks([task('a'), task('b')])
    expect(graph).toMatchObject({ placed: [], arrows: [], chain: [], width: 0, height: 0 })
    expect(graph.loose).toHaveLength(2)
  })

  test('an arrow that follows from others is left out, but still related', () => {
    const tasks = [task('a'), task('b', ['a']), task('c', ['a', 'b'])]
    const graph = layoutTasks(tasks)
    expect(graph.arrows.map((x) => x.from + x.to)).toEqual(['ab', 'bc'])
    expect(graph.implied).toBe(1)
    expect([...relatedTo(edgesOf(tasks), 'a')].sort()).toEqual(['a', 'b', 'c'])
    expect([...relatedTo(edgesOf(tasks), 'b')].sort()).toEqual(['a', 'b', 'c'])
  })

  test('a circle ends, is named, and does not hide other orders', () => {
    const graph = layoutTasks([task('a', ['c']), task('b', ['a']), task('c', ['b']), task('d', ['c', 'b']), task('e', ['e'])])
    expect(graph.circles).toEqual([['a', 'b', 'c']])
    expect(graph.arrows.map((x) => x.from + x.to).sort()).toEqual(['bd', 'cd'])
    expect(graph.placed).toHaveLength(4)
    expect(graph.loose.map((t) => t.id)).toEqual(['e'])
    expect(layoutTasks([task('a', ['b']), task('b', ['a'])])).toMatchObject({ circles: [['a', 'b']], arrows: [] })
  })

  test('ids given twice and tasks that are not in the plan do no harm', () => {
    const graph = layoutTasks([task('a'), task('a'), task('b', ['a', 'a', 'gone'])])
    expect(graph.arrows).toHaveLength(1)
    expect(graph.placed.map((p) => p.task.id)).toEqual(['a', 'b'])
  })

  test('boxes never lie on each other, whatever the plan', () => {
    let seed = 7
    const rnd = (n: number) => (seed = (seed * 48271) % 2147483647) % n
    for (let round = 0; round < 60; round++) {
      const n = 2 + rnd(25)
      const ids = Array.from({ length: n }, (_, i) => `t${i}`)
      const tasks = ids.map((id) => task(id, Array.from({ length: rnd(4) }, () => ids[rnd(n)]!)))
      const graph = layoutTasks(tasks)
      expect(graph.placed.length + graph.loose.length).toBe(n)
      for (const a of graph.placed) {
        expect(a.x + box.width).toBeLessThanOrEqual(graph.width)
        expect(a.y >= 0 && a.y + box.height <= graph.height).toBe(true)
        for (const b of graph.placed) if (a !== b && a.x === b.x) expect(Math.abs(a.y - b.y)).toBeGreaterThanOrEqual(box.height)
      }
      const x = new Map(graph.placed.map((p) => [p.task.id, p.x]))
      for (const e of graph.arrows) {
        expect(x.get(e.from)!).toBeLessThan(x.get(e.to)!)
        expect(e.path).not.toMatch(/NaN|undefined/)
      }
    }
  })

  test('a long plan is quick', () => {
    const tasks = Array.from({ length: 300 }, (_, i) => task(`t${i}`, [1, 2, 7].filter((d) => i >= d).map((d) => `t${i - d}`)))
    const start = performance.now()
    expect(layoutTasks(tasks).chain).toHaveLength(300)
    expect(performance.now() - start).toBeLessThan(3000)
  })
})
