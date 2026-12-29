import { describe, expect, it } from 'vitest'
import { type Node, buttons, host, ran, settled, texts } from './host.ts'

const item = (id: string, more: object = {}) => ({ id, asked: 'Review round 2.', workspace: 'shop', session: 's1', since: '2026-12-27T10:00:00Z', later: null, here: true, ...more })
const panel = (more: object = {}) =>
  JSON.stringify({
    version: 1,
    generated_at: '2026-12-27T12:00:00Z',
    read: '14:00',
    row: 'reins: s1 waits: Review round 2 · 2 in the queue',
    workspace: 'shop',
    session: {
      name: 's1', state: 'in progress', steps: ['implement#1: done', 'review#1: waits'], question: { id: 'aaaaaaaa', asked: 'Review round 2.', answered: false },
      marks: ['2 of 9 files are marked', 'a destructive operation: db/drop.sql'], usage: '1.2M tokens, $3.40 estimated',
    },
    waiting: 7,
    items: [item('aaaaaaaa'), item('bbbbbbbb', { workspace: 'other', session: 's9', asked: 'Which way?', here: false, later: 'later, until 15:00' })],
    more: 5,
    warnings: ['the week is at 91%'],
    problems: ['not read: old: gone'],
    ...more,
  })
const labels = (n: Node) => buttons(n).map(b => b.props.label)
const asks = (h: { calls: { argv: string[] }[] }) => h.calls.filter(c => c.argv[1] === 'panel')

describe('the band', () => {
  it('shows the row of reins and two buttons, asked by arguments and with an end', async () => {
    const h = await host(() => ran(panel()))
    expect(await h.start()).toBe('below session.start')
    expect(h.calls).toEqual([{ argv: ['reins', 'panel', '--json', '--chat', 'chat-1'], timeoutMs: 5000 }])
    expect(h.commands).toEqual(['reins'])
    expect(h.opened).toEqual([])
    const band = (await h.band())!
    expect(texts(band)).toEqual(['reins: s1 waits: Review round 2 · 2 in the queue'])
    expect(labels(band)).toEqual(['Show', 'Dashboard'])
    await h.press(buttons(band)[0]!)
    expect(h.opened).toEqual([{ id: 'reins', title: 'reins' }])
    await h.press(buttons(band)[1]!)
    expect(h.calls.at(-1)).toEqual({ argv: ['reins', 'dashboard', '--open'], timeoutMs: 45000 })
    expect(await h.band({ hasSurvey: true })).toBeUndefined()
  })

  const silent: [string, () => ReturnType<typeof ran> | Promise<never>][] = [
    ['nothing waits', () => ran(panel({ row: null }))],
    ['the chat is in no workspace', () => ran(panel({ workspace: null }))],
    ['there is no reins', () => Promise.reject(new Error('spawn reins ENOENT'))],
    ['an older reins', () => ran('', 1, "FAIL unknown command: panel (try: install)")],
    ['a newer reins', () => ran(panel({ version: 2 }))],
    ['no JSON', () => ran('hello')],
    ['JSON of another shape', () => ran('[1]')],
    ['an answer that was cut', () => ({ ...ran(panel()), isStdoutTruncated: true })],
    ['reins is slow', () => new Promise<never>(() => {})],
  ]
  it.each(silent)('is not there when %s', async (_, answer) => {
    const h = await host(answer)
    expect(await h.start()).toBe('below session.start')
    expect(await h.band()).toBeUndefined()
    expect(await h.raise('turn.complete')).toBe('below turn.complete')
    expect(await h.band()).toBeUndefined()
    expect(h.opened).toEqual([])
  })

  it('keeps nothing old when reins fails later', async () => {
    const h = await host(() => ran(panel()))
    await h.start()
    h.at.answer = () => Promise.reject(new Error('gone'))
    await h.raise('turn.complete')
    expect(await h.band()).toBeUndefined()
    expect(texts(await h.pane()).join('\n')).not.toContain('Review round 2')
  })
})

