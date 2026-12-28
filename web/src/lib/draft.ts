// What the human has said about a review and not signed yet. It stays in the browser, and becomes the same answer text that is
// typed in a terminal; the tool reads that text and is the one that decides whether it is an answer.

import type { ReviewPart } from '../api/types'
import type { ReviewDoc } from './answer'
import { plural } from './time'

export interface DraftComment {
  id: string
  kind: 'change' | 'remark'
  /** `` for the whole change. */
  path: string
  /** `` for the whole file, else `7` or `7-9`. */
  lines: string
  text: string
}

export interface Draft {
  /** What was on screen when the approvals were given. */
  seen: string
  /** Paths, since the number of a file is another one in another round. */
  ok: string[]
  /** Paths the human has not read, and says so. */
  unread: string[]
  rest: boolean
  /** All others are unread. Never together with `rest`. */
  restUnread: boolean
  comments: DraftComment[]
  /** Paths that were approved on screen when it was changed last: “all others” were none of them. */
  kept?: string[]
  /** When it was changed last, in milliseconds. */
  at: number
}

/** The limits of ReviewParts.fs. The tool checks them; here they only save a way. */
const MAX_COMMENT = 1_000
const MAX_ANSWER = 20_000
const MAX_CHANGES = 20

export const emptyDraft = (seen: string): Draft => ({ seen, ok: [], unread: [], rest: false, restUnread: false, comments: [], at: 0 })
export const drafted = (d: Draft) => d.rest || d.restUnread || d.ok.length > 0 || d.unread.length > 0 || d.comments.length > 0

const isChanged = (d: Draft, path: string) => d.comments.some((c) => c.path === path && c.kind === 'change')

/** Adds a comment, or puts it in the place of the one with its id. */
export function setComment(d: Draft, c: DraftComment): Draft {
  const comments = d.comments.some((x) => x.id === c.id) ? d.comments.map((x) => (x.id === c.id ? c : x)) : [...d.comments, c]
  const without = (paths: string[]) => (c.kind === 'change' ? paths.filter((p) => p !== c.path) : paths)
  return { ...d, comments, ok: without(d.ok), unread: without(d.unread) }
}

export const removeComment = (d: Draft, id: string): Draft => ({ ...d, comments: d.comments.filter((c) => c.id !== id) })

export function toggleOk(d: Draft, path: string): Draft {
  if (d.ok.includes(path)) return { ...d, ok: d.ok.filter((p) => p !== path) }
  return isChanged(d, path) ? d : { ...d, ok: [...d.ok, path], unread: d.unread.filter((p) => p !== path) }
}

export function toggleUnread(d: Draft, path: string): Draft {
  if (d.unread.includes(path)) return { ...d, unread: d.unread.filter((p) => p !== path) }
  return isChanged(d, path) ? d : { ...d, unread: [...d.unread, path], ok: d.ok.filter((p) => p !== path) }
}

/** What is said of all files without an answer; the same once more takes it back. */
export const toggleRest = (d: Draft, word: 'ok' | 'unread'): Draft => ({ ...d, rest: word === 'ok' && !d.rest, restUnread: word === 'unread' && !d.restUnread })

/** How a file is answered now: `rest` only by “rest ok”, `kept` by an earlier answer. */
export type PartInDraft = 'change' | 'ok' | 'unread' | 'rest' | 'kept' | 'open'

export function stateIn(d: Draft, p: ReviewPart): PartInDraft {
  if (isChanged(d, p.path)) return 'change'
  if (d.ok.includes(p.path)) return 'ok'
  if (d.unread.includes(p.path)) return 'unread'
  if (p.state === 'approved') return 'kept'
  if (d.restUnread) return 'unread'
  return d.rest && p.marks.length === 0 ? 'rest' : 'open'
}

/** `7` or `7-9`, `` for the whole file, null when it is neither. */
export function linesOf(text: string): string | null {
  const m = /^\s*(?:(\d{1,9})(?:\s*-\s*(\d{1,9}))?)?\s*$/.exec(text)
  if (!m) return null
  if (m[1] === undefined) return ''
  const from = Number(m[1])
  const upTo = m[2] === undefined ? from : Number(m[2])
  if (from < 1 || upTo < from) return null
  return from === upTo ? `${from}` : `${from}-${upTo}`
}

/** A comment as it stands in the answer: one line. */
export const oneLine = (text: string) => text.replace(/[\s\p{Cc}]+/gu, ' ').trim()

const restLine = (d: Draft) => (d.rest ? ['rest ok'] : d.restUnread ? ['rest unread'] : [])

/** The answer as in a terminal. Files are named by their number: a name can hold anything, and `all` is the whole change. */
export function answerText(parts: ReviewPart[], d: Draft): string {
  const numbers = new Map<string, number | string>(parts.map((p) => [p.path, p.number]))
  const line = (word: string, paths: string[]) => {
    const its = parts.filter((p) => paths.includes(p.path)).map((p) => p.number).sort((a, b) => a - b)
    return its.length > 0 ? [`${word} ${its.join(' ')}`] : []
  }
  numbers.set('', 'all')
  return [
    'review',
    ...line('ok', d.ok),
    ...line('unread', d.unread),
    ...d.comments.map((c) => `${c.kind} ${numbers.get(c.path) ?? '?'}${c.lines && `:${c.lines}`} ${oneLine(c.text)}`),
    ...restLine(d),
  ].join('\n')
}

