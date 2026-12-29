import type { Session, Workspace } from '../api/types'

// One place for how every status word of the document is shown. A word this page does not know is shown as text
// with a neutral icon.

export type Tone = 'neutral' | 'info' | 'good' | 'warning' | 'critical'
export type StatusIcon = 'alert' | 'ban' | 'check' | 'clock' | 'dot' | 'help' | 'history' | 'pause' | 'play' | 'x'

export interface StatusView {
  label: string
  tone: Tone
  icon: StatusIcon
  hint?: string
}

type Table = Record<string, StatusView>

/** `some_new_state` becomes `Some new state`. */
export function humanize(word: string): string {
  const text = word.replace(/[_-]+/g, ' ').trim()
  return text ? text.charAt(0).toUpperCase() + text.slice(1) : 'Unknown'
}

function look(table: Table, word: string): StatusView {
  // Own keys only: a word like `constructor` must not find something on the prototype.
  return (Object.hasOwn(table, word) ? table[word] : undefined) ?? { label: humanize(word), tone: 'neutral', icon: 'help' }
}

const rollup: Table = {
  unavailable: { label: 'Unavailable', tone: 'critical', icon: 'ban', hint: 'The folder could not be found' },
  failed: { label: 'Failed', tone: 'critical', icon: 'alert', hint: 'A run failed or was refused' },
  waiting_on_gate: { label: 'Waiting on a gate', tone: 'warning', icon: 'pause', hint: 'A gate waits for a human answer' },
  in_progress: { label: 'In progress', tone: 'info', icon: 'play' },
  idle: { label: 'Idle', tone: 'neutral', icon: 'dot', hint: 'Nothing is running' },
}
export const rollupStatus = (word: string) => look(rollup, word)

const availability: Table = {
  path_unavailable: { label: 'Folder not found', tone: 'critical', icon: 'ban', hint: 'The registered folder does not exist or cannot be read' },
  not_installed: { label: 'Not installed', tone: 'neutral', icon: 'help', hint: 'The folder has no reins install' },
  manifest_error: { label: 'Manifest error', tone: 'critical', icon: 'alert', hint: 'pipeline.manifest.json could not be read' },
}

/** An install that could not be read says why; its `idle` would be misleading (the contract sends `idle` there). */
export function workspaceStatus(w: Pick<Workspace, 'availability' | 'status'>): StatusView {
  return w.availability === 'ok' ? rollupStatus(w.status) : look(availability, w.availability)
}

const session: Table = {
  in_progress: { label: 'In progress', tone: 'info', icon: 'play' },
  waiting_on_gate: { label: 'Waiting on a gate', tone: 'warning', icon: 'pause' },
  failed: { label: 'Failed', tone: 'critical', icon: 'alert' },
  refused: { label: 'Refused', tone: 'critical', icon: 'ban', hint: 'The tool will not continue this run' },
  completed: { label: 'Completed', tone: 'good', icon: 'check' },
  closed: { label: 'Closed', tone: 'neutral', icon: 'x' },
  superseded: { label: 'Superseded', tone: 'neutral', icon: 'history', hint: 'A newer run took its place' },
  released: { label: 'Released', tone: 'neutral', icon: 'x', hint: 'The run was given up' },
  none: { label: 'No run data', tone: 'neutral', icon: 'dot' },
}

/** FR-011: a session from before run tracking. It has a status of its own but no run data. */
type LegacyFields = Pick<Session, 'status' | 'session_status'> & Partial<Pick<Session, 'legacy'>>

/** No run data but an old status, or a run in the lane format before agent steps, whose engine may say `paused` for ever. */
export function isLegacySession(s: LegacyFields): boolean {
  return s.legacy === true || (s.status === 'none' && s.session_status !== null)
}

export function sessionStatus(s: LegacyFields): StatusView {
  if (isLegacySession(s)) {
    return {
      label: `Legacy: ${humanize(s.session_status ?? s.status).toLowerCase()}`,
      tone: 'neutral',
      icon: 'history',
      hint: 'From before run tracking. This is the last status written; nothing is running',
    }
  }
  return look(session, s.status)
}