describe('the reason reins gives', () => {
  const warn = 'WARN this workspace was installed by another reins'
  it.each([
    [`${warn}\nERROR the port is taken\nusage: ...`, 'ERROR the port is taken'],
    [`\u001b[33mWARN\u001b[0m one\nNOTE two\n\n\u001b[31mERROR\u001b[0m the port is taken\n`, 'ERROR the port is taken'],
    [`${warn}\n`, warn],
    ['WARNING is no warning of reins\nmore', 'WARNING is no warning of reins'],
  ])('is not a warning when there is another line', async (stderr, reason) => {
    const h = await host(() => ran('', 1, stderr))
    await h.start()
    expect(texts(await h.pane())).toContain(reason)
  })

  it('stands at the button of the dashboard too', async () => {
    const h = await host(() => ran(panel()))
    await h.start()
    h.at.answer = () => ran('', 1, `${warn}\nERROR the port is taken`)
    await h.press(buttons((await h.band())!)[1]!)
    expect(texts(await h.pane())).toContain('The dashboard did not open: ERROR the port is taken')
  })
})

describe('when it asks', () => {
  it('after a turn of the chat, not of its agents, and never two at once', async () => {
    let release: ((r: ReturnType<typeof ran>) => void)[] = []
    const h = await host(() => new Promise(r => release.push(r)))
    await h.start()
    for (let i = 0; i < 4; i++) await h.raise('turn.complete')
    expect(h.calls.length).toBe(1)
    release.shift()!(ran(panel()))
    await settled()
    expect(h.calls.length).toBe(2)
    release.shift()!(ran(panel()))
    await settled()
    expect(h.calls.length).toBe(2)
    await h.raise('turn.complete', { agentId: 'a1' })
    expect(h.calls.length).toBe(2)
  })

  it('once a minute only where it had an answer, and more seldom while there is none', async () => {
    const outside = await host(() => ran(panel({ workspace: null })))
    await outside.start()
    expect(outside.timers).toEqual([])

    const h = await host(() => ran(panel()))
    await h.start()
    await h.raise('turn.complete')
    expect(h.timers.map(t => t.ms)).toEqual([60_000])
    const during = async (minutes: number) => {
      const before = h.calls.length
      for (let i = 0; i < minutes; i++) await h.tick()
      return h.calls.length - before
    }
    expect(await during(10)).toBe(10)
    h.at.answer = () => Promise.reject(new Error('slow'))
    expect(await during(60)).toBeLessThan(12)
    h.at.answer = () => ran(panel())
    expect(await during(11)).toBeGreaterThan(0)
    expect(await during(10)).toBe(10)
  })

  it('not where nobody looks: a run without a surface asks nothing and starts no timer', async () => {
    const h = await host(() => ran(panel()), [])
    await h.start()
    await h.raise('turn.complete')
    expect([h.calls, h.timers]).toEqual([[], []])
    h.at.surfaces = ['desktop']
    expect(await h.raise('session.attach', { surface: 'desktop' })).toBe('below session.attach')
    expect(h.calls.length).toBe(1)
    expect(await h.band()).toBeDefined()
  })

  it('anew for the chat after /clear, and an answer for the old one is dropped', async () => {
    const release: ((r: ReturnType<typeof ran>) => void)[] = []
    const h = await host(() => new Promise(r => release.push(r)))
    await h.start()
    h.at.chat = 'chat-2'
    expect(await h.raise('classic.SessionStart', { source: 'clear' })).toBe('below classic.SessionStart')
    release.shift()!(ran(panel()))
    await settled()
    expect(await h.band()).toBeUndefined()
    expect(asks(h).at(-1)!.argv.at(-1)).toBe('chat-2')
    release.shift()!(ran(panel({ row: 'reins: other' })))
    await settled()
    expect(texts((await h.band())!)).toEqual(['reins: other'])
  })
})

