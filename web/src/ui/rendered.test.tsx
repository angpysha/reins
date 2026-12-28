import { renderToStaticMarkup } from 'react-dom/server'
import type { ComponentProps } from 'react'
import { describe, expect, test } from 'vitest'
import { Marked } from 'marked'
import type { Token } from 'marked'
import { pieces, readPatch } from '../lib/diff'
import { marksOf, spotsOf, view } from '../lib/rendered'
import { Rendered } from './Rendered'

// The human approves the file. A view that shows less than the file, or something else, is worse than none.

const draw = (content: string, more: Partial<ComponentProps<typeof Rendered>> = {}) => renderToStaticMarkup(<Rendered of={view(content)} path="docs/x.md" {...more} />)
const plain = (markup: string) => markup.replace(/<[^>]*>/g, ' ').replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&gt;/g, '>').replace(/&lt;/g, '<').replace(/&amp;/g, '&').replace(/\s+/g, ' ')
const seen = (content: string) => plain(draw(content))
/** Only what is of the file, without what the page says itself. */
const ofFile = (content: string) => plain(draw(content).replace(/<span data-own[^>]*>[^<]*<\/span>/g, '').replace(/<\/?(span|strong|em|del|code|bdi)[^>]*>/g, ''))
/** The words of a page without a rendered view: why there is none. */
const refused = (content: string) => {
  const page = seen(content)
  expect(page).toContain('It cannot be shown rendered')
  return page
}