const step: Table = {
  opened: { label: 'Opened', tone: 'info', icon: 'clock', hint: 'The step is ready but not handed out yet' },
  dispatched: { label: 'Running', tone: 'info', icon: 'play', hint: 'The step is with the agent (dispatched)' },
  closed: { label: 'Done', tone: 'good', icon: 'check', hint: 'The handoff was accepted (closed)' },
  rejected: { label: 'Handoff refused', tone: 'warning', icon: 'history', hint: 'The step will be tried again (rejected)' },
  failed: { label: 'Failed', tone: 'critical', icon: 'alert', hint: 'A human has to retry the step' },
  aborted: { label: 'Aborted', tone: 'critical', icon: 'x' },
  stale: { label: 'Stale', tone: 'warning', icon: 'clock', hint: 'The agent has not answered in time' },
  'waiting on gate': { label: 'Waiting on you', tone: 'warning', icon: 'pause' },
}
export const stepState = (word: string) => look(step, word)

const task: Table = {
  waiting: { label: 'Waiting', tone: 'neutral', icon: 'clock', hint: 'Not started; a task it waits for is not done' },
  ready: { label: 'Ready', tone: 'neutral', icon: 'dot', hint: 'Not started; nothing holds it' },
  in_progress: { label: 'In progress', tone: 'info', icon: 'play' },
  failed: { label: 'Failed', tone: 'critical', icon: 'alert', hint: 'A human has to retry its step' },
  in_review: { label: 'In review', tone: 'warning', icon: 'pause', hint: 'The work was accepted; the review is not approved yet' },
  done: { label: 'Done', tone: 'good', icon: 'check' },
}
/** A task of the plan. */
export const taskState = (word: string) => look(task, word)

/** An agent that was started by another. The document does not say how it ended. */
export const startedAgentState = (mayWork: boolean): StatusView =>
  mayWork
    ? { label: 'Card still out', tone: 'info', icon: 'help', hint: 'The card is still out. Whether this agent still works is not written down' }
    : { label: 'Ended', tone: 'neutral', icon: 'check', hint: 'The attempt it worked on is over. How this agent itself ended is not written down' }

const cardSession: Table = {
  not_started: { label: 'Not started', tone: 'neutral', icon: 'clock', hint: 'No session has the card yet' },
  did_not_start: { label: 'Did not start', tone: 'warning', icon: 'alert' },
  working: { label: 'Working', tone: 'info', icon: 'play' },
  asked_for_permission: { label: 'Asked for a permission', tone: 'warning', icon: 'pause', hint: 'Whether it still waits is not known' },
  turn_over: { label: 'Turn ended, no handoff', tone: 'warning', icon: 'pause' },
  ended: { label: 'Ended, no handoff', tone: 'warning', icon: 'alert' },
  stopped: { label: 'Stopped, no handoff', tone: 'warning', icon: 'x' },
  unknown: { label: 'State not known', tone: 'warning', icon: 'help' },
}
/** The session of a card (023). */
export const cardSessionState = (word: string) => look(cardSession, word)

const gate: Table = {
  approved: { label: 'Approved', tone: 'good', icon: 'check' },
  rejected: { label: 'Rejected', tone: 'critical', icon: 'x' },
  pending: { label: 'Waiting on you', tone: 'warning', icon: 'pause' },
  'not reached': { label: 'Not reached', tone: 'neutral', icon: 'dot' },
}

export function gateState(g: { state: string; answer_recorded: string | null }): StatusView {
  if (g.state === 'pending' && g.answer_recorded !== null) {
    return { label: 'Answered, not picked up', tone: 'info', icon: 'clock', hint: 'The answer is recorded; the tool has not used it yet' }
  }
  return look(gate, g.state)
}

const text = (table: Record<string, string>, word: string) => (Object.hasOwn(table, word) ? table[word] : undefined) ?? humanize(word)

export const gateSource = (word: string) =>
  text({ 'human-attested': 'Human, in chat', 'sender-unknown': 'In chat, sender not known', ssh_key: 'Human, signed with an SSH key', passkey: 'Human, signed with a passkey', unattested: 'Not attested', 'step done': 'Recorded by the tool' }, word)