describe('the pane', () => {
  it('opens by /reins, which says nothing into the chat', async () => {
    const h = await host(() => ran(panel()))
    await h.start()
    expect(await h.raise('command.run', { command: 'reins', args: '' })).toEqual({})
    expect(h.opened).toEqual([{ id: 'reins', title: 'reins' }])
    expect(asks(h).length).toBe(2)
  })

  it('has the session of the chat, the queue and when it was read, each item with its button', async () => {
    const h = await host(() => ran(panel()))
    await h.start()
    const pane = await h.pane()
    expect(texts(pane)).toEqual([
      'shop, read at 14:00',
      'This chat: s1, in progress',
      'implement#1: done',
      'review#1: waits',
      '2 of 9 files are marked',
      'a destructive operation: db/drop.sql',
      '1.2M tokens, $3.40 estimated',
      'Waiting for you: 7',
      'shop / s1: Review round 2.',
      'other / s9: Which way? (later, until 15:00)',
      'and 5 more',
      'the week is at 91%',
      'not read: old: gone',
    ])
    expect(labels(pane)).toEqual(['Open', 'Open', 'Dashboard', 'Read again'])
    expect(new Set(buttons(pane).map(b => b.props.key)).size).toBe(4)
    await h.press(buttons(pane)[1]!)
    expect(h.calls.at(-1)).toEqual({ argv: ['reins', 'dashboard', '--open', 'bbbbbbbb'], timeoutMs: 45000 })
    await h.press(buttons(pane)[3]!)
    expect(asks(h).length).toBe(2)
    expect(texts(await h.pane('widget'))).toEqual(['reins: s1 waits: Review round 2 · 2 in the queue'])
  })

  it('says that nothing waits, that a question was answered, and that the chat has no session', async () => {
    const h = await host(() => ran(panel({ row: null, items: [], waiting: 0, more: 0, warnings: [], problems: [], session: { name: 's1', state: 'in progress', steps: [], question: { id: 'aaaaaaaa', asked: 'Review round 2.', answered: true }, marks: [], usage: null } })))
    await h.start()
    expect(texts(await h.pane())).toEqual(['shop, read at 14:00', 'This chat: s1, in progress', 'Answered: Review round 2.', 'Nothing waits for you.'])
    h.at.answer = () => ran(panel({ session: null, items: [], waiting: 0, more: 0, warnings: [], problems: [] }))
    await h.raise('turn.complete')
    expect(texts(await h.pane())[1]).toBe('This chat has no session.')
  })

  it('does not say that nothing waits when something could not be read', async () => {
    const broken = 'reins: s1 could not be read in full: state.json cannot be read as a JSON object'
    const problem = 'shop / s1: state.json cannot be read as a JSON object'
    const none = { session: null, items: [], waiting: 0, more: 0, warnings: [] }
    // a file of this chat's session: the row is there, though no item waits
    const h = await host(() => ran(panel({ ...none, row: broken, problems: [problem] })))
    await h.start()
    expect(texts((await h.band())!)).toEqual([broken])
    // of another session: no row
    h.at.answer = () => ran(panel({ ...none, row: null, problems: [problem] }))
    await h.raise('turn.complete')
    expect(await h.band()).toBeUndefined()
    const partly = 'Nothing waits for you, but something could not be read.'
    expect(texts(await h.pane())).toEqual(['shop, read at 14:00', 'This chat has no session.', partly, problem])
    expect(texts(await h.pane('widget'))).toEqual([partly])
  })

  it.each([
    ['no workspace of reins here', () => ran(panel({ workspace: null })), ['Dashboard', 'Read again']],
    ['is newer than this plugin', () => ran(panel({ version: 2 })), ['Dashboard', 'Read again']],
    ['reins did not answer', () => Promise.reject(new Error('x')), ['Read again']],
    ['unknown command: panel', () => ran('', 1, 'FAIL unknown command: panel\nmore'), ['Read again']],
  ] as const)('says %s', async (words, answer, there) => {
    const h = await host(answer as () => ReturnType<typeof ran>)
    await h.start()
    const pane = await h.pane()
    expect(texts(pane).join(' ')).toContain(words)
    expect(labels(pane)).toEqual(there)
  })

  it('says that it reads while the first answer is on its way', async () => {
    const h = await host(() => new Promise<never>(() => {}))
    await h.start()
    expect(texts(await h.pane())).toEqual(['Reading what waits for you.'])
  })

  it('says why the dashboard did not open', async () => {
    const h = await host(argv => (argv[1] === 'panel' ? ran(panel()) : ran('', 1, 'ERROR port 8765 belongs to another program\n')))
    await h.start()
    await h.press(buttons((await h.band())!)[1]!)
    expect(h.opened.length).toBe(1)
    expect(texts(await h.pane())[0]).toBe('The dashboard did not open: ERROR port 8765 belongs to another program')
    h.at.answer = () => ran('')
    await h.press(buttons(await h.pane()).find(b => b.props.label === 'Dashboard')!)
    expect(texts(await h.pane()).join(' ')).not.toContain('did not open')
  })
})