/** Why this is no answer yet. */
export function faults(parts: ReviewPart[], d: Draft): string[] {
  const out: string[] = []
  const known = new Map(parts.map((p) => [p.path, p]))
  for (const path of new Set(d.comments.filter((c) => c.path !== '' && !known.has(c.path)).map((c) => c.path))) out.push(`There is a comment on ${path}, which is not in this review any more; delete it`)
  for (const c of d.comments) {
    const n = oneLine(c.text).length
    if (n > MAX_COMMENT) out.push(`A comment on ${c.path || 'the whole change'} has ${n} characters; ${MAX_COMMENT} are the limit`)
  }
  const changes = new Map<string, number>()
  for (const c of d.comments) {
    const part = known.get(c.path)
    if (part && c.kind === 'change') changes.set(part.repo ?? '', (changes.get(part.repo ?? '') ?? 0) + 1)
  }
  const general = d.comments.filter((c) => c.path === '' && c.kind === 'change').length
  // every repo with a file answers them, next to its own
  for (const repo of new Set(parts.map((p) => p.repo ?? ''))) {
    const n = (changes.get(repo) ?? 0) + general
    if (n > MAX_CHANGES) out.push(`${n} changes in ${repo || 'the workspace itself'}${general > 0 ? ', with those for the whole change' : ''}; ${MAX_CHANGES} are the limit for one round`)
  }
  const length = answerText(parts, d).length
  if (length > MAX_ANSWER) out.push(`The answer has ${length} characters; ${MAX_ANSWER} are the limit`)
  const waiting = parts.filter((p) => stateIn(d, p) === 'open')
  const list = (of: ReviewPart[]) => `${of.slice(0, 20).map((p) => p.number).join(', ')}${of.length > 20 ? ', …' : ''}`
  const marked = waiting.filter((p) => p.marks.length > 0)
  const open = waiting.filter((p) => p.marks.length === 0)
  if (marked.length > 0) out.push(`${plural(marked.length, 'marked file needs', 'marked files need')} an answer of ${marked.length === 1 ? 'its' : 'their'} own${d.rest ? ', “The rest is ok” does not cover ' + (marked.length === 1 ? 'it' : 'them') : ''}: ${list(marked)}`)
  if (open.length > 0) out.push(`${plural(open.length, 'file has', 'files have')} no answer: ${list(open)}`)
  else if (marked.length > 0) return out
  else if (!drafted(d)) out.push('Nothing is said yet: approve a file, or approve the rest')
  else if (!d.rest && !d.restUnread && d.ok.length === 0 && d.unread.length === 0 && d.comments.every((c) => c.kind === 'remark')) out.push('A remark approves nothing: to approve the round, choose “The rest is ok”')
  return out
}

/**
 * The draft for what is on screen now. An approval was given to what was there before, so it goes when that changed; what was
 * not read before is not read now either. In a round
 * that takes no answer any more (`open` is false) nothing changes: its own answer is part of what is shown.
 */
export function newer(d: Draft | null, seen: string, open: boolean): { draft: Draft; dropped: boolean } {
  if (!d) return { draft: emptyDraft(seen), dropped: false }
  if (d.seen === seen || !open) return { draft: d, dropped: false }
  return { draft: { ...d, seen, ok: [], rest: false }, dropped: d.ok.length > 0 || d.rest }
}

/**
 * Whether the round holds this very answer. Another one, from a terminal, the chat or another window, does not replace a draft. An
 * answer that went on from one with unread files holds what that one said too. When it is not sure, the draft stays.
 */
export function isStored(doc: Pick<ReviewDoc, 'round' | 'verdict' | 'parts' | 'comments' | 'by_rest' | 'went_on'>, d: Draft): boolean {
  if (doc.verdict === null) return false
  const said = (c: { kind: string; path: string; lines: string | null; text: string }) => JSON.stringify([c.kind, c.path, c.lines ?? '', oneLine(c.text)])
  const written = doc.comments.map(said)
  if (doc.went_on ? d.comments.some((c) => !written.includes(said(c))) : written.join('\n') !== d.comments.map(said).join('\n')) return false
  if ([...d.ok, ...d.unread].some((path) => !doc.parts.some((p) => p.path === path))) return false
  // `approved_in` is of the answer, while the state also says whether the file changed since
  return doc.parts.every((p) => {
    const byRest = doc.by_rest.includes(p.number)
    if (isChanged(d, p.path)) return p.approved_in === null
    if (d.ok.includes(p.path)) return p.approved_in === doc.round && !byRest
    if (d.unread.includes(p.path)) return p.state === 'unread'
    // “the rest is unread”, and here it is approved: the same only when it was so before that was said
    if (d.restUnread && p.approved_in === doc.round) return d.kept?.includes(p.path) ?? false
    if (byRest) return d.rest || doc.went_on
    if (p.approved_in !== null) return p.approved_in < doc.round || doc.went_on
    return d.restUnread && p.state === 'unread'
  })
}

