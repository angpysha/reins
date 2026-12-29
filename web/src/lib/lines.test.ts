import { describe, expect, test } from 'vitest'
import type { ReviewPart } from '../api/types'
import type { Change } from './answer'
import { readPatch } from './diff'
import { FEW_FILES, SHORT_CHANGE, awaited, firstRows, isShort, lineFor, nameOf, placeOf, spanOf, startOf, textOfLines } from './lines'

const hunks = (...lines: string[]) => readPatch(['diff --git a/x b/x', ...lines, ''].join('\n')).hunks
const targets = (h: ReturnType<typeof hunks>) => {
  const to = lineFor(h)
  return h.flatMap((g) => g.rows).map((r) => `${r.sign}${r.text}>${to.get(r)}`)
}

describe('the line a click is about', () => {
  test('a line that is there is itself; a removed one leads to the line in its place', () => {
    expect(targets(hunks('@@ -4,4 +4,3 @@', ' a', '-b', '-c', '+B', ' d'))).toEqual([' a>4', '-b>5', '-c>5', '+B>5', ' d>6'])
  })

  test('a removed line at the end of the file leads to the last one', () => {
    expect(targets(hunks('@@ -1,2 +1 @@', ' a', '-b'))).toEqual([' a>1', '-b>1'])
    // not into the next piece of the file
    expect(targets(hunks('@@ -1,2 +1 @@', ' a', '-b', '@@ -9 +8 @@', ' z')).slice(0, 2)).toEqual([' a>1', '-b>1'])
  })

  test('a deleted or emptied file has no line, and a note of git is none', () => {
    expect(targets(hunks('deleted file mode 100644', '@@ -1,2 +0,0 @@', '-a', '-b'))).toEqual(['-a>null', '-b>null'])
    expect(targets(hunks('@@ -1 +1 @@', '+a', '\\ No newline at end of file'))[1]).toMatch(/>undefined$/)
  })
})

describe('where a comment stands', () => {
  test('below its last line that is in view', () => {
    const inView = new Set([3, 4, 5, 20])
    expect(placeOf('4', inView)).toBe(4)
    expect(placeOf('3-5', inView)).toBe(5)
    expect(placeOf('5-12', inView)).toBe(5)
    expect(placeOf('1-999999999', inView)).toBe(20)
  })

  test('nowhere, for the whole file and for lines that are not in view', () => {
    expect(placeOf('', new Set([1]))).toBeNull()
    expect(placeOf('7-9', new Set([5, 20]))).toBeNull()
  })

  test('a range is a range from either end, and grows by one more line', () => {
    expect(spanOf(9, 7)).toBe('7-9')
    expect(spanOf(7, 7)).toBe('7')
    expect(spanOf(3, 3, '7-9')).toBe('3-9')
    expect(spanOf(8, 8, '7-9')).toBe('7-9')
  })
})

describe('what a comment is about, in words', () => {
  test('its lines, or the file, and the removed line that was clicked', () => {
    expect(nameOf('5')).toBe('Line 5')
    expect(nameOf('5-7')).toBe('Lines 5-7')
    expect(nameOf('')).toBe('The whole file')
    expect(nameOf('6', true)).toBe('Line 6, next to the removed line')
  })

  test('the text of a line is cut, and never in the middle of a sign', () => {
    expect(startOf('   let a = 1')).toBe('let a = 1')
    expect(startOf('x'.repeat(500))).toBe(`${'x'.repeat(100)}…`)
    expect(startOf('\u{1F600}'.repeat(101))).toBe(`${'\u{1F600}'.repeat(100)}…`)
    // a sign that cannot be seen is not taken for a blank
    expect(startOf('\u3164 a')).toBe('\u3164 a')
  })
})

describe('what is open from the start', () => {
  const part = (number: number, state = 'open'): ReviewPart => ({ number, path: `${number}`, repo: null, state, approved_in: null, note: null, marks: [], loss: [] })
  const change = (rows: number, over: Partial<Change> = {}): Change => ({ number: 1, path: 'x', kind: 'text', why: '', patch: `diff\n@@ -0,0 +1,${rows} @@\n${'+a\n'.repeat(rows)}`, ...over })

  test('the files that wait, when they are few', () => {
    const few = Array.from({ length: FEW_FILES }, (_, i) => part(i + 1))
    expect(awaited(few, true)).toEqual(new Set([1, 2, 3, 4, 5]))
    expect(awaited([...few, part(6)], true)).toEqual(new Set())
    // a file that was approved and did not change is read already
    expect(awaited([...few, part(6, 'approved')], true)).toEqual(new Set([1, 2, 3, 4, 5]))
    expect(awaited(few, false)).toEqual(new Set())
  })

  test('and of these each one whose change is short', () => {
    expect(isShort(change(SHORT_CHANGE))).toBe(true)
    expect(isShort(change(SHORT_CHANGE + 1))).toBe(false)
    expect(isShort(change(0, { kind: 'binary', patch: null }))).toBe(true)
  })
})

test('only so many lines are drawn at once', () => {
  const h = hunks('@@ -1,2 +1,2 @@', ' a', ' b', '@@ -9,2 +9,2 @@', ' c', ' d')
  expect(firstRows(h, 3).map((g) => g.rows.length)).toEqual([2, 1])
  expect(firstRows(h, 2).map((g) => g.rows.length)).toEqual([2])
  expect(firstRows(h, Infinity)).toEqual(h)
})

test('the text a comment quotes comes from the file, also where the change does not show the line', () => {
  const { hunks } = readPatch('@@ -2,2 +2,2 @@\n-old\n+new\n b\n')
  expect([...textOfLines(null, hunks)]).toEqual([[2, 'new'], [3, 'b']])
  expect([...textOfLines('a\r\nnew\r\nb', hunks)]).toEqual([[1, 'a'], [2, 'new'], [3, 'b']])
})
