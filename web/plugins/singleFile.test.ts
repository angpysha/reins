import { beforeAll, expect, test } from 'vitest'
import { build } from 'vite'
import { shiftTimes } from './fixtureApi'
import { DATA_BLOCK, escapeScript, inlineAssets, licenceNote, pageProblems } from './singleFile'

// The rules `reins` relies on, checked on a fresh build of the real page.

declare const process: { env: Record<string, string | undefined> }

let files: string[] = []
let html = ''

beforeAll(async () => {
  // vitest sets NODE_ENV to test; the page must be the production one.
  const before = process.env.NODE_ENV
  process.env.NODE_ENV = 'production'
  try {
    const result = await build({ logLevel: 'silent', build: { write: false } })
    const outputs = (Array.isArray(result) ? result : [result]).flatMap((r) => ('output' in r ? r.output : []))
    files = outputs.map((o) => o.fileName)
    const page = outputs.find((o) => o.fileName === 'index.html')
    html = page?.type === 'asset' ? String(page.source) : ''
  } finally {
    process.env.NODE_ENV = before
  }
}, 60_000)

test('the build is one file', () => expect(files).toEqual(['index.html']))

test('the data block is there exactly once', () => {
  expect(DATA_BLOCK).toBe('<script id="reins-data" type="application/json">null</script>')
  expect(html.split(DATA_BLOCK)).toHaveLength(2)
})

test('nothing is loaded from outside the page', () => {
  expect(pageProblems(html)).toEqual([])
  expect(html).toMatch(/<meta http-equiv="Content-Security-Policy" content="default-src 'none';/)
  expect(html).not.toMatch(/<(?:link|script)\b[^>]*(?:href|src)="(?!data:)/)
})

test('the page holds no fixture data', () => {
  expect(html).not.toContain('shop-api')
  expect(html).not.toContain('/Users/')
})

test('filling the block gives back the data', () => {
  const data = { hub: { x: '</script><script>&' }, reports: {} }
  const text = JSON.stringify(data).replace(/</g, '\\u003c').replace(/>/g, '\\u003e').replace(/&/g, '\\u0026')
  const page = html.replace(DATA_BLOCK, () => DATA_BLOCK.replace('null', () => text))
  const block = /<script id="reins-data" type="application\/json">([\s\S]*?)<\/script>/.exec(page)?.[1] ?? ''
  expect(JSON.parse(block)).toEqual(data)
})

test('inlining keeps code that looks like a replacement pattern or a closing tag', () => {
  const page = '<meta charset="UTF-8" /><link rel="stylesheet" crossorigin href="/a.css"><script type="module" crossorigin src="/a.js"></script>'
  const out = inlineAssets(page, (f) => (f === 'a.js' ? 'x="$&$1</script><!--"' : 'a{}'))
  expect(out).toContain('<script type="module">x="$&$1\\x3C/script>\\x3C!--"</script>')
  expect(out).toContain('<style>a{}</style>')
  expect(escapeScript('a<b')).toBe('a<b')
})

test('a page that breaks a rule is reported', () => {
  const ok = `<script type="module">1</script>${DATA_BLOCK}`
  expect(pageProblems(ok)).toEqual([])
  expect(pageProblems(ok + DATA_BLOCK)).not.toEqual([])
  expect(pageProblems('<script>1</script>')).not.toEqual([])
  expect(pageProblems(`${ok}<img src="https://example.com/a.png">`)).not.toEqual([])
  expect(pageProblems(`${ok}<style>@import "x.css";a{background:url(/b.png)}</style>`)).toHaveLength(2)
})

test('the dev server moves the fixture times to now', () => {
  const to = Date.parse('2027-01-01T00:00:00Z')
  expect(shiftTimes('["2026-12-22T14:00:00Z","2026-12-22T13:00:00Z","x"]', '2026-12-22T14:00:00Z', to)).toBe('["2027-01-01T00:00:00Z","2026-12-31T23:00:00Z","x"]')
  expect(shiftTimes('{"day":"2026-12-22","x":"2026-12-22"}', '2026-12-22T14:00:00Z', to)).toBe('{"day":"2027-01-01","x":"2026-12-22"}')
})

test('the licence of each package in the page goes with it', () => {
  const notes = /<!-- Licences[\s\S]*?-->/.exec(html)?.[0] ?? ''
  expect(notes).toMatch(/marked/)
  expect(notes).toContain('react-dom')
  for (const owner of ['MarkedJS', 'Meta Platforms', 'John Gruber']) expect(notes).toContain(owner)
  expect(notes.match(/Permission is hereby granted/g)).toHaveLength(2)
})

test('no licence ends the comment it stands in', () => {
  const note = licenceNote(new Map([['/x/node_modules/a', 'free --> <script>x</script>\n-----']]))
  expect(note.match(/--/g)).toHaveLength(2)
  expect(note).toContain('\n- - - - -')
  expect(note.trim().endsWith('-->')).toBe(true)
})