export const specKit = (word: string) =>
  text({ ok: 'Ready', not_initialized: 'Not initialized', cli_missing: 'Command line tool missing', degraded_disabled: 'Turned off' }, word)

export const secretEventType = (word: string) =>
  text({ secret_seen: 'Seen in tool output', secret_detected: 'Found in files', secret_scan_failed: 'Scan failed' }, word)

const partStates: Table = {
  open: { label: 'Not answered', tone: 'warning', icon: 'pause' },
  approved: { label: 'Approved', tone: 'good', icon: 'check' },
  changes: { label: 'Changes asked', tone: 'warning', icon: 'history' },
  changed: { label: 'Changed since', tone: 'warning', icon: 'alert', hint: 'It changed after you approved it, so it needs an answer again' },
  unread: { label: 'Unread', tone: 'warning', icon: 'pause', hint: 'You said that you have not read it' },
}
/** One changed file of a review round. */
export const partState = (word: string) => look(partStates, word)

/** Why a file wants an answer of its own. The words say it, the sign and the colour only help. */
export const markState = (kind: string): StatusView => (kind === 'destructive' ? { label: 'Destructive', tone: 'critical', icon: 'alert' } : { label: kind[0]!.toUpperCase() + kind.slice(1), tone: 'warning', icon: 'dot' })

/** How a file is answered in the draft that is not signed yet. */
export const draftState: Record<'change' | 'ok' | 'rest' | 'unread', StatusView> = {
  change: { label: 'Change asked, in your draft', tone: 'warning', icon: 'history' },
  ok: { label: 'OK, in your draft', tone: 'good', icon: 'check' },
  rest: { label: 'By “rest ok”, in your draft', tone: 'neutral', icon: 'check', hint: 'You approve it together with the others, not by itself' },
  unread: { label: 'Unread, in your draft', tone: 'neutral', icon: 'pause', hint: 'It is not approved, and no change is asked for' },
}

const verdicts: Table = {
  approved: { label: 'Approved', tone: 'good', icon: 'check' },
  changes_requested: { label: 'Changes asked', tone: 'warning', icon: 'history' },
  unread: { label: 'Files unread', tone: 'warning', icon: 'pause', hint: 'The round is still open: you go on with it' },
}
export const verdictState = (word: string) => look(verdicts, word)
export function reviewState(r: { verdict: string | null; answer_waiting: boolean; limit_reached: boolean }): StatusView {
  if (r.limit_reached) return { label: 'No more rounds', tone: 'warning', icon: 'pause', hint: 'The lane allows no more rounds with changes' }
  // a round with unread files takes the next answer
  if (r.verdict !== null && !(r.verdict === 'unread' && r.answer_waiting)) return look(verdicts, r.verdict)
  return r.answer_waiting
    ? { label: 'Answered, not picked up', tone: 'info', icon: 'clock', hint: 'The answer is recorded; the agent has not stored it yet' }
    : { label: 'Waiting on you', tone: 'warning', icon: 'pause' }
}

const usageLink: Table = {
  exact: { label: 'Measured', tone: 'good', icon: 'check', hint: 'Counted from the log of the host, found by the mark of the attempt' },
  by_time: { label: 'Measured, matched by time', tone: 'neutral', icon: 'clock', hint: 'Counted from the log of the host. The mark was not found, so the calls were matched to the attempt by their time' },
  none: { label: 'Not available', tone: 'warning', icon: 'help', hint: 'What this attempt used is not known. It is not zero' },
}
/** How sure it is that an amount belongs to its attempt. */
export const usageLinkState = (word: string) => look(usageLink, word)

const usageStates: Table = {
  collected: { label: 'Collected', tone: 'good', icon: 'check' },
  not_collected: { label: 'Not collected', tone: 'neutral', icon: 'help', hint: 'What this session used is not known. It is not zero' },
  damaged: { label: 'Usage file damaged', tone: 'warning', icon: 'alert', hint: 'usage.json of this session cannot be read' },
}
export const usageState = (word: string) => look(usageStates, word)
