import { expect, test } from 'vitest'
import { gateSource, gateState, isLegacySession, reviewState, rollupStatus, secretEventType, sessionStatus, specKit, stepState, workspaceStatus } from './status'

test('known words have their own text and icon', () => {
  expect(rollupStatus('waiting_on_gate')).toMatchObject({ label: 'Waiting on a gate', icon: 'pause' })
  expect(stepState('dispatched').label).toBe('Running')
  expect(stepState('waiting on gate').label).toBe('Waiting on you')
  expect(gateState({ state: 'not reached', answer_recorded: null }).label).toBe('Not reached')
  expect(specKit('cli_missing')).toBe('Command line tool missing')
})

test('each status of a group looks different without color', () => {
  for (const [look, words] of [
    [rollupStatus, ['unavailable', 'failed', 'waiting_on_gate', 'in_progress', 'idle']],
    [stepState, ['opened', 'dispatched', 'closed', 'rejected', 'failed', 'aborted', 'stale']],
  ] as const) {
    expect(new Set(words.map((w) => look(w).label)).size).toBe(words.length)
  }
})

test('unknown words are shown as text', () => {
  for (const word of ['paused_by_owner', 'constructor', '__proto__', '']) {
    for (const view of [rollupStatus(word), stepState(word), sessionStatus({ status: word, session_status: null }), gateState({ state: word, answer_recorded: null })]) {
      expect(view.icon).toBe('help')
      expect(typeof view.label).toBe('string')
      expect(view.label).not.toBe('')
    }
    expect(typeof gateSource(word)).toBe('string')
    expect(gateSource('sender-unknown')).toBe('In chat, sender not known')
    expect(typeof secretEventType(word)).toBe('string')
  }
  expect(rollupStatus('paused_by_owner').label).toBe('Paused by owner')
})

test('a legacy session never looks as if it were running', () => {
  const legacy = { status: 'none', session_status: 'in_progress' }
  expect(isLegacySession(legacy)).toBe(true)
  expect(sessionStatus({ status: 'waiting_on_gate', session_status: null, legacy: true })).toMatchObject({ label: 'Legacy: waiting on gate' })
  expect(sessionStatus(legacy)).toMatchObject({ label: 'Legacy: in progress', icon: 'history', tone: 'neutral' })
  expect(sessionStatus({ status: 'none', session_status: null }).label).toBe('No run data')
})

test('an install that could not be read is not called idle', () => {
  expect(workspaceStatus({ availability: 'manifest_error', status: 'idle' }).label).toBe('Manifest error')
  expect(workspaceStatus({ availability: 'ok', status: 'idle' }).label).toBe('Idle')
  expect(workspaceStatus({ availability: 'moved_away', status: 'idle' }).label).toBe('Moved away')
})

test('a recorded answer is not asked for again', () => {
  expect(gateState({ state: 'pending', answer_recorded: null }).label).toBe('Waiting on you')
  expect(gateState({ state: 'pending', answer_recorded: 'approve' }).label).toBe('Answered, not picked up')
})

test('a round with unread files says that its next answer waits for the agent', () => {
  const round = (verdict: string | null, answer_waiting: boolean) => reviewState({ verdict, answer_waiting, limit_reached: false }).label
  expect(round('unread', true)).toBe('Answered, not picked up')
  expect(round(null, true)).toBe('Answered, not picked up')
  expect(round('unread', false)).not.toBe('Answered, not picked up')
  // a round that is done takes no other answer
  expect(round('approved', true)).not.toBe('Answered, not picked up')
})
