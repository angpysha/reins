// The page of the canvas over a stand-in for a document that can hold text, classes and presses, and nothing else.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const source = Object.values(import.meta.glob<string>('../../copilot-extension/reins/page.js', { query: '?raw', import: 'default', eager: true }))[0]!

class Node {
  textContent = ''
  className = ''
  children: Node[] = []
  press: (() => void) | undefined
  constructor(readonly tag: string) {}
  append(...nodes: Node[]) {
    this.children.push(...nodes)
  }
  replaceChildren(...nodes: Node[]) {
    this.children = nodes
  }
  addEventListener(_: 'click', press: () => void) {
    this.press = press
  }
}
const all = (n: Node): Node[] => [n, ...n.children.flatMap(all)]

type Answer = { json: () => Promise<unknown> }
const host = () => {
  const places: Record<string, Node> = { main: new Node('main'), footer: new Node('footer') }
  const seen: (() => void)[] = []
  const document = {
    hidden: false,
    querySelector: (name: string) => places[name],
    createElement: (tag: string) => new Node(tag),
    addEventListener: (_: string, then: () => void) => seen.push(then),
  }
  const calls: [string, unknown][] = []
  const at: { answer: (path: string) => unknown } = { answer: () => ({ kind: 'outside' }) }
  const fetch = async (path: string, options?: unknown): Promise<Answer> => {
    calls.push([path, options])
    const answer = await at.answer(path)
    return { json: async () => answer }
  }
  const nodes = () => [...all(places.main!), ...all(places.footer!)]
  return {
    at,
    calls,
    document,
    start: async () => {
      new Function('document', 'fetch', 'setInterval', source)(document, fetch, setInterval)
      await vi.advanceTimersByTimeAsync(0)
    },
    show: async (hidden: boolean) => {
      document.hidden = hidden
      seen.forEach(then => then())
      await vi.advanceTimersByTimeAsync(0)
    },
    texts: () => nodes().map(n => n.textContent).filter(t => t !== ''),
    buttons: () => nodes().filter(n => n.tag === 'button').map(n => n.textContent),
    press: async (label: string) => {
      nodes().find(n => n.tag === 'button' && n.textContent === label)!.press!()
      await vi.advanceTimersByTimeAsync(0)
    },
  }
}
const panel = (more: object = {}) => ({
  kind: 'panel',
  panel: {
    row: 'reins: s1 waits', title: 'shop, read at 14:00', session: { title: 's1, in progress', lines: ['review#1: waits'] }, waiting: 7,
    items: [{ id: '0a1b2c3d', text: 'shop / s1: Review round 2' }, { id: '', text: 'other / s9: Which way?' }], more: 5, notes: ['the week is at 91%'], isPartly: false, ...more,
  },
})

beforeEach(() => void vi.useFakeTimers())
afterEach(() => void vi.useRealTimers())

describe('the page', () => {
  it('lists what waits, and a button opens an item by its id', async () => {
    const h = host()
    h.at.answer = path => (path === 'panel' ? panel() : { trouble: '' })
    await h.start()
    expect(h.texts()).toEqual([
      'shop, read at 14:00', 'This chat: s1, in progress', 'review#1: waits', 'Waiting for you: 7', 'shop / s1: Review round 2', 'Open', 'other / s9: Which way?', 'and 5 more',
      'the week is at 91%', 'Dashboard', 'Read again',
    ])
    await h.press('Open')
    await h.press('Dashboard')
    expect(h.calls.slice(1)).toEqual([['open', { method: 'POST', body: '{"id":"0a1b2c3d"}' }], ['open', { method: 'POST', body: '{}' }]])
  })

  it('does not say that nothing waits when something could not be read', async () => {
    const h = host()
    const none = { session: null, waiting: 0, items: [], more: 0, notes: [] }
    h.at.answer = () => panel(none)
    await h.start()
    expect(h.texts()).toContain('Nothing waits for you.')
    h.at.answer = () => panel({ ...none, isPartly: true })
    await h.press('Read again')
    expect(h.texts()).toContain('Nothing waits for you, but something could not be read.')
    expect(h.texts()).toContain('This chat has no session.')
  })

  it.each([
    [{ kind: 'outside' }, 'no workspace of reins', ['Dashboard', 'Read again']],
    [{ kind: 'newer' }, 'newer than this canvas', ['Dashboard', 'Read again']],
    [{ kind: 'silent', said: 'ERROR unknown command: panel' }, 'ERROR unknown command: panel', ['Read again']],
  ])('says why there is no list: %o', async (answer, words, buttons) => {
    const h = host()
    h.at.answer = () => answer
    await h.start()
    expect(h.texts().join(' ')).toContain(words)
    expect(h.buttons()).toEqual(buttons)
  })

  it('shows no old list when the canvas was closed', async () => {
    const h = host()
    h.at.answer = () => panel()
    await h.start()
    h.at.answer = () => Promise.reject(new Error('x'))
    await h.press('Read again')
    expect(h.texts().join(' ')).toContain('reins did not answer')
    expect(h.texts().join(' ')).not.toContain('Review round 2')
  })

  it('says why the dashboard did not open, until it opens', async () => {
    const h = host()
    let trouble = 'ERROR the port is taken'
    h.at.answer = path => (path === 'panel' ? panel() : { trouble })
    await h.start()
    await h.press('Dashboard')
    expect(h.texts()[0]).toBe('The dashboard did not open: ERROR the port is taken')
    trouble = ''
    await h.press('Dashboard')
    expect(h.texts().join(' ')).not.toContain('did not open')
  })

  it('asks once a minute while it is seen, and less often when there is no answer', async () => {
    const h = host()
    h.at.answer = () => panel()
    await h.start()
    await vi.advanceTimersByTimeAsync(180_000)
    expect(h.calls.length).toBe(4)
    await h.show(true)
    await vi.advanceTimersByTimeAsync(600_000)
    expect(h.calls.length).toBe(4)
    h.at.answer = () => ({ kind: 'silent', said: '' })
    await h.show(false)
    expect(h.calls.length).toBe(5)
    await vi.advanceTimersByTimeAsync(120_000)
    expect(h.calls.length).toBe(6)
    await vi.advanceTimersByTimeAsync(3_600_000)
    expect(h.calls.length).toBeLessThan(16)
  })
})
