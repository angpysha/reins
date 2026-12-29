// The plugin in Claude Code's own test kit: `claude plugin test claude-plugin/reins`. The same behaviour is tested against a stand-in in
// web/claude-plugin. Here it is about what only the kit knows: that the module loads, and that its drawings are valid.

import { expect, mock, test } from 'claude-code/testing'
import type { On } from 'claude-code'

const BAND = {
  plugin: 'reins',
  component: 'AbovePrompt',
  props: { hasSurvey: false, isCollapsed: false, isWorking: false, maxRows: 10, bodyColumns: 100, scroll: { offset: 0, bodyRows: 10 }, view: {} },
} as const
const PANE = {
  plugin: 'reins',
  component: 'Pane',
  requestId: 'reins',
  props: { title: 'reins', isFocused: false, bodyColumns: 60, placement: 'dock', scroll: { offset: 0, bodyRows: 20 }, view: {} },
} as const
const surfaces = ['terminal', 'desktop', 'vscode', 'mobile'] as const

const panel = {
  version: 1,
  read: '14:00',
  row: 'reins: s1 waits: Review round 2',
  workspace: 'shop',
  session: { name: 's1', state: 'in progress', steps: ['review#1: waits'], question: null, marks: ['1 of 3 files is marked'], usage: null },
  waiting: 1,
  items: [{ id: 'aaaaaaaa', asked: 'Review round 2', workspace: 'shop', session: 's1', later: null, here: true }],
  more: 0,
  warnings: [],
  problems: [],
}

/** Claude Code beneath the plugin, with a `reins` that answers `said()`. */
const beneath = (on: On, said: () => string) => {
  const runs: (readonly string[])[] = []
  const opened: string[] = []
  const clock = mock.clock(on)
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('turn.complete', () => ({ text: '' }))
  on('command.register', () => ({ value: { command: 'reins' } }))
  on('session.surfaces', () => ({ value: ['terminal'] }))
  on('session.id', () => ({ value: 'chat-1' }))
  on('ui.open', (_, e) => {
    opened.push(e.id)
    return { value: { isPlaced: true } }
  })
  on('process.run', (_, e) => {
    runs.push(e.argv)
    return { value: { exitCode: 0, stdout: said(), stderr: '', isStdoutTruncated: false, isStderrTruncated: false } }
  })
  return { runs, opened, clock }
}
const start = { cwd: '/work', surface: 'terminal', isInteractive: true } as const

test('the row is there when something waits, on every surface, and its button opens the pane', async ($, on) => {
  const { runs, opened, clock } = beneath(on, () => JSON.stringify(panel))
  await $.session.start(start)
  await clock.settle()
  expect(runs).toEqual([['reins', 'panel', '--json', '--chat', 'chat-1']])
  for (const surface of surfaces) {
    const ui = await $.ui.mount({ ...BAND, surface })
    expect((await ui.find({ type: 'Text', text: /waits/ }))?.text).toBe(panel.row)
    await ui.press({ key: 'show' })
    await ui.unmount()
  }
  expect(opened).toEqual(['reins', 'reins', 'reins', 'reins'])
})

test('the row is not there when nothing waits, and when reins says no JSON', async ($, on) => {
  let said = JSON.stringify({ ...panel, row: null })
  const { clock } = beneath(on, () => said)
  await $.session.start(start)
  await clock.settle()
  for (const next of ['no JSON', '']) {
    const ui = await $.ui.mount({ ...BAND, surface: 'terminal' })
    expect(await ui.find({ key: 'show' })).toBeUndefined()
    await ui.unmount()
    said = next
    await $.turn.complete({ turnId: 't', reason: 'answer', answer: '', durationMs: 0, isAborted: false })
    await clock.settle()
  }
})

test('the pane lists what waits on every surface, and a button opens it by its id', async ($, on) => {
  const { runs, clock } = beneath(on, () => JSON.stringify(panel))
  await $.session.start(start)
  await clock.settle()
  for (const surface of surfaces) {
    const ui = await $.ui.mount({ ...PANE, surface })
    expect(await ui.find({ type: 'Text', text: 'shop / s1: Review round 2' })).toBeDefined()
    await ui.press({ key: 'open-aaaaaaaa' })
    expect(runs.at(-1)).toEqual(['reins', 'dashboard', '--open', 'aaaaaaaa'])
    await ui.unmount()
  }
})

test('/reins opens the pane and says nothing into the chat', async ($, on) => {
  const { opened, clock } = beneath(on, () => JSON.stringify(panel))
  await $.session.start(start)
  await clock.settle()
  const answer = await $.command.run({
    command: 'reins',
    args: '',
    origin: { kind: 'composer' },
    presentation: { isFullscreen: false, columns: 100 },
  })
  expect(answer.text).toBeUndefined()
  expect(answer.context).toBeUndefined()
  expect(opened).toEqual(['reins'])
})

test('it asks once a minute', async ($, on) => {
  const { runs, clock } = beneath(on, () => JSON.stringify(panel))
  await $.session.start(start)
  await clock.settle()
  await clock.advance(180_000)
  expect(runs).toHaveLength(4)
})

test('after /clear it asks for the new chat', async ($, on) => {
  const { runs, clock } = beneath(on, () => JSON.stringify(panel))
  on('classic.SessionStart', () => ({}))
  // the start was before, so nothing is known here
  await $.classic.SessionStart({ source: 'clear' })
  await clock.settle()
  expect(runs).toEqual([['reins', 'panel', '--json', '--chat', 'chat-1']])
  const ui = await $.ui.mount({ ...BAND, surface: 'terminal' })
  expect(await ui.find({ key: 'show' })).toBeDefined()
})
