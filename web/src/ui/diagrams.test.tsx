import { renderToStaticMarkup } from 'react-dom/server'
import type { ReactNode } from 'react'
import { describe, expect, test } from 'vitest'
import type { Diagram, GateDoc, Got, ReviewDoc } from '../lib/answer'
import { diagramWords, openDiagram } from '../lib/command'
import { emptyDraft } from '../lib/draft'
import { NowContext, ServerContext } from '../state/browser'
import { CommentForm, GateView, ReviewView } from './AnswerPage'
import { AskDiagram, DiagramList } from './Diagrams'

const html = (node: ReactNode) =>
  renderToStaticMarkup(
    <NowContext value={Date.parse('2026-12-26T14:00:00Z')}>
      <ServerContext value={{ live: true, refresh: () => {} }}>{node}</ServerContext>
    </NowContext>,
  )
const text = (markup: string) => markup.replace(/<[^>]*>/g, ' ').replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&gt;/g, '>').replace(/&lt;/g, '<').replace(/&amp;/g, '&').replace(/\s+/g, ' ')
const evil = '<img src=x onerror=alert(1)>'

const drawn: Diagram = {
  number: 2, request: 'what a deletion takes with it', about: 'round 3', at: '2026-12-26T13:00:00Z', file: '2-orders.md', path: '_code_agent/s1/diagrams/2-orders.md',
  says: ['1 of 2 places does not exist', 'out of date: src/a.ts changed after it'], faults: [], warning: '',
  parts: [{ name: 'Gone', place: 'src/a.ts:99', exists: false, line: '', why: 'the file has 3 lines' }, { name: 'Order', place: 'src/a.ts:1', exists: true, line: 'delete order', why: '' }],
  left_out: ['the log'], source: 'Drawn by an agent.\n\n```mermaid\nflowchart TD\n  a --> b\n```\n',
}
const list = (...diagrams: Diagram[]): Got<{ diagrams: Diagram[] }> => ({ ok: true, value: { diagrams } })
const show = (got: Got<{ diagrams: Diagram[] }> | null, open = true) => html(<DiagramList got={got} session="s1" folder="/ws" open={open} />)

describe('the list of diagrams', () => {
  test('it says what reins says, a place that is not there first, and the line beside each part', () => {
    const page = text(show(list(drawn)))
    expect(page).toMatch(/An agent drew these\. They are no part of what you approve, and nobody checked them/)
    expect(page).toMatch(/what a deletion takes with it.*round 3.*1 of 2 places does not exist.*out of date: src\/a\.ts changed after it.*Not there.*Gone.*src\/a\.ts:99.*the file has 3 lines.*Order.*src\/a\.ts:1.*delete order.*Left out: the log/)
    expect(page).toContain('code _code_agent/s1/diagrams/2-orders.md')
    expect(page).toContain('/ws')
    expect(page).toContain('No warning is no promise that a file is harmless. Its source on this page is always safe to read.')
    expect(page).toContain('VS Code 1.121 or later, or with an extension')
    for (const word of [' correct', ' verified', ' is right']) expect(page).not.toContain(word)
  })

  test('the source is text: nothing of it is drawn or becomes HTML', () => {
    const page = show(list({ ...drawn, source: `\`\`\`mermaid\nflowchart TD\n  a[${evil}] --> b\u200b\n  click a "https://x.example"\n\`\`\``, request: evil, parts: [{ ...drawn.parts[1]!, name: evil, line: evil }], left_out: [evil], says: [evil], faults: [evil] }))
    expect(page).toContain('<pre')
    expect(text(page)).toContain('flowchart TD')
    expect(page).not.toContain('<img')
    expect(page).not.toContain('href=')
    expect(page).not.toContain('<svg id')
    // a sign that cannot be seen is shown
    expect(text(page)).toContain('U+200B')
  })

  test('what it would do in an editor is said before the command that opens it', () => {
    const page = text(show(list({ ...drawn, warning: 'opens addresses or holds HTML (an address): your editor may load or run it when you open the file' })))
    expect(page.indexOf('opens addresses or holds HTML')).toBeGreaterThan(0)
    expect(page.indexOf('opens addresses or holds HTML')).toBeLessThan(page.indexOf('code _code_agent'))
  })

  test('one that is not drawn yet, one that breaks its form, and none at all', () => {
    const waiting = { ...drawn, file: '', path: '', says: ['asked for, not drawn yet'], parts: [], left_out: [], source: '' }
    const page = show(list(waiting))
    expect(text(page)).toContain('asked for, not drawn yet')
    expect(page).not.toContain('<pre')
    expect(text(page)).not.toContain('code _code_agent')
    expect(text(show(list({ ...waiting, faults: ['its mermaid block is never closed'] })))).toContain('its mermaid block is never closed')
    expect(show(list())).toBe('')
    expect(show(null)).toBe('')
    expect(text(show({ ok: false, why: 'the folder is a link', status: 409 }))).toContain('the folder is a link')
  })
})

