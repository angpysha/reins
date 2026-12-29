// Which line a comment is about, where it is shown, and which changes are open from the start.

import type { ReviewPart } from '../api/types'
import type { Change } from './answer'
import { readPatch } from './diff'
import type { DiffRow, Hunk } from './diff'

/** So many lines are drawn at once; the rest on request. */
export const MAX_ROWS = 2_000

/** A round with at most so many files that wait shows their changes at once, each with at most so many lines. */
export const FEW_FILES = 5
export const SHORT_CHANGE = 80

/** The numbers of the files whose change is read, and shown when it is short, before the human asks for it. */
export function awaited(parts: ReviewPart[], open: boolean): Set<number> {
  const wait = parts.filter((p) => p.state !== 'approved')
  return new Set(open && wait.length <= FEW_FILES ? wait.map((p) => p.number) : [])
}

export const rowCount = (hunks: Hunk[]) => hunks.reduce((n, h) => n + h.rows.length, 0)
export const isShort = (c: Change) => c.patch === null || rowCount(readPatch(c.patch).hunks) <= SHORT_CHANGE

/** The lines of a file by their number: those of its text, when it was read, and those a change shows. */
export const textOfLines = (content: string | null, hunks: Hunk[]) =>
  new Map([...(content?.split(/\r?\n/).map((l, i) => [i + 1, l] as const) ?? []), ...hunks.flatMap((h) => h.rows).flatMap((r) => (r.now === null ? [] : [[r.now, r.text] as const]))])

export function firstRows(hunks: Hunk[], limit: number): Hunk[] {
  let left = limit
  return hunks.flatMap((h) => {
    const rows = h.rows.slice(0, Math.max(0, left))
    left -= rows.length
    return rows.length === 0 ? [] : [{ ...h, rows }]
  })
}

/**
 * The line of the file as it is now that a click on a row is about. For a removed line it is the line that stands in its place, or
 * at the end the one before it; null when the file has none left. A note of git is no line.
 */
export function lineFor(hunks: Hunk[]): Map<DiffRow, number | null> {
  const to = new Map<DiffRow, number | null>()
  for (const { rows } of hunks) {
    let next: number | null = null
    const last = rows.filter((r) => r.now !== null).at(-1)?.now ?? null
    for (const r of [...rows].reverse()) {
      if (r.sign === '\\') continue
      next = r.now ?? next ?? last
      to.set(r, next)
    }
  }
  return to
}

const ends = (lines: string): [number, number] => {
  const [from, upTo] = lines.split('-').map(Number) as [number, number?]
  return [from, upTo ?? from]
}

/** Whether `line` is one of `7` or `7-9`. */
export const holds = (lines: string, line: number): boolean => {
  const [from, upTo] = ends(lines)
  return lines !== '' && from <= line && line <= upTo
}

/** The line below which a comment stands: the last of its lines that is in view. Null: it stands above the change. */
export function placeOf(lines: string, inView: Set<number>): number | null {
  let last: number | null = null
  for (const n of inView) if (holds(lines, n) && n > (last ?? 0)) last = n
  return last
}

/** `7` or `7-9` from two lines in any order, together with the lines `more`. */
export function spanOf(a: number, b: number, more = ''): string {
  const all = [a, b, ...(more === '' ? [] : ends(more))]
  const [from, upTo] = [Math.min(...all), Math.max(...all)]
  return from === upTo ? `${from}` : `${from}-${upTo}`
}

/** `removed`: a removed line was clicked, and this is the line in its place. */
export const nameOf = (lines: string, removed = false): string =>
  lines === '' ? 'The whole file' : `${lines.includes('-') ? 'Lines' : 'Line'} ${lines}${removed ? ', next to the removed line' : ''}`

/** The begin of a line, to know it again. */
export function startOf(text: string): string {
  const signs = [...text.replace(/^[ \t]+/, '')]
  return signs.length > 100 ? `${signs.slice(0, 100).join('')}…` : signs.join('')
}