/** A draft in words, by path: the numbers belong to its round. */
export const draftText = (d: Draft): string =>
  [...d.ok.map((p) => `ok ${p}`), ...d.unread.map((p) => `unread ${p}`), ...d.comments.map((c) => `${c.kind} ${c.path || 'all'}${c.lines && `:${c.lines}`} ${oneLine(c.text)}`), ...restLine(d)].join('\n')

/** The draft in what the browser holds. Null when there is none, or something that is no draft. */
export function readDraft(raw: string | null): Draft | null {
  let o: Partial<Draft> | null
  try {
    o = JSON.parse(raw ?? 'null') as Partial<Draft> | null
  } catch {
    return null
  }
  const isText = (x: unknown): x is string => typeof x === 'string'
  const isComment = (c: unknown): c is DraftComment => {
    const x = c as Partial<DraftComment> | null
    return typeof x === 'object' && x !== null && [x.id, x.path, x.lines, x.text].every(isText) && (x.kind === 'change' || x.kind === 'remark')
  }
  // a draft of before there was `unread`
  if (typeof o === 'object' && o !== null) o = { unread: [], restUnread: false, ...o }
  return typeof o === 'object' && o !== null && isText(o.seen) && typeof o.rest === 'boolean' && typeof o.at === 'number' && Array.isArray(o.ok) && o.ok.every(isText)
    && typeof o.restUnread === 'boolean' && Array.isArray(o.unread) && o.unread.every(isText)
    && Array.isArray(o.comments) && o.comments.every(isComment) && (o.kept === undefined || (Array.isArray(o.kept) && o.kept.every(isText)))
    ? (o as Draft)
    : null
}

// The browser holds the one draft of a round, for every tab. So a page keeps no copy: it draws what is there, and a change is
// made to what is there at that moment. Only a human changes or deletes a draft; the one exception is `settleDraft`.

const PREFIX = 'reins-draft:'
const KEPT_MS = 30 * 86_400_000
export const draftName = (workspace: string, session: string, round: number) => PREFIX + JSON.stringify([workspace, session, round])

/** What the browser did not take. It lives as long as the page. */
const unkept = new Map<string, string>()
const readers = new Set<() => void>()
const tellAll = () => readers.forEach((f) => f())

/** `f` is called when a draft changes, in this tab or in another one. */
export function onDrafts(f: () => void): () => void {
  const onStorage = (e: StorageEvent) => {
    if (e.key === null || e.key.startsWith(PREFIX)) f()
  }
  readers.add(f)
  window.addEventListener('storage', onStorage)
  return () => {
    readers.delete(f)
    window.removeEventListener('storage', onStorage)
  }
}

export function rawDraft(name: string): string | null {
  try {
    return unkept.get(name) ?? localStorage.getItem(name)
  } catch {
    return null
  }
}

/** False when the browser did not keep the last change. */
export const isKept = (name: string) => !unkept.has(name)

/** A change by the human, made to the draft as it is now: another tab may have written since this one was drawn. `kept`: see `Draft`. */
export function changeDraft(name: string, seen: string, open: boolean, change: (d: Draft) => Draft, kept: string[] = []): void {
  const next: Draft = { ...change(newer(readDraft(rawDraft(name)), seen, open).draft), kept, at: Date.now() }
  if (!drafted(next)) return removeDraft(name)
  const text = JSON.stringify(next)
  try {
    localStorage.setItem(name, text)
    unkept.delete(name)
    forgetOld(name)
  } catch {
    unkept.set(name, text)
  }
  tellAll()
}

export function removeDraft(name: string): void {
  unkept.delete(name)
  try {
    localStorage.removeItem(name)
  } catch {
    // there is no storage, so nothing is left
  }
  tellAll()
}

/** Removes the draft when it is the answer the round holds: nothing of it is lost then. Any other draft stays. */
export function settleDraft(name: string, doc: ReviewDoc): void {
  const d = readDraft(rawDraft(name))
  if (d && isStored(doc, d)) removeDraft(name)
}

function forgetOld(but: string): void {
  for (const key of Object.keys(localStorage)) {
    if (!key.startsWith(PREFIX) || key === but) continue
    const old = readDraft(localStorage.getItem(key))
    if (!old || Date.now() - old.at > KEPT_MS) localStorage.removeItem(key)
  }
}

/** The rounds before `round` that still have a draft, the newest first: as one text, so that it can be compared. */
export function olderDrafts(workspace: string, session: string, round: number): string {
  const found: number[] = []
  try {
    for (const key of Object.keys(localStorage)) {
      if (!key.startsWith(PREFIX)) continue
      for (let n = round - 1; n > 0; n--) if (key === draftName(workspace, session, n) && readDraft(rawDraft(key))) found.push(n)
    }
  } catch {
    // no storage, no older draft
  }
  return found.sort((a, b) => b - a).join(' ')
}
