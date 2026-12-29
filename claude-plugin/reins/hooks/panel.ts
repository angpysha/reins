// What `reins panel --json` said, made ready to be drawn. Nothing here knows Claude Code, and no rule of reins is here: the words are
// its own. They come from files that agents write, so they are text: of one line, without signs that steer a terminal, and cut.

import type { Item, Seen, Session } from '../state'

export type Ran = { exitCode: number; stdout: string; stderr: string; isStdoutTruncated: boolean }
type Json = Record<string, unknown>

const isObject = (v: unknown): v is Json => typeof v === 'object' && v !== null && !Array.isArray(v)
const list = (v: unknown): unknown[] => (Array.isArray(v) ? v : [])
const isCount = (v: unknown): v is number => typeof v === 'number' && Number.isSafeInteger(v) && v >= 0

const line = (v: unknown): string => (typeof v === 'string' ? v.replace(/[\p{Cc}\p{Cf}\p{Cs}\p{Zl}\p{Zp}\s]+/gu, ' ').trim() : '')

const text = (v: unknown): string => {
  const all = line(v)
  return all.length > 300 ? `${[...all].slice(0, 299).join('')}…` : all
}

/** One line of the pane. The end stays too: it tells a file or a session from others with the same start. */
const short = (v: unknown, most = 80): string => {
  const all = [...line(v)]
  return all.length > most ? `${all.slice(0, most - 21).join('')}…${all.slice(-20).join('')}` : all.join('')
}
const name = (v: unknown): string => short(v, 40)

const texts = (v: unknown, most: number, cut: (v: unknown) => string = short): string[] => {
  const all = list(v).map(t => cut(t)).filter(t => t !== '')
  return all.length > most ? [...all.slice(0, most), `and ${all.length - most} more`] : all
}

const itemOf = (v: unknown): Item | null => {
  if (!isObject(v) || text(v.asked) === '') return null
  const later = text(v.later)
  // only an id goes back to the program, so nothing here can be another argument of it
  const id = typeof v.id === 'string' && /^[0-9a-f]{8}$/.test(v.id) ? v.id : ''
  return { id, text: `${name(v.workspace)} / ${name(v.session)}: ${text(v.asked)}${later === '' ? '' : ` (${later})`}` }
}

const sessionOf = (v: unknown, items: Item[]): Session | null => {
  if (!isObject(v)) return null
  const q = isObject(v.question) ? v.question : {}
  const asked = short(q.asked)
  // one that waits is in the list below, unless more than five wait
  const question = asked === '' ? [] : q.answered === true ? [`Answered: ${asked}`] : items.some(i => i.id === q.id) ? [] : [`Asked: ${asked}`]
  return { title: `${name(v.name)}, ${name(v.state)}`, lines: [...texts(v.steps, 5), ...question, ...texts(v.marks, 5), ...texts([v.usage], 1)] }
}

/** The first line a program wrote, for the reason it failed. One that only warns is no reason when there is another. */
export const said = (ran: Ran | undefined): string => {
  // without colours: they would hide how a line begins
  const lines = (ran?.stderr || ran?.stdout || '').replace(/\u001b\[[0-9;]*m/g, '').split('\n').map(text).filter(l => l !== '')
  return lines.find(l => !/^(WARN|NOTE)\b/.test(l)) ?? lines[0] ?? ''
}

/** `undefined`: it could not be started, or took too long. */
export const understand = (ran: Ran | undefined): Seen => {
  if (ran === undefined || ran.exitCode !== 0) return { kind: 'silent', said: said(ran) }
  let doc: unknown = null
  try {
    doc = ran.isStdoutTruncated ? null : JSON.parse(ran.stdout)
  } catch {
    // no JSON
  }
  if (!isObject(doc) || typeof doc.version !== 'number') return { kind: 'silent', said: '' }
  if (doc.version !== 1) return { kind: 'newer' }
  const workspace = name(doc.workspace)
  if (workspace === '') return { kind: 'outside' }
  // half an answer is none: it would look like a list where nothing waits
  if (!isCount(doc.waiting) || !Array.isArray(doc.items)) return { kind: 'silent', said: '' }
  const waiting = Math.max(doc.waiting, doc.items.length)
  const items = doc.items.slice(0, 5).map(itemOf).filter(i => i !== null)
  const notes = [...texts(doc.warnings, 5, text), ...texts(doc.problems, 5, text)]
  const title = `${workspace}, read at ${text(doc.read)}`
  return { kind: 'panel', panel: { row: text(doc.row), title, session: sessionOf(doc.session, items), waiting, items, more: isCount(doc.more) ? doc.more : 0, notes, isPartly: list(doc.problems).length > 0 } }
}