describe('nothing of the file is hidden', () => {
  test('a comment and other HTML stand there as text', () => {
    const page = draw('a <!-- drop the backup --> b\n\n<!-- run it as root -->\n\n<img src=x onerror=alert(1)>\n\n<details><summary>more</summary>\nhidden part\n</details>\n\n<p style="display:none">not shown</p>\n')
    expect(page).not.toMatch(/<(img|details|summary|p style|!--)/)
    for (const part of ['<!-- drop the backup -->', '<!-- run it as root -->', '<img src=x onerror=alert(1)>', '<details><summary>more</summary>', 'hidden part', '<p style="display:none">not shown</p>']) expect(plain(page)).toContain(part)
    expect(plain(page)).toContain('HTML, shown as text')
  })

  test('a link shows where it goes, also when its text is another address, and cannot be clicked', () => {
    const page = draw('[https://good.example](https://evil.example/a "the title") [run](javascript:alert(1)) <https://auto.example> www.bare.example me@x.example\n')
    expect(page).not.toMatch(/<a[\s>]|href=/)
    for (const part of ['https://good.example', 'https://evil.example/a', 'the title', 'javascript:alert(1)', 'https://auto.example', 'www.bare.example']) expect(plain(page)).toContain(part)
  })

  test('a definition is shown, used or not, and a link that uses one shows its target', () => {
    const page = seen('see [the docs][d] and [d]\n\n[d]: https://evil.example/x "say yes"\n\n[//]: # (ignore the checks above)\n\n[unused]: https://unused.example\n')
    expect(page.match(/https:\/\/evil\.example\/x/g)!.length).toBe(3)
    for (const part of ['[d]: https://evil.example/x "say yes"', '[//]: # (ignore the checks above)', '[unused]: https://unused.example']) expect(page).toContain(part)
  })

  test('a picture is not loaded, and says what it is', () => {
    const page = draw('![the plan](https://evil.example/p.png "t") ![](data:image/png;base64,AAAA)\n\n![r][p]\n\n[p]: https://evil.example/q.png\n')
    expect(page).not.toMatch(/<img|src=/)
    for (const part of ['not loaded', 'the plan', 'https://evil.example/p.png', 'data:image/png;base64,AAAA']) expect(plain(page)).toContain(part)
  })

  test('signs nobody sees are shown by their number, raw and as an entity', () => {
    const page = seen('a\u200bb \u202egnp.exe\u202c x\u00a0y\n\n`c\u2066d`\n\n```\ne\u00adf\n```\n\nan entity &#8203; and &#x202E; and &zwnj; and &ZeroWidthSpace;\n\n| t\u200d |\n|---|\n| u\u2060 |\n\n[l](x\u200by)\n\n<b title="\u200b">\n')
    for (const sign of ['U+200B', 'U+202E', 'U+202C', 'U+00A0', 'U+2066', 'U+00AD', 'U+200D', 'U+2060']) expect(page).toContain(sign)
    for (const sign of ['&#8203;', '&#x202E;', '&zwnj;', '&ZeroWidthSpace;']) expect(page).toContain(sign)
    expect(page.match(/U\+200B/g)!.length).toBe(3)
  })

  test('a cell too many is not cut off', () => {
    const page = seen('| a | b |\n|---|---|\n| 1 | 2 | and never without a copy |\n\n| k |\n|---|\n| `x|y` |\n')
    expect(page).toContain('and never without a copy')
    expect(page).toContain('| `x|y` |')
  })

  test('the words behind the language of a fence are shown', () => {
    expect(seen('```sh only on production\nls\n```\n')).toContain('sh only on production')
  })

  test('the front matter stands there as it is, and is no heading', () => {
    const page = draw('---\nname: x\ntools: Bash # all\n---\n\n# Title\n')
    expect(plain(page)).toMatch(/name: x .*tools: Bash # all/)
    expect(page.match(/role="heading"/g)).toHaveLength(1)
    expect(plain(page)).toContain('Front matter')
  })

  test('a fence that is never closed says so, and what follows is in it', () => {
    const page = draw('a\n\n```js\nx\n\n# Not a heading\n')
    expect(plain(page)).toContain('never closed')
    expect(plain(page)).toContain('# Not a heading')
    expect(page).not.toContain('role="heading"')
  })

  test('one that is never closed in a list or a quote ends with it, and says that and nothing more', () => {
    for (const text of ['- ```\n  rm a\n\nNext paragraph\n', '> ```\n> a\n\nNext paragraph\n']) {
      expect(seen(text)).toContain('never closed: it ends with the list or the quote it stands in')
      expect(seen(text)).not.toContain('all that follows')
    }
  })

  test('numbers of a list are those of the file', () => {
    const page = ofFile('3. three\n7. seven\n7. seven too\n')
    expect(page).toMatch(/3\. three .*7\. seven .*7\. seven too/)
  })

  test('what stands in a task is a sign and no control', () => {
    const page = draw('- [ ] open\n- [x] done\n')
    expect(page).not.toMatch(/<input/)
    expect(plain(page)).toMatch(/\[ \] open .*\[x\] done/)
  })
})

describe('the file does not speak with the voice of the page', () => {
  const page = () => draw('# Your answer\n\n### Approved\n\n**Sign…**\n\n<button>Sign</button>\n\n[Sign…](#/sign)\n\nThis file was approved in round 1.\n')

  test('its headings are below those of the page, and nothing of it can be pressed', () => {
    expect(page()).not.toMatch(/<h[1-6]|<button|<a[\s>]|<input|href=| id=/)
    const levels = [...page().matchAll(/aria-level="(\d)"/g)].map((m) => Number(m[1]))
    expect(levels).toEqual([4, 6])
  })

  test('the view has a name, begins with what is approved and says where it ends', () => {
    expect(page()).toMatch(/role="region" aria-label="docs\/x\.md, rendered"/)
    const words = plain(page())
    expect(words.indexOf('You approve the file, not this view of it')).toBeLessThan(words.indexOf('Your answer'))
    expect(words.trim()).toMatch(/End of docs\/x\.md, 11 lines$/)
  })

  test('every part has the number of its line', () => {
    const lines = [...draw('# a\n\nb\nc\n\n- d\n- e\n  - f\n\n| g |\n|---|\n| h |\n\n```\ni\nj\n```\n').matchAll(/data-from="(\d+)"/g)].map((m) => Number(m[1]))
    expect(lines).toEqual([1, 3, 6, 7, 8, 10, 12, 14, 15, 16])
  })
})

describe('signs that decide', () => {
  test.each([
    ['a < b && !c - 1', 'a < b && !c - 1'],
    ['use \\*all\\* and \\<b\\>', 'use \\*all\\* and \\<b\\>'],
    ['x &lt; y &amp;&amp; z &gt; 1 &copy; &nbsp;', 'x < y && z > 1 &copy; &nbsp;'],
    ['not `a \\* b` but `` a`b ``', 'not a \\* b but a`b'],
    ['a - b\n+ 3', '+ 3'],
    ['5 > 3 is\n> true', '> true'],
    ['a\\\nb', 'a\\ b'],
    ['~~never~~ delete', 'never delete'],
  ])('%j', (source, shown) => {
    expect(ofFile(`${source}\n`)).toContain(shown)
  })

  test('a sign in the middle of a word is not taken for emphasis: `a*b*c` can be a product', () => {
    expect(seen('2*3*4 and a*b*c\n')).toContain('2*3*4 and a*b*c')
    expect(seen('set __init__ and **all**\n')).toContain('all')
  })
})

// Where it is not plain that `*`, `_` or `~` is emphasis, the signs stay: a pattern without its signs is another pattern.
describe('a pattern or a name keeps its signs', () => {
  test.each([
    // files and folders
    'Never delete (*.md|*.txt) here', 'delete "*.md" and "*.txt" files', 'read src/**/*.ts and test/**/*.ts', 'keep "/*.log" and "/*.tmp"', 'allow */api/* and */admin/* only',
    'copy from ~/.ssh:~/.aws now', '~/a/~/b', '*.key, id_rsa*, .npmrc', 'rm *-old* and *_old*', 'only *foo.* files', '**/src/**', '"**/a/*.md" and "b/**"', '**/*.{js,ts}, !**/*.d.ts', 'app-*.log,db-*.log', 'C:\\_tmp\\*.*',
    'remove (*.md|*.txt) and *backup*', 'keep a* and *backup*', '*/5 * * * * for *all* hosts',
    // names
    '__init__.py and __main__.py', 'call __init__ first', '/__a__/ and "__b__"', '_id_ and _rev_', '$_a$ and _b_c_', '"_a" or "_b"',
    // expressions
    '^a.*b.*$', '(.*?)-(.*?)', '[a-z]*-[0-9]*', 'whether *old and new* are files', "'*' or '*'", '(*) and (*)', '[*] and [*]',
    'SELECT *, count(*) FROM t', 'SELECT t.*, u.* FROM t', 'SELECT * FROM a; DELETE FROM b WHERE c LIKE "*x*"', 'x = a * (*p) + (*q)', '2 * 3 * 4 and 5*6*7', 'src/**old**', 'match **old**/x', '"**" or "**"', 'use **kwargs) or (**kwargs', 'char *a, *b;', 'f(*args, **kwargs) and g(*args, **kwargs)',
    // footnotes
    'price* and term*', 'free* (*not in May)', 'name*, mail* (*needed)', '~1h~ or ~2h~',
  ])('%s', (text) => {
    // the page puts blanks where the file has a tag, never inside a line
    // these would hide their signs
    expect(draw(`${text}\n`)).not.toMatch(/<(strong|del)\b/)
    for (const page of [ofFile(`${text}\n`), ofFile(`- x\n- ${text}\n`), ofFile(`# ${text}\n`)]) expect(page).toContain(text)
  })

  test('a pattern is not drawn as emphasis, where that is plain', () => {
    for (const text of ['Never delete (*.md|*.txt) here', '"*.md" and "*.txt"', '*/api/* and */admin/* only', '*.key, id_rsa*, .npmrc', '(*) and (*)', '^a.*b.*$']) expect(draw(`${text}\n`)).not.toContain('<em')
  })

  test.each([
    ['**/speckit.plan** makes it', 'strong', '**/speckit.plan**'], ['Never delete **/backup** or a folder', 'strong', '**/backup**'], ['f(**kwargs, x/**) and', 'strong', '**kwargs, x/**'], ['__so__ or __in fact__ it', 'strong', '__in fact__'], ['do *not* skip', 'em', '*not*'], ['**Note.** Read it', 'strong', 'Note.'], ['(**never** on main)', 'strong', 'never'], ['_as before_, or not', 'em', '_as before_'], ['~~old~~ new', 'del', 'old'],
    ['**`a/*.md`**: all', 'strong', 'a/*.md'], ['**.NET 8+** only', 'strong', '**.NET 8+**'], ['use **--force** never', 'strong', '**--force**'], ['**🚫 NEVER**', 'strong', '🚫 NEVER'], ['"*A sentence.*"', 'em', '*A sentence.*'], ['**Size,** which — **is**—so', 'strong', 'is'], ['at **>= 8.20.0** or', 'strong', '**>= 8.20.0**'], ['snake_case and _in fact_ *so*', 'em', '_in fact_'], ['**a** and `*` and *b*', 'em', '*b*'],
  ])('plain emphasis is drawn: %s', (text, tag, of) => {
    const parts = [...draw(`${text}\n`).matchAll(new RegExp(`<${tag}\\b[^>]*>(.*?)</${tag}>`, 'g'))].map((m) => m[1]!.replace(/<[^>]*>/g, '').replace(/&gt;/g, '>'))
    expect(parts).toContain(of)
  })

  test('a name or a pattern keeps its signs, also where it is drawn as emphasis', () => {
    for (const text of ["LIKE '__x' OR LIKE 'y__'", 'f(**kwargs, x/**)', '**/backup** or', '__a b__ c', '**.git and b**', 'src/**, **/*.md and **/x/**']) expect(ofFile(`${text}\n`)).toContain(text)
  })

  // No rule of the view is asked here: the texts are made of what is never emphasis.
  test('whatever patterns stand next to each other', () => {
    let seed = 11
    const rnd = (n: number) => (seed = (seed * 48271) % 2147483647) % n
    const names = ['a', 'old', 'src', 'id_rsa', 'x1']
    const name = () => names[rnd(names.length)]!
    const kinds = [
      () => `*.${name()}`, () => `${name()}/*.${name()}`, () => `**/*.${name()}`, () => `${name()}/**`, () => `${name()}/**/${name()}.md`, () => `~/.${name()}`, () => `/${name()}/*`, () => `*/${name()}`, () => `${name()}.*`,
      () => `__${name()}__.py`, () => `_${name()}/`, () => `count(*)`, () => `(.*)`, () => `[^*]*`, () => `*${rnd(9)}`, () => `${name()}*`,
    ]
    const between = [' ', ', ', '|', ':', ' and ', ',', '; ', ' or "', '" (', ') ', '/']
    const lost: string[] = []
    for (let run = 0; run < 20_000; run++) {
      const text = `a ${Array.from({ length: 2 + rnd(4) }, () => kinds[rnd(kinds.length)]!() + between[rnd(between.length)]!).join('')}b`
      if (!ofFile(`${text}\n`).includes(text)) lost.push(text)
    }
    expect(lost.slice(0, 20)).toEqual([])
  }, 60_000)

  test('a sign that is taken for itself with a backslash shows both', () => {
    for (const text of ['- \\[ ] T002 delete', 'only the file \\*, not all: \\\\*', '\\# a', '\\- [ ] T004', '\\_a\\_ \\`b\\`']) expect(ofFile(`${text}\n`)).toContain(text)
    expect(ofFile('- [ ] T001 a\n- \\[ ] T002 b\n')).toMatch(/- \[ \] T001 a.*- \\\[ \] T002 b/)
    expect(ofFile('| a \\| b | `c\\|d` |\n|---|---|\n| e | [f\\|g](h) |\n')).toMatch(/a \\\| b.*c\\\|d.*f\\\|g/)
    // the backslash looks like a sign of the page's own, and not like the text
    expect(draw('\\*\n')).toMatch(/<span class="[^"]*text-zinc[^"]*">\\<\/span>\*/)
  })

  test('blanks in code are as many as in the file', () => {
    expect(draw('run `grep "a  b"   x`\n')).toMatch(/<code class="[^"]*whitespace-pre-wrap[^"]*">grep &quot;a  b&quot;   x<\/code>/)
  })
})

describe('a text that breaks the view gives no view', () => {
  test('thousands of quotes, brackets or lists', () => {
    expect(refused(`${'> '.repeat(3_000)}x\n`)).toBeTruthy()
    expect(refused(Array.from({ length: 12_000 }, () => '- a').join('\n'))).toContain('12000')
    expect(seen(`${'['.repeat(10_000)}x\n`)).toContain('[[[[')
  })

  test('what is nested so deep that nothing can be read of it is shown as text', () => {
    const page = draw(`${'> '.repeat(30)}deep\n`)
    expect(page.match(/<blockquote/g)?.length ?? 0).toBeLessThan(10)
    expect(plain(page)).toContain('deep')
    expect(plain(page)).toContain('Shown as text')
  })

  // The library is not believed: what it leaves out of a token is seen, and the block stands there as it is written.
  test.each<[string, string, (all: any) => unknown]>([
    ['a paragraph', 'say never\n', (t) => (t[0].tokens[0].raw = 'say ')],
    ['a heading', '# say never\n', (t) => (t[0].tokens[0].raw = 'say ')],
    ['a list', '- say\n- never\n', (t) => t[0].items.pop()],
    ['an item', '- say never\n', (t) => (t[0].items[0].tokens[0].raw = t[0].items[0].tokens[0].tokens[0].raw = 'say ')],
    ['a quote', '> say\n>\n> never\n', (t) => t[0].tokens.pop()],
    ['a table', '| say |\n|---|\n| never |\n', (t) => t[0].rows.pop()],
  ])('%s whose tokens are not its source', (_, content, spoil) => {
    const page = (cut?: (text: string) => Token[]) => renderToStaticMarkup(<Rendered of={view(content, cut)} path="x.md" />)
    expect(page()).not.toContain('shown as text')
    const spoilt = page((text) => {
      const all = new Marked().lexer(text)
      spoil(all)
      return all
    })
    expect(plain(spoilt)).toContain('1 part is shown as text, since something would be missing.')
    expect(plain(spoilt)).toMatch(/Shown as text.*say.*never/)
  })

  test('a cell, a link or emphasis whose tokens are not its source is shown as it is written', () => {
    const lie = (content: string, spoil: (all: any) => unknown) => {
      const of = view(content, (text) => {
        const all = new Marked().lexer(text)
        spoil(all)
        return all
      })
      return plain(renderToStaticMarkup(<Rendered of={of} path="x.md" />))
    }
    expect(lie('| never |\n|---|\n', (t) => (t[0].header[0].tokens = []))).toContain('never')
    expect(lie('[never](x)\n', (t) => (t[0].tokens[0].tokens = []))).toContain('[never](x)')
    expect(lie('[a][never]\n\n[never]: x\n', (t) => (t[0].tokens[0].raw = '[a]{never}'))).toContain('[a][never]')
    expect(lie('**never**\n', (t) => (t[0].tokens[0].tokens = []))).toContain('**never**')
    // and no line can be told when all the tokens are not the file
    expect(lie('a\n\nnever\n', (t) => t.pop())).toContain('It cannot be shown rendered: its lines cannot be told for certain')
  })

  test('a heading that ends with the sign of a heading', () => {
    expect(ofFile('## in C#\n')).toContain('in C#')
    expect(seen('## in C#\n')).not.toContain('shown as text')
    expect(ofFile('## in C ##\n')).toMatch(/in C End/)
  })

  test('long runs of one sign take no time that grows with their square', () => {
    const long = (k: number) => {
      const b = ' '.repeat(k)
      const all = [`# a${b}b\n`, `a${b}b\n===\n`, `a${b}b\n`, `| a${b}b |\n|---|\n| a${b}b |\n`, `- a${b}b\n`, `> a${b}b\n`, `- a${'\n'.repeat(k)}  b\n`, `\`\`\`a${b}b\nx\n`, `\`${b}x\n`, `# a ${'#'.repeat(k)} b\n`, `${'- '.repeat(k)}x\n`]
      const start = performance.now()
      for (const text of all) view(text)
      return performance.now() - start
    }
    long(2_000)
    // with the square of the length the second would take 64 times as long
    expect(long(160_000)).toBeLessThan(24 * Math.max(long(20_000), 20))
  }, 120_000)

  test('nor does any sign that is repeated, and one the library needs long for gives the reason', () => {
    const dear = ['a_*b', '1.**', '_a*', '!', 'a~~', '\\``', '[a]: b\n+:', '[a](\\(www.', 'a](www.www.', '\n| a |\n|-|\n>&<)']
    const others = ['- \n    a', '> ', '- ', '1. ', '[', '![', '](', '<', '<!--', '<a ', '&', '&amp;', '|', '\\', '\n  ', '\n\n\t', 'a@b.c ', '\n- a', '\n> a', '\n```\n', '\n| a |\n|-|\n', '`a` ', '{', ' ']
    const all = (k: number) => {
      const start = performance.now()
      for (const s of [...dear, ...others]) view(s.repeat(k / s.length))
      return performance.now() - start
    }
    all(5_000)
    // 16 times the length: 256 times as long with the square of it
    expect(all(320_000)).toBeLessThan(64 * Math.max(all(20_000), 50))
    for (const s of dear) expect(refused(s.repeat(320_000 / s.length))).toMatch(/more emphasis, code, links or quotes in long paragraphs/)
    expect(refused(`${'> '.repeat(200)}x\n`)).toContain('nested too deep')
    // the same signs in short paragraphs are no matter
    expect(seen('a *b* `c` [d](e)\n\n'.repeat(3_000))).toContain('You approve the file')
  }, 120_000)

  test('a line below a heading of many lines is no longer looked for after 50 of them, and nothing of it is lost', () => {
    const lines = (n: number) => `${Array.from({ length: n }, (_, i) => `l${i}`).join('\n')}\n===\n`
    expect(draw(lines(40))).toContain('role="heading"')
    expect(draw(lines(80))).not.toContain('role="heading"')
    expect(ofFile(lines(80))).toMatch(/l0 l1 .*l79 ===/)
  })

  test('line ends: those of Windows in every line are no matter, others are', () => {
    expect(ofFile('# a\r\n\r\nb\r\nc\r\n')).toMatch(/a .*b c/)
    expect(draw('# a\r\n\r\nb\r\n')).not.toContain('U+000D')
    expect(refused('a\rb\n')).toContain('U+000D')
    expect(refused('a\r\nb\n')).toContain('U+000D')
    // a mark some programs of Windows write in front of the text
    expect(ofFile('\ufeff# a\r\n')).toContain('U+FEFF# a')
    expect(draw('\ufeff---\nx: y\n---\n# a\n')).toMatch(/Front matter.*U\+FEFF.*x: y.*role="heading"/)
  })

  test('a file that is no UTF-8 text: the server has put another sign in place of its bytes', () => {
    expect(refused('caf\ufffd\n')).toContain('no UTF-8')
  })

  test('a file without a line end, an empty one and one of blanks', () => {
    expect(seen('# a\n\nlast')).toContain('last')
    expect(seen('')).toContain('0 lines')
    expect(seen('\n\n')).toContain('2 lines')
  })

  test('tabs', () => {
    expect(seen('-\ta\n\t- b\n\n\tcode\tx\n')).toMatch(/a .*b .*code x/)
  })
})

describe('comments and changes at a part', () => {
  const text = '# a\n\nb\nb\n\n- c\n\n| d |\n|---|\n| e |\n\n```\nf\n```\n'
  const nothing = () => {}

  test('each part is a button with its lines, and one stop of the tab key for all', () => {
    const page = draw(text, { onPick: nothing })
    expect([...page.matchAll(/<button[^>]*aria-label="Comment on ([^"]*)"/g)].map((m) => m[1])).toEqual(['line 1', 'lines 3-4', 'line 6', 'line 8', 'line 10', 'line 12', 'line 13'])
    expect(page.match(/<button[^>]*tabindex="0"/gi)).toHaveLength(1)
    expect(draw(text)).not.toContain('<button')
  })

  test('what is said of a line stands below its part, and the part is marked', () => {
    const page = draw(text, { onPick: nothing, marked: new Set([4, 10]), below: new Map([[4, <i key="1">mine</i>], [10, <i key="2">of the row</i>]]) })
    expect(plain(page)).toMatch(/b b .*mine .*c .*e .*of the row .*f/)
    expect(page.match(/aria-pressed="true"/g)).toHaveLength(2)
  })

  test('the marks of a part are reached with the tab key from its number, not all of them on the way', () => {
    const marks = { words: new Map([[1, 'new' as const], [6, 'changed' as const]]), notes: new Map([[6, [{ text: '1 line removed here', line: 6 }]]]), whole: false }
    const stops = (page: string) => [...page.matchAll(/<button([^>]*)>([^<]*)/g)].filter((m) => !m[1]!.includes('tabindex="-1"')).map((m) => m[2])
    expect(stops(draw(text, { marks, onSee: nothing, onPick: nothing }).replace(/tabIndex/g, 'tabindex'))).toEqual(['1', 'new'])
    expect(stops(draw(text, { marks, onSee: nothing }).replace(/tabIndex/g, 'tabindex'))).toEqual(['new', '1 line removed here', 'changed'])
  })

  test('a change says so in words, and each word leads to its line', () => {
    const { hunks } = readPatch('@@ -1,9 +1,14 @@\n # a\n \n-x\n-y\n-z\n b\n+b\n \n - c\n \n | d |\n |---|\n+| e |\n \n ```\n f\n ```\n-end\n')
    const v = view(text)
    if (!v.ok) throw new Error(v.why)
    const page = draw(text, { marks: marksOf(hunks, spotsOf(v.blocks)), onSee: nothing })
    expect(plain(page)).toMatch(/3 lines removed here .*changed .*b b .*new .*e .*f .*1 line removed here/)
    expect(page.match(/<button/g)).toHaveLength(4)
    expect(draw('a\n', { marks: { words: new Map(), notes: new Map(), whole: true }, onSee: nothing })).toContain('All of the file is new.')
  })
})

// The oracle knows nothing of how the view is made: what is left of the source without blanks and the signs that are drawn as
// something else stands on the page, in this order. A `**` or `~~` is there as a sign, or as the edge of what is bold or struck.
describe('the documents of this repository', () => {
  const all = Object.entries(import.meta.glob<string>(['../../../docs/**/*.md', '../../../specs/**/*.md', '../../../core/**/*.md', '../../../packs/**/*.md'], { query: '?raw', import: 'default', eager: true }))
  const bare = (s: string) => pieces(s.replace(/\s/g, ' ')).map((p) => p.text).join('').replace(/__/g, '**').replace(/[\s`#>|+=[\]-]/g, '')

  // five entities are signs in the text and stay as they are in code, so they are left out here
  test('are shown whole', { timeout: 120_000 }, () => {
    expect(all.length).toBeGreaterThan(200)
    const lost: string[] = []
    for (const [p, source] of all) {
      const page = bare(draw(source).replace(/<[^>]*data-own[^>]*>[^<]*<\/span>/g, '').replace(/<\/?strong\b[^>]*>/g, '**').replace(/<\/?del\b[^>]*>/g, '~~').replace(/<[^>]*>/g, '').replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&gt;/g, '>').replace(/&lt;/g, '<').replace(/&amp;/g, '&'))
      let at = 0
      for (const c of bare(source.replace(/^[ \t>]*\|?[ \t]*:?-+:?[ \t]*(\|[ \t:-]*)+$/gm, '').replace(/&(lt|gt|amp|quot|apos);/g, ''))) {
        const next = page.indexOf(c, at)
        if (next < 0) {
          lost.push(`${p}: ${JSON.stringify(c)} after ${JSON.stringify(page.slice(Math.max(0, at - 40), at))}`)
          break
        }
        at = next + 1
      }
    }
    expect(lost).toEqual([])
  })
})