describe('the words for the chat', () => {
  test('they name the round or the gate, and never begin like an answer', () => {
    expect(diagramWords(3, '', 'round 4', 'x')).toBe('show 3 of round 4 as a diagram: x')
    expect(diagramWords(3, '20-60', 'round 4', 'x')).toBe('show 3:20-60 of round 4 as a diagram: x')
    expect(diagramWords(1, '', 'gate approve-plan', 'x')).toBe('show 1 of gate approve-plan as a diagram: x')
  })

  test('the command that opens a file is there only for a name of the form', () => {
    expect(openDiagram('s1', '3-orders-delete.md')).toBe('code _code_agent/s1/diagrams/3-orders-delete.md')
    for (const name of ['3-a b.md', '3-$(id).md', '../3-a.md', '3-a.md; x', '--wait', '3-a.md\n', '']) expect(openDiagram('s1', name)).toBeNull()
    expect(openDiagram('a b', '3-a.md')).toBeNull()
  })

  test('the button shows them, says that they are no answer, and at a gate that they come first', () => {
    const closed = html(<AskDiagram number={3} about="round 4" what="x" of="src/a.ts" />)
    expect(text(closed)).toContain('Ask for a diagram')
    expect(text(closed)).not.toContain('show 3')
    const open = text(html(<AskDiagram number={3} about="round 4" what="x" of="src/a.ts" first />))
    expect(open).toMatch(/show 3 of round 4 as a diagram: x.*chat of the session.*no answer/)
    // at a round too: an answer that was typed in the chat and is not stored yet
    expect(open).toMatch(/withdraws an answer you typed in the chat before it that is not stored yet.*Your draft here stays/)
    expect(text(html(<AskDiagram number={1} about="gate approve-plan" what="x" of="a" first />))).toMatch(/before you answer.*withdraws/)
  })
})

const review: ReviewDoc = {
  round: 4, open: true, closed: '', seen: 's', changes: 'c', verdict: null, verdict_from: null, verdict_problem: null, verdict_back: null, verdict_new_round: null, repos: [{ id: '', path: '' }],
  parts: [
    { number: 1, path: 'db/drop.sql', repo: null, state: 'open', approved_in: null, note: null, marks: [{ kind: 'destructive', by: 'rule', text: 'destructive: 1: the table orders and its rows' }], loss: [{ name: 'lost', text: '1: the table orders and its rows' }] },
    { number: 2, path: 'src/a.ts', repo: null, state: 'open', approved_in: null, note: null, marks: [], loss: [] },
  ],
  marks: { looked: true, notes: [] }, comments: [], by_rest: [], went_on: false, notes: [], since: null, earlier: null,
}
const none = () => {}
const never = () => new Promise<never>(() => {})
const reviewProps = { doc: review, draft: emptyDraft('s'), dropped: false, commands: false, opened: null, problem: null, busy: false, pane: false, session: 's1', folder: '/ws', load: never, loadFile: never, onDraft: none, onDelete: none, onSign: none }
const gate: GateDoc = { gate: 'approve-plan', question: 'Right?', options: ['approve', 'reject'], answered: null, seen: 's', files: [{ number: 1, path: 'docs/plan.md' }], not_listed: [], not_read: [] }
const gateProps = { doc: gate, choice: null, commands: false, opened: null, problem: null, busy: false, pane: false, session: 's1', folder: '/ws', load: never, onChoice: none, onSign: none }
const buttons = (page: string) => [...page.matchAll(/aria-label="(Ask for a diagram[^"]*)"/g)].map((m) => m[1])

describe('where a diagram is asked for', () => {
  test('at a file, at a destructive mark, and at chosen lines', () => {
    expect(buttons(html(<ReviewView {...reviewProps} />))).toEqual(['Ask for a diagram of what is lost: db/drop.sql', 'Ask for a diagram: db/drop.sql', 'Ask for a diagram: src/a.ts'])
    expect(buttons(html(<ReviewView {...reviewProps} doc={{ ...review, open: false, closed: 'x' }} />))).toEqual([])
    const comment = { id: 'a', kind: 'change' as const, path: 'src/a.ts', lines: '20-60', text: '' }
    const form = (lines: string) => html(<CommentForm comment={{ ...comment, lines }} line={null} removed={false} onChange={none} onDone={none} ask={{ number: 2, about: 'round 4' }} />)
    expect(buttons(form('20-60'))).toEqual(['Ask for a diagram of these lines: src/a.ts'])
    expect(buttons(form(''))).toEqual([])
  })

  test('at a file of a gate that waits', () => {
    expect(buttons(html(<GateView {...gateProps} />))).toEqual(['Ask for a diagram: docs/plan.md'])
    expect(buttons(html(<GateView {...gateProps} doc={{ ...gate, answered: 'approve' }} />))).toEqual([])
  })

  test('the list stands above the answer', () => {
    for (const page of [html(<ReviewView {...reviewProps} diagrams={<i>LIST</i>} />), html(<GateView {...gateProps} diagrams={<i>LIST</i>} />)]) {
      expect(page).toContain('LIST')
      expect(page.indexOf('LIST')).toBeLessThan(page.indexOf('Your answer</'))
    }
  })
})
