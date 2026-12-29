import { describe, expect, test } from 'vitest'
import { readPatch } from './diff'
import { placeOf, spanOf } from './lines'
import { linesIn, marksOf, spotsOf, view } from './rendered'

const spots = (content: string) => {
  const v = view(content)
  if (!v.ok) throw new Error(v.why)
  return spotsOf(v.blocks)
}
/** The hunks of a change given as lines with their sign, from line 1 on. */
const change = (...rows: string[]) => readPatch(`@@ -1,9 +1,9 @@\n${rows.join('\n')}\n`).hunks

describe('the parts a comment can be about', () => {
  test('are the smallest ones with lines of their own', () => {
    const text = '# a\n\nb\nc\n\n- d\n  e\n  - f\n-\n- g\n\n  h\n\n| i |\n|---|\n| j |\n\n> k\n> l\n\n```sh\nm\n\nn\n```\n\n---\n'
    expect(spots(text).map((s) => spanOf(s.from, s.to))).toEqual(['1', '3-4', '6-7', '8', '9', '10', '12', '14', '16', '18-19', '21', '22', '23', '24', '27'])
  })

  test('a comment stands below the last part it holds, and one on a blank line has none', () => {
    const inView = linesIn(spots('# a\n\nb\nc\n\nd\n'))
    expect([...inView]).toEqual([1, 3, 4, 6])
    expect(placeOf('1-5', inView)).toBe(4)
    expect(placeOf('2', inView)).toBeNull()
  })
})

describe('what changed is said at its part', () => {
  const marks = (content: string, ...rows: string[]) => {
    const m = marksOf(change(...rows), spots(content))
    return { ...m, words: Object.fromEntries(m.words), notes: Object.fromEntries([...m.notes].map(([k, v]) => [k, v.map((n) => `${n.text} -> ${n.line}`)])) }
  }

  test('new, changed, and lines that were removed', () => {
    expect(marks('# a\n\nb2\n\nnew\n\nc\n', ' # a', ' ', '-b', '+b2', ' ', '+new', '+', ' c')).toEqual({ words: { 3: 'changed', 5: 'new' }, notes: {}, whole: false })
    expect(marks('# a\n\nc\n', ' # a', ' ', '-gone', '-gone too', ' c')).toEqual({ words: {}, notes: { 3: ['2 lines removed here -> 3'] }, whole: false })
  })

  test('a paragraph with one line changed or removed is changed, and names it', () => {
    expect(marks('a\nb\nc\n', ' a', '+b', ' c').words).toEqual({ 1: 'changed' })
    expect(marks('a\nc\n', ' a', '-b', ' c').notes).toEqual({ 1: ['1 line removed here -> 2'] })
  })

  test('more lines gone than came are counted', () => {
    expect(marks('one\n', '-a', '-b', '-c', '+one')).toMatchObject({ words: { 1: 'changed' }, notes: { 1: ['3 lines are 1 line now -> 1'] } })
  })

  test('nothing is without a mark: lines the view does not show, and the end of the file', () => {
    expect(marks('a\n\n\nb\n', ' a', ' ', '+', ' b').notes).toEqual({ 4: ['Line 3 changed; rendered it shows nothing -> 3'] })
    expect(marks('a\n\nb\n', ' a', '-x', '-y', '+', ' b').notes).toEqual({ 3: ['2 lines are 1 line now; rendered it shows nothing -> 2'] })
    expect(marks('a\n', ' a', '-x').notes).toEqual({ end: ['1 line removed here -> 1'] })
    expect(marks('', '-x').notes).toEqual({ end: ['1 line removed here -> null'] })
    expect(marks('| a |\n|:--|\n| b |\n', ' | a |', '-|---|', '+|:--|', ' | b |').notes).toEqual({ 3: ['Line 2 changed; rendered it shows nothing -> 2'] })
  })

  test('a file that is new in all its parts says so once', () => {
    expect(marks('# a\n\nb\n', '+# a', '+', '+b')).toEqual({ words: {}, notes: {}, whole: true })
    // but not when something was removed too
    expect(marks('\na\n', '-x', ' ', '+a')).toMatchObject({ words: { 2: 'new' }, whole: false })
  })

  test('no line of a change is left out, whatever was changed', () => {
    let seed = 5
    const rnd = (n: number) => (seed = (seed * 48271) % 2147483647) % n
    const words = ['a', '', '- b', '| c |', '|---|', '# d', '```', '> e', '  f', '---', '1. g', '<!-- h', '-->']
    for (let run = 0; run < 3_000; run++) {
      const rows = Array.from({ length: 1 + rnd(14) }, () => [' ', ' ', '+', '-'][rnd(4)]! + words[rnd(words.length)]!)
      const now = rows.filter((r) => r[0] !== '-').map((r) => `${r.slice(1)}\n`).join('')
      const v = view(now)
      if (!v.ok) continue
      const s = spotsOf(v.blocks)
      const m = marksOf(change(...rows), s)
      const [added, removed] = ['+', '-'].map((sign) => rows.filter((r) => r[0] === sign).length)
      if (added! + removed! === 0) expect([m.words.size, m.notes.size, m.whole]).toEqual([0, 0, false])
      else expect(m.whole || m.words.size + m.notes.size > 0, JSON.stringify(rows)).toBe(true)
      // every added line lies in a marked part or is named; every run of removed lines is next to a mark
      if (m.whole) continue
      let line = 0
      for (const r of rows) {
        if (r[0] !== '-') line += 1
        if (r[0] !== '+') continue
        const spot = s.find((x) => x.from <= line && line <= x.to)
        // what the view does not show is named, or it came with a part that is marked
        const said = m.words.size > 0 || [...m.notes.values()].flat().some((n) => n.text.includes('shows nothing'))
        expect(spot ? m.words.has(spot.from) : said, JSON.stringify([rows, line])).toBe(true)
      }
    }
  })
})
