// Markdown as blocks with their lines (spec 022 FR-036). The human approves the file, so nothing of it may be missing here
// without a word. The library only cuts the text. Each part comes with the source it was cut from, and is taken only when that
// source is explained to the last sign: what is shown, and the signs that are Markdown at exactly that place. What is not
// explained is shown as it is written.

import { Marked } from 'marked'
import type { Token, Tokens } from 'marked'
import type { Hunk } from './diff'
import { nameOf, spanOf } from './lines'
import { plural } from './time'

export type Inline =
  | { kind: 'text' | 'code' | 'html' | 'raw' | 'picture'; text: string }
  /** `text` stands for itself because of the backslash in front of it, which is shown too. */
  | { kind: 'escape'; text: string }
  /** `mark`: the sign around it, where it is shown too. */
  | { kind: 'strong' | 'em' | 'del'; mark: string; of: Inline[] }
  /** `after`: what is written behind the text. `to`: where it goes, when only a definition says so. */
  | { kind: 'link'; of: Inline[]; after: string; to: string }
  /** `text`: the backslash that makes it. */
  | { kind: 'break'; text: string }

/** Lines that are shown as they are written, from line `from` on. `fence`: the line that opens the block, with `title` behind it. */
export interface Written { kind: 'written'; what: 'code' | 'front' | 'html' | 'definition' | 'text'; fence: number | null; title: string; from: number; to: number; lines: string[]; /** A code block that is never closed ends with the file, or with the list or the quote it stands in. */ unclosed: '' | 'file' | 'part' }

export type Block =
  | Written
  | { kind: 'heading'; depth: number; from: number; to: number; of: Inline[] }
  | { kind: 'paragraph'; from: number; to: number; of: Inline[] }
  | { kind: 'rule'; from: number; to: number }
  | { kind: 'quote'; from: number; to: number; of: Block[] }
  | { kind: 'list'; from: number; to: number; items: { from: number; to: number; marker: string; of: Block[] }[] }
  | { kind: 'table'; from: number; to: number; head: Inline[][]; rows: { from: number; cells: Inline[][] }[] }

export type View = { ok: true; blocks: Block[]; lines: number; /** So many blocks are shown as text, since a rendered one would hide something. */ asText: number } | { ok: false; why: string }

export const isMarkdown = (path: string) => /\.(md|markdown)$/i.test(path)

/** More parts than a browser draws at once, and deeper than there is room for on a small screen. */
const MAX_PARTS = 10_000
const MAX_DEPTH = 8
const MAX_NESTED = 12
/** The library looks from each sign of emphasis to the end of its paragraph: that many steps are less than a second. */
const MAX_WORK = 20_000_000

const markdown = new Marked({ gfm: true })
markdown.use({
  tokenizer: {
    // At each line of a list the library looks for the line below a heading, up to the end of the paragraph. Such a line is looked for in
    // the next 50 lines only; `false` lets the library do it.
    lheading: (src) => (/^(?:[^\n]*\n){1,50}? {0,3}(?:=+|-+) *(?:\n|$)/.test(src) ? false : undefined),
  },
})
const breaks = (s: string) => s.split('\n').length - 1
// only blanks and tabs: another blank is a sign nobody sees, and must not get lost
const trim = (s: string) => cutEnd(s.slice(/^[ \t]*/.exec(s)![0].length), ' \t')
/** An expression for this would need a time that grows with the square of a long run. */
function cutEnd(s: string, signs: string): string {
  let end = s.length
  while (end > 0 && signs.includes(s[end - 1]!)) end -= 1
  return s.slice(0, end)
}
const tokensOf = (t: Token) => (t as { tokens?: Token[] }).tokens ?? []
const source = (ts: Token[]) => ts.map((t) => t.raw).join('')

/** The same lines but for the blanks around them. */
function sameLines(a: string, b: string): boolean {
  const [x, y] = [a, b].map((s) => cutEnd(s, ' \t\n').split('\n').map(trim)) as [string[], string[]]
  return x.length === y.length && x.every((l, i) => l === y[i])
}