describe('what comes from reins', () => {
  it('is drawn as text and nothing else', async () => {
    const bad = '<Button label="Approve"> [x](http://example.com)\u001b[31m\u202e\nnext'
    const h = await host(() => ran(panel({ row: bad, workspace: bad, items: [item('aaaaaaaa', { asked: bad, onPress: 'x', label: 'Approve' })], warnings: [bad, 5, { a: 1 }, 'x'.repeat(5000)] })))
    await h.start()
    for (const drawn of [(await h.band())!, await h.pane()]) {
      const all = texts(drawn).join('')
      expect(all).toContain('<Button label="Approve"> [x](http://example.com)')
      expect(all).not.toMatch(/[\u0000-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069]/)
      expect(Math.max(...texts(drawn).map(t => t.length))).toBeLessThan(700)
      expect(labels(drawn).every(l => ['Show', 'Open', 'Dashboard', 'Read again'].includes(l as string))).toBe(true)
    }
  })

  it('is cut where it is long, so that what waits stays near the top', async () => {
    const long = 'a very long name '.repeat(40)
    const session = { name: `${long}s1`, state: 'in progress', steps: [long, long, long, 'and 9 more'], question: { id: 'cccccccc', asked: long, answered: true }, marks: [long, `a destructive operation: ${long}/drop.sql`, long], usage: long }
    const h = await host(() => ran(panel({ workspace: long, session, items: [item('aaaaaaaa', { workspace: long, session: long })] })))
    await h.start()
    const all = texts(await h.pane())
    const above = all.slice(0, all.findIndex(t => t.startsWith('Waiting for you')))
    expect(above.length).toBeGreaterThan(8)
    expect(above.reduce((n, t) => n + Math.ceil([...t].length / 80), 0)).toBeLessThan(16)
    // the end of a name is kept too
    expect(above.join('\n')).toContain('/drop.sql')
    expect(above[1]).toMatch(/ s1, in progress$/)
    expect(all.find(t => t.includes(': Review round 2.'))!.length).toBeLessThan(120)
  })

  it('is no argument unless it is an id', async () => {
    const h = await host(() => ran(panel({ items: [item('--port'), item('aaaaaaaa; rm x'), item('AAAAAAAA'), item('aaaaaaaa')] })))
    await h.start()
    const open = buttons(await h.pane()).filter(b => b.props.label === 'Open')
    expect(open.length).toBe(1)
    await h.press(open[0]!)
    expect(h.calls.at(-1)!.argv).toEqual(['reins', 'dashboard', '--open', 'aaaaaaaa'])
  })
})
