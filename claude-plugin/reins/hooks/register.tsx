// reins beside the chat (spec 022 step 5a): a row above the prompt when something waits for the human, and a pane with the list.
// It shows and it opens the dashboard, by two commands of reins and no others. It takes no answer, writes nothing into the message box
// and sends nothing: a message of a plugin could be taken for the human's. web/claude-plugin/source.test.ts holds it to that.

import { atom, read, update } from 'claude-code'
import type { EngineInterface, Register } from 'claude-code'

import { said, understand } from './panel'
import type { Item, Seen } from '../state'

const PANE = 'reins'
const MINUTE = 60_000

const nothing: Seen = { kind: 'asking' }
const seen = atom({ plugin: 'reins', key: 'seen' } as const, nothing, { shape: 'seen-1' })
/** Why the dashboard did not open. */
const trouble = atom({ plugin: 'reins', key: 'trouble' } as const, '')

// How the asking stands. `$` may go only to functions of the top of this file, so this stands here too; a reload begins anew.
let asking: Promise<void> | undefined
let isAskedAgain = false
let isTicking = false
let failures = 0
let resting = 0

async function askOnce($: EngineInterface): Promise<void> {
  // a run without a surface (an agent of a card, a script): nobody would see it
  if ((await $.session.surfaces()).length === 0) return
  const chat = await $.session.id()
  const ran = await $.process.run(['reins', 'panel', '--json', '--chat', chat], { timeoutMs: 5000 }).catch(() => undefined)
  if ((await $.session.id()) !== chat) {
    isAskedAgain = true
    return
  }
  const now = understand(ran)
  failures = now.kind === 'silent' ? failures + 1 : 0
  resting = Math.min(failures, 10)
  await update($, seen, () => now)
  if (now.kind === 'panel' && !isTicking) {
    isTicking = true
    $.clock.every(MINUTE, () => tick($))
  }
}

/** One question at a time; what is asked for meanwhile is one more, after it. */
function ask($: EngineInterface): Promise<void> {
  isAskedAgain = true
  asking ??= (async () => {
    try {
      while (isAskedAgain) {
        isAskedAgain = false
        await askOnce($)
      }
    } catch {
      // the next turn asks again
    } finally {
      asking = undefined
    }
  })()
  return asking
}

/** Each minute, and after failures only every second, third, ... and at last every eleventh. */
async function tick($: EngineInterface): Promise<void> {
  if (resting > 0) resting -= 1
  else await ask($)
}

async function show($: EngineInterface): Promise<void> {
  void ask($)
  await $.ui.open({ id: PANE, title: 'reins' })
}

async function dashboard($: EngineInterface, id?: string): Promise<void> {
  const ran = await $.process.run(['reins', 'dashboard', '--open', ...(id === undefined ? [] : [id])], { timeoutMs: 45_000 }).catch(() => undefined)
  const isOpen = ran?.exitCode === 0
  await update($, trouble, () => (isOpen ? '' : `The dashboard did not open: ${said(ran) || 'reins did not answer'}`))
  if (!isOpen) await $.ui.open({ id: PANE, title: 'reins' })
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    await $.command.register({ name: 'reins', description: 'What waits for you in reins' })
    void ask($)
    return next(e)
  })

  // the desktop app and a phone come to a session that runs already
  on('session.attach', async ($, e, next) => {
    const result = await next(e)
    void ask($)
    return result
  })

  // another chat in the same program, which `session.start` does not tell
  on('classic.SessionStart', async ($, e, next) => {
    if (e.source === 'clear' || e.source === 'resume' || e.source === 'fork') {
      await update($, seen, () => nothing)
      void ask($)
    }
    return next(e)
  })

  on('turn.complete', ($, e, next) => {
    if (e.agentId === undefined) void ask($)
    return next(e)
  })

  // no text: Claude would read it
  on('command.run', { command: 'reins' }, async $ => {
    await show($)
    return {}
  })

  on('ui.render', { component: 'AbovePrompt' }, async ($, e, next) => {
    const now = await read($, seen)
    if (e.props.hasSurvey || now.kind !== 'panel' || now.panel.row === '') return next(e)
    const { Box, Button, Text } = $.ui.resolve(e)
    return (
      <Box gap="sm">
        <Box flexShrink={1}>
          <Text wrap="truncate-end">{now.panel.row}</Text>
        </Box>
        <Box flexShrink={0} gap="sm">
          <Button key="show" label="Show" onPress={() => show($)} />
          <Button key="dashboard" label="Dashboard" onPress={() => dashboard($)} />
        </Box>
      </Box>
    )
  })

  on('ui.render', { component: 'Pane', requestId: PANE }, async ($, e) => {
    const { Box, Button, Text } = $.ui.resolve(e)
    const now = await read($, seen)
    const why = await read($, trouble)
    const panel = now.kind === 'panel' ? now.panel : null
    const words = {
      panel: '',
      asking: 'Reading what waits for you.',
      outside: 'There is no workspace of reins here.',
      newer: 'This reins is newer than this plugin. After reins setup plugin in a terminal: /reload-plugins, or a new chat.',
      silent: 'reins did not answer. Claude Code may not find it, it may be older than this plugin, or it took too long; reins version in a terminal tells.',
    }[now.kind]
    const none = panel?.isPartly ? 'Nothing waits for you, but something could not be read.' : 'Nothing waits for you.'
    // the small form of a pane, where a press may not arrive
    if (e.props.placement === 'widget') return <Text>{panel === null ? words : panel.row || none}</Text>
    const item = (i: Item) => (
      <Box gap="sm">
        <Box flexShrink={1}>
          <Text>{i.text}</Text>
        </Box>
        {i.id !== '' && <Button key={`open-${i.id}`} label="Open" onPress={() => dashboard($, i.id)} />}
      </Box>
    )
    return (
      <Box flexDirection="column" gap="md">
        {why !== '' && <Text>{why}</Text>}
        {panel === null && <Text>{words}</Text>}
        {now.kind === 'silent' && now.said !== '' && <Text dimColor>{now.said}</Text>}
        {panel !== null && <Text dimColor>{panel.title}</Text>}
        {panel !== null && (
          <Box flexDirection="column">
            <Text weight="semibold">{panel.session === null ? 'This chat has no session.' : `This chat: ${panel.session.title}`}</Text>
            {panel.session?.lines.map(line => <Text>{line}</Text>)}
          </Box>
        )}
        {panel !== null && (
          <Box flexDirection="column">
            <Text weight="semibold">{panel.waiting === 0 ? none : `Waiting for you: ${panel.waiting}`}</Text>
            {panel.items.map(item)}
            {panel.more > 0 && <Text dimColor>and {panel.more} more</Text>}
          </Box>
        )}
        {panel !== null && panel.notes.length > 0 && <Box flexDirection="column">{panel.notes.map(note => <Text>{note}</Text>)}</Box>}
        <Box gap="sm">
          {now.kind !== 'silent' && now.kind !== 'asking' && <Button key="dashboard" label="Dashboard" onPress={() => dashboard($)} />}
          <Button key="again" label="Read again" onPress={() => ask($)} />
        </Box>
      </Box>
    )
  })
}