// ---------------------------------------------------------------------------
// Inside a line
// ---------------------------------------------------------------------------

const ENTITIES: Record<string, string> = { lt: '<', gt: '>', amp: '&', quot: '"', apos: "'" }

// `*`, `_` and `~` stand in patterns of files, in names and in products too, where Markdown takes them for emphasis and they would
// be gone. So they are emphasis only where that is plain, by the signs around them and by the text between them; everywhere else
// they stay as they are written. `*old and new*` could still be either, so emphasis shows its signs too, but for what is no name
// and no pattern in all likelihood: `**` around a text that begins with no such sign and does not end with `/`, and `~~`.
const OPENS = /^$|[\s([{"'“‘„«‹—–]/
const CLOSES = /^(?:[—–]|['’]s(?![\p{L}\p{N}])|[)\]}"'”’»›—–,;:!?….*_~|]{0,3}(?:$|\s)|[)\]}"'”’»›—–,;:!?….*_~|]{3})/u
const STARTS = /^(?:[\p{L}\p{N}([{"'`*_~<]|[^\x00-\x7f]|!\[|[-+#$@%=.>][\p{L}\p{N}=-]|\/(?=[\p{L}\p{N}_].*[^/*]$))/su
const showsSigns = (mark: string, text: string) => mark.length === 1 || mark === '__' || (mark === '**' && /^[-+#$@%=./<>]|\/$/.test(text))
/** `" and "`: a quotation mark at the edge that belongs to no quotation inside. */
const TORN = /^["'`]\s|\s["'`]$|[([{|\\;=]$/

function isPlain(mark: string, text: string, before: string, after: string): boolean {
  // `~/a/~` is a folder, and `__init__` a name
  if (mark === '~' || (mark === '__' && /^\w+$/.test(text))) return false
  // `*.md`, `*/x`, `*-old`: with one sign a pattern, where `**.NET**` and `**--force**` are none
  if (mark.length === 1 && /^[-+#$@%=./]|\/$/.test(text)) return false
  return OPENS.test(before) && CLOSES.test(after) && STARTS.test(text) && !TORN.test(text)
}

/** The signs on both sides of token `i`. */
function around(ts: Token[], i: number): [string, string] {
  let after = ''
  for (let k = i + 1; k < ts.length && after.length < 3; k++) after += ts[k]!.raw.slice(0, 3)
  return [ts[i - 1]?.raw.at(-1) ?? '', after.slice(0, 3)]
}

/** `before` and `after`: the signs on both sides of the token. */
function inline(t: Token, before: string, after: string, depth: number): Inline {
  const { raw } = t
  const asWritten: Inline = { kind: 'raw', text: raw }
  if (depth > MAX_NESTED) return asWritten
  const inner = tokensOf(t)
  const text = source(inner)
  switch (t.type) {
    case 'text':
      // Any other entity is shown as it is written: it could be a sign nobody sees.
      return { kind: 'text', text: raw.replace(/&(lt|gt|amp|quot|apos);/g, (_, name: string) => ENTITIES[name]!) }
    case 'escape':
      return raw[0] === '\\' ? { kind: 'escape', text: raw.slice(1) } : asWritten
    case 'checkbox':
      return { kind: 'text', text: raw }
    case 'html':
      return { kind: 'html', text: raw }
    case 'image':
      return { kind: 'picture', text: raw }
    case 'br':
      return /^(?: {2,}|\\)\n[ \t]*$/.test(raw) ? { kind: 'break', text: raw[0] === '\\' ? raw[0] : '' } : asWritten
    case 'codespan': {
      const ticks = /^`+/.exec(raw)?.[0] ?? ''
      if (ticks === '' || raw.length < 2 * ticks.length || !raw.endsWith(ticks)) return asWritten
      const code = raw.slice(ticks.length, -ticks.length).replace(/\n/g, ' ')
      return { kind: 'code', text: /^ .*[^ ].* $/.test(code) ? code.slice(1, -1) : code }
    }
    case 'strong':
    case 'em':
    case 'del': {
      const mark = t.type === 'em' ? raw[0]! : /^(?:\*\*|__|~~?)/.exec(raw)![0]
      if (raw !== mark + text + mark || !isPlain(mark, text, before, after)) return asWritten
      return { kind: t.type as 'strong', mark: showsSigns(mark, text) ? mark : '', of: inlines(inner, depth + 1) }
    }
    case 'link': {
      // an address that stands there as it is
      if (raw === text || raw === `<${text}>`) return { kind: 'raw', text: raw }
      const rest = raw.startsWith(`[${text}]`) ? raw.slice(text.length + 2) : null
      if (rest === null) return asWritten
      // whatever stands behind the text is shown; a target that is not there comes from a definition
      return { kind: 'link', of: inlines(inner, depth + 1), after: rest, to: /^\([^]*\)$/.test(rest) ? '' : (t as Tokens.Link).href }
    }
  }
  return asWritten
}

const inlines = (ts: Token[], depth = 0): Inline[] => ts.map((t, i) => inline(t, ...around(ts, i), depth))

// ---------------------------------------------------------------------------
// Blocks
// ---------------------------------------------------------------------------

const written = (what: Written['what'], raw: string, from: number): Written => {
  const lines = cutEnd(raw, '\n').split('\n')
  return { kind: 'written', what, fence: null, title: '', from, to: from + lines.length - 1, lines, unclosed: '' }
}

/** The cells of a row as GitHub cuts them: a `\|` is no border, also inside a code span. */
function cellsOf(line: string): string[] {
  const cells = trim(line).split(/(?<!\\)\|/)
  if (cells.length > 1 && trim(cells[0]!) === '') cells.shift()
  if (cells.length > 1 && trim(cells.at(-1)!) === '') cells.pop()
  return cells.map(trim)
}

/** The library takes the backslash of a `\|` away. Every other `|` is a border, so each one in a cell had it. */
function withBackslash(of: Inline[]): Inline[] {
  return of.flatMap((x): Inline[] => {
    if ('of' in x) return [x.kind === 'link' ? { ...x, of: withBackslash(x.of), after: x.after.replaceAll('|', '\\|') } : { ...x, of: withBackslash(x.of) }]
    if (x.kind !== 'text') return [x.text.includes('|') ? { ...x, text: x.text.replaceAll('|', '\\|') } : x]
    return x.text.split('|').flatMap((text, i): Inline[] => [...(i === 0 ? [] : [{ kind: 'escape' as const, text: '|' }]), ...(text === '' ? [] : [{ kind: 'text' as const, text }])])
  })
}

function table(t: Tokens.Table, from: number): Block | null {
  const lines = cutEnd(t.raw, '\n').split('\n')
  if (lines.length !== t.rows.length + 2 || !/^[ \t|:-]+$/.test(lines[1]!)) return null
  const row = (line: string, cells: Tokens.TableCell[]): Inline[][] | null => {
    const own = cellsOf(line)
    // a cell too many is thrown away by every program that shows the table
    if (own.length > cells.length) return null
    return cells.map((c, i) => (source(c.tokens) === (own[i] ?? '').replace(/\\\|/g, '|') ? withBackslash(inlines(c.tokens)) : [{ kind: 'raw', text: own[i] ?? '' }]))
  }
  const head = row(lines[0]!, t.header)
  const rows = t.rows.map((r, i) => ({ from: from + 2 + i, cells: row(lines[i + 2]!, r) }))
  if (!head || rows.some((r) => r.cells === null)) return null
  return { kind: 'table', from, to: from + lines.length - 1, head, rows: rows as { from: number; cells: Inline[][] }[] }
}

/** What is left of a heading without its signs, or null. */
function headingText(raw: string): string | null {
  const open = /^ {0,3}#{1,6}(?=[ \t]|$)/.exec(raw)?.[0]
  if (open === undefined) {
    const last = raw.lastIndexOf('\n')
    return last > 0 && /^(=+|-+)$/.test(trim(raw.slice(last + 1))) ? raw.slice(0, last) : null
  }
  const text = trim(raw.slice(open.length))
  const closed = cutEnd(text, '#')
  return closed === '' || /[ \t]$/.test(closed.slice(-1)) ? closed : text
}

/** Null: its source is not explained by what would be shown. */
function block(t: Token, from: number, depth: number): Block | null {
  const raw = cutEnd(t.raw, ' \t\n')
  const to = from + breaks(raw)
  const inner = tokensOf(t)
  switch (t.type) {
    case 'text':
    case 'paragraph':
      return sameLines(raw, source(inner)) ? { kind: 'paragraph', from, to, of: inlines(inner) } : null
    case 'checkbox':
      return { kind: 'paragraph', from, to, of: [{ kind: 'text', text: raw }] }
    case 'heading': {
      const { depth: level } = t as Tokens.Heading
      const text = headingText(raw)
      return text !== null && sameLines(text, source(inner)) ? { kind: 'heading', depth: level, from, to, of: inlines(inner) } : null
    }
    case 'hr':
      return /^(\*{3,}|-{3,}|_{3,})$/.test(raw.replace(/[ \t]/g, '')) ? { kind: 'rule', from, to } : null
    case 'html':
      return written('html', t.raw, from)
    case 'def':
      return written('definition', t.raw, from)
    case 'code': {
      const open = /^ {0,3}(`{3,}|~{3,})([^\n]*)/.exec(t.raw)
      if (!open) return written('code', t.raw, from)
      const [, fence, title] = open as unknown as [string, string, string]
      const lines = raw.split('\n')
      const last = lines.length > 1 ? trim(lines.at(-1)!) : ''
      const isClosed = last.length >= fence.length && last === fence[0]!.repeat(last.length)
      const body = lines.slice(1, isClosed ? -1 : undefined)
      return { kind: 'written', what: 'code', fence: from, title: trim(title), from: from + 1, to, lines: body, unclosed: isClosed ? '' : depth === 0 ? 'file' : 'part' }
    }
    case 'table':
      return table(t as Tokens.Table, from)
    case 'blockquote': {
      const text = raw.split('\n').map((l) => l.replace(/^ {0,3}>/, '')).join('\n')
      const of = depth < MAX_DEPTH && sameLines(text, source(inner)) ? blocks(inner, from, depth + 1) : null
      return of && { kind: 'quote', from, to, of }
    }
    case 'list': {
      const { items } = t as Tokens.List
      if (depth >= MAX_DEPTH || !sameLines(raw, items.map((i) => i.raw).join(''))) return null
      let line = from
      const out: Extract<Block, { kind: 'list' }>['items'] = []
      for (const i of items) {
        const marker = /^[ \t]*([*+-]|\d{1,9}[.)])(?=[ \t\n]|$)/.exec(i.raw)
        if (!marker || !sameLines(i.raw.slice(marker[0].length), source(i.tokens))) return null
        const of = blocks(i.tokens, line, depth + 1)
        out.push({ from: line, to: line + breaks(cutEnd(i.raw, ' \t\n')), marker: marker[1]!, of })
        line += breaks(i.raw)
      }
      return { kind: 'list', from, to, items: out }
    }
  }
  return null
}

function blocks(ts: Token[], from: number, depth: number): Block[] {
  const out: Block[] = []
  let line = from
  let boxed: Token | null = null
  for (const t of ts) {
    // the box of a task stands before the text it belongs to
    if (t.type === 'checkbox') {
      boxed = t
      continue
    }
    const lead = /^\n*/.exec(t.raw)![0].length
    if (t.type !== 'space' || !/^[ \t\n]*$/.test(t.raw)) {
      const at = line + lead
      const next = block({ ...t, raw: t.raw.slice(lead) } as Token, at, depth) ?? written('text', t.raw.slice(lead), at)
      if (boxed && next.kind === 'paragraph') next.of.unshift({ kind: 'text', text: boxed.raw })
      else if (boxed) out.push(written('text', boxed.raw, at))
      boxed = null
      out.push(next)
    }
    line += breaks(t.raw)
  }
  if (boxed) out.push(written('text', boxed.raw, line))
  return out
}

/** The parts with a line of their own, and how many blocks are shown as text. */
function count(bs: Block[]): { parts: number; asText: number } {
  const sum = { parts: 0, asText: 0 }
  const add = (of: Block[]) => {
    for (const b of of) {
      if (b.kind === 'quote') add(b.of)
      else if (b.kind === 'list') for (const i of b.items) i.of.length > 0 ? add(i.of) : (sum.parts += 1)
      else sum.parts += b.kind === 'table' ? b.rows.length + 1 : b.kind === 'written' ? b.lines.length : 1
      if (b.kind === 'written' && b.what === 'text') sum.asText += 1
    }
  }
  add(bs)
  return sum
}

/** Why the library would need too long for a text, before it is asked. */
function tooMuch(text: string): string | null {
  let work = 0
  const count = (part: string, signs: RegExp) => part.match(signs)?.length ?? 0
  // what is behind a backquote, a bracket, an address or a quote takes less
  for (const part of text.split(/\n[ \t]*\n/)) work += part.length * (count(part, /\*+|_+|~+|!/g) + count(part, /`+|\[|www\.|:\/\/|@|^ {0,3}>/gm) / 20)
  if (work > MAX_WORK) return 'it has more emphasis, code, links or quotes in long paragraphs than can be told apart in a short time'
  return /^(?:[ \t]*(?:>|(?:[*+-]|\d{1,9}[.)])(?=[ \t]))){100}/m.test(text) ? 'it is nested too deep' : null
}

/** `cut`: what makes the tokens. Nothing is believed that it says of the source. */
export function view(content: string, cut = (text: string): Token[] => markdown.lexer(text)): View {
  if (content.includes('\ufffd')) return { ok: false, why: 'it is no UTF-8 text, or holds the sign that stands for a byte that is none (U+FFFD)' }
  // The line ends of Windows say something only where they are not the same in all lines, as in a change.
  const isWindows = !/(?:^|[^\r])\n|\r(?!\n)/.test(content)
  const text = isWindows ? content.replace(/\r\n/g, '\n') : content
  if (text.includes('\r')) return { ok: false, why: 'its line ends are not all the same, or it holds a U+000D by itself' }
  const why = tooMuch(text)
  if (why !== null) return { ok: false, why }
  const front = /^\ufeff?---[ \t]*\n(?:[^]*?\n)?---[ \t]*(?:\n|$)/.exec(text)?.[0] ?? ''
  const rest = text.slice(front.length)
  const end = 1 + breaks(front)
  try {
    const tokens = cut(rest)
    // Together they are the file, or no line could be trusted.
    if (source(tokens) !== rest) return { ok: false, why: 'its lines cannot be told for certain' }
    const out = [...(front === '' ? [] : [written('front', front, 1)]), ...blocks(tokens, end, 0)]
    const { parts, asText } = count(out)
    if (parts > MAX_PARTS) return { ok: false, why: `it has ${parts} parts; ${MAX_PARTS} are the limit` }
    return { ok: true, blocks: out, lines: text === '' ? 0 : breaks(text) + (text.endsWith('\n') ? 0 : 1), asText }
  } catch {
    // a text that is nested thousands of times ends the reading of it
    return { ok: false, why: 'it is nested too deep, or made in a way that cannot be read' }
  }
}

// ---------------------------------------------------------------------------
// Lines and changes
// ---------------------------------------------------------------------------

/** A part with lines of its own: what a comment can be about. */
export interface Spot { from: number; to: number }

export function spotsOf(bs: Block[]): Spot[] {
  return bs.flatMap((b): Spot[] => {
    switch (b.kind) {
      case 'quote': return spotsOf(b.of)
      case 'list': return b.items.flatMap((i) => (i.of.length > 0 ? spotsOf(i.of) : [{ from: i.from, to: i.from }]))
      case 'table': return [b.from, ...b.rows.map((r) => r.from)].map((n) => ({ from: n, to: n }))
      case 'written': return [...(b.fence === null ? [] : [b.fence]), ...b.lines.map((_, i) => b.from + i)].map((n) => ({ from: n, to: n }))
      default: return [{ from: b.from, to: b.to }]
    }
  })
}

export const linesIn = (spots: Spot[]) => new Set(spots.flatMap((s) => Array.from({ length: s.to - s.from + 1 }, (_, i) => s.from + i)))

/** `line`: where it is in the change; null when the file has no line there. */
export interface Note { text: string; line: number | null }

/** `words`: by the first line of a part. `notes`: what stands above it, or after the last one (`end`). `whole`: all of the file is new. */
export interface Marks { words: Map<number, 'new' | 'changed'>; notes: Map<number | 'end', Note[]>; whole: boolean }

/** What a change did, said at the parts of the rendered file. No line of the change is left without a word. */
export function marksOf(hunks: Hunk[], spots: Spot[]): Marks {
  const words: Marks['words'] = new Map()
  const notes: Marks['notes'] = new Map()
  const added = new Set<number>()
  const note = (at: number, text: string, line: number | null) => {
    const key = spots.find((s) => s.to >= at)?.from ?? 'end'
    notes.set(key, [...(notes.get(key) ?? []), { text, line }])
  }
  let removals = 0
  for (const { rows: all } of hunks) {
    const rows = all.filter((r) => r.sign !== '\\')
    const last = rows.filter((r) => r.now !== null).at(-1)?.now ?? null
    for (let i = 0; i < rows.length; i++) {
      if (rows[i]!.sign === ' ') continue
      const start = i
      while (i < rows.length && rows[i]!.sign !== ' ') i += 1
      const run = rows.slice(start, i)
      const now = run.flatMap((r) => r.now ?? [])
      const gone = run.length - now.length
      removals += gone
      if (now.length === 0) {
        const next = rows[i]?.now ?? null
        note(next ?? (last ?? 0) + 1, `${plural(gone, 'line')} removed here`, next ?? last)
        continue
      }
      for (const n of now) added.add(n)
      const hit = spots.filter((s) => s.from <= now.at(-1)! && now[0]! <= s.to)
      for (const s of hit) words.set(s.from, gone === 0 && words.get(s.from) !== 'changed' ? 'new' : 'changed')
      const became = `${plural(gone, 'line')} ${gone === 1 ? 'is' : 'are'} ${plural(now.length, 'line')} now`
      if (gone > now.length) note(now[0]!, `${became}${hit.length === 0 ? '; rendered it shows nothing' : ''}`, now[0]!)
      // The end of a code block, the line below the head of a table, blank lines. One that came together with a part that is marked
      // needs no word of its own.
      const inSpots = linesIn(hit)
      const blank = now.filter((n) => !inSpots.has(n) && (hit.length === 0 || (n === now[0] && run.some((r) => r.now === n && r.text.trim() !== ''))))
      if (blank.length > 0 && !(gone > now.length && hit.length === 0)) note(blank[0]!, `${nameOf(spanOf(blank[0]!, blank.at(-1)!))} changed; rendered it shows nothing`, blank[0]!)
    }
  }
  for (const s of spots) if (words.get(s.from) === 'new' && ![...linesIn([s])].every((n) => added.has(n))) words.set(s.from, 'changed')
  return removals === 0 && spots.length > 0 && spots.every((s) => words.get(s.from) === 'new') ? { words: new Map(), notes: new Map(), whole: true } : { words, notes, whole: false }
}
