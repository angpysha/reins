import { describe, expect, test } from 'vitest'
import { pieces, readPatch } from './diff'
import hiddenSigns from './hidden-signs.json'

const patch = [
  'diff --git a/src/a.txt b/src/a.txt',
  'index 1..2 100644',
  '--- a/src/a.txt',
  '+++ b/src/a.txt',
  '@@ -1,3 +1,3 @@ module',
  ' one',
  '-two',
  '+TWO',
  ' three',
  '@@ -10 +10,2 @@',
  '--- not a header',
  '+++ not a header',
  '+last',
  '\\ No newline at end of file',
  '',
].join('\n')

describe('a patch', () => {
  test('every line has its number on its side', () => {
    const { hunks, facts } = readPatch(patch)
    expect(facts).toEqual([])
    expect(hunks.map((h) => h.title)).toEqual(['module', ''])
    expect(hunks[0]!.rows).toEqual([
      { sign: ' ', old: 1, now: 1, text: 'one' },
      { sign: '-', old: 2, now: null, text: 'two' },
      { sign: '+', old: null, now: 2, text: 'TWO' },
      { sign: ' ', old: 3, now: 3, text: 'three' },
    ])
    // lines that look like the header of a file are lines
    expect(hunks[1]!.rows).toEqual([
      { sign: '-', old: 10, now: null, text: '-- not a header' },
      { sign: '+', old: null, now: 10, text: '++ not a header' },
      { sign: '+', old: null, now: 11, text: 'last' },
      { sign: '\\', old: null, now: null, text: 'No newline at end of file' },
    ])
  })

  test('what a patch says without lines is said in words', () => {
    const facts = (...lines: string[]) => readPatch(['diff --git a/x b/x', ...lines, ''].join('\n')).facts
    expect(facts('new file mode 100644', 'index 0..1')).toEqual(['A new file.', 'It is empty, or only its mode changed.'])
    expect(facts('deleted file mode 100644', '--- a/x', '+++ /dev/null', '@@ -1 +0,0 @@', '-x')).toEqual(['The file was deleted.'])
    expect(facts('old mode 100644', 'new mode 100755')).toEqual(['Its mode changed from 100644 to 100755.', 'It is empty, or only its mode changed.'])
  })

  test('a file that became a link is shown whole: what went and what came', () => {
    const patch = ['diff --git a/x b/x', 'deleted file mode 100644', 'index 1..0', '--- a/x', '+++ /dev/null', '@@ -1 +0,0 @@', '-text', 'diff --git a/x b/x', 'new file mode 120000', 'index 0..2', '--- /dev/null', '+++ b/x', '@@ -0,0 +1 @@', '+other', '\\ No newline at end of file', ''].join('\n')
    const { hunks, facts } = readPatch(patch)
    expect(hunks.flatMap((h) => h.rows).map((r) => `${r.sign}${r.text}`)).toEqual(['-text', '+other', '\\No newline at end of file'])
    expect(facts).toEqual(['The file was replaced by another kind of file (mode 100644, now 120000).'])
  })

  test('line ends of Windows are shown only where they changed', () => {
    const rows = (...lines: string[]) => readPatch(['diff --git a/x b/x', '@@ -1,2 +1,2 @@', ...lines, ''].join('\n')).hunks[0]!.rows.map((r) => r.text)
    expect(rows(' a\r', '-b\r', '+c\r')).toEqual(['a', 'b', 'c'])
    expect(rows('-b', '+b\r')).toEqual(['b', 'b\r'])
  })

  test('a sign that cannot be seen is shown by its number', () => {
    expect(pieces('a\tb')).toEqual([{ text: 'a\tb', hidden: false }])
    expect(pieces('x\u202Ey\u0007')).toEqual([{ text: 'x', hidden: false }, { text: 'U+202E', hidden: true }, { text: 'y', hidden: false }, { text: 'U+0007', hidden: true }])
    expect(pieces('a\u200Bb\u00A0')).toEqual([{ text: 'a', hidden: false }, { text: 'U+200B', hidden: true }, { text: 'b', hidden: false }, { text: 'U+00A0', hidden: true }])
    expect(pieces('')).toEqual([])
  })

  // ProofTests.fs holds `Proof.visible`, which writes the signed text, against the same list. A sign that this Unicode does not
  // know yet is left out: both sides show every one of those.
  test('the page hides nothing that the signed text shows', () => {
    const inList = new Set(hiddenSigns.flatMap((r) => { const [from, upTo] = r.split('-').map((x) => parseInt(x, 16)) as [number, number]; return Array.from({ length: upTo - from + 1 }, (_, i) => from + i) }))
    const wrong: string[] = []
    for (let c = 0; c < 0x110000; c++) {
      const sign = String.fromCodePoint(c)
      if (/[\p{Cn}\p{Cs}]/u.test(sign) || sign === '\t') continue // a tab is drawn as one
      if (pieces(sign)[0]!.hidden !== inList.has(c)) wrong.push(c.toString(16))
    }
    expect(wrong.slice(0, 20)).toEqual([])
    expect(pieces('timeout,\u3164').at(-1)).toEqual({ text: 'U+3164', hidden: true })
    expect(pieces('\u{E0101}')).toEqual([{ text: 'U+E0101', hidden: true }])
  })
})
