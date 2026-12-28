import { Fragment, createContext, useContext, useEffect, useMemo, useRef, useState } from 'react'
import type { KeyboardEvent, MouseEvent, PointerEvent, ReactNode } from 'react'
import { spotsOf } from '../lib/rendered'
import type { Block, Inline, Marks, Note, Spot, View, Written } from '../lib/rendered'
import { nameOf, spanOf } from '../lib/lines'
import { plural } from '../lib/time'
import { Plain, card, focusRing, muted, wrap } from './kit'

// A Markdown file, rendered (spec 022 FR-036). All its text goes through `Plain`; no HTML is made of it, nothing is loaded, and
// nothing of it can be pressed. What the page itself says stands in `Own`.
//
// A part with lines of its own is a spot. The parts are drawn once; what is said at them comes through the context, so that a long
// file is not drawn again for each letter of a comment.

const mono = 'font-mono text-[0.85em]'
const box = 'my-2 min-w-0 rounded-md border border-zinc-200 dark:border-zinc-700'

const Own = ({ children, className = '' }: { children: ReactNode; className?: string }) => <span data-own="" className={`font-sans text-xs ${muted} ${className}`}>{children}</span>

/** A paragraph flows: its line ends are blanks. */
const oneLine = (text: string) => text.replace(/\n/g, ' ')

/** A sign that says something of the text beside it: it is shown, but not like the text. */
const Sign = ({ of }: { of: string }) => <span className={muted}>{of}</span>

function Words({ of }: { of: Inline[] }): ReactNode {
  return of.map((x, i) => {
    switch (x.kind) {
      case 'text':
      case 'raw': return <Plain key={i} text={oneLine(x.text)} />
      case 'escape': return <Fragment key={i}><Sign of="\" /><Plain text={x.text} /></Fragment>
      // as many blanks as in the file
      case 'code': return <code key={i} className={`rounded-sm bg-zinc-100 px-1 whitespace-pre-wrap dark:bg-zinc-800 ${mono}`}><Plain text={x.text} /></code>
      case 'html': return <code key={i} title="HTML, shown as text" className={`text-amber-800 dark:text-amber-300 ${mono}`}><Plain text={oneLine(x.text)} /></code>
      case 'picture': return <span key={i}><Own>picture, not loaded: </Own><code className={mono}><Plain text={oneLine(x.text)} /></code></span>
      case 'strong': return <strong key={i} className="font-semibold"><Sign of={x.mark} /><Words of={x.of} /><Sign of={x.mark} /></strong>
      case 'em': return <em key={i}><Sign of={x.mark} /><Words of={x.of} /><Sign of={x.mark} /></em>
      case 'del': return <del key={i}><Words of={x.of} /></del>
      case 'break': return <Fragment key={i}>{x.text !== '' && <Sign of={x.text} />}<br /></Fragment>
      case 'link': return (
        <span key={i}>
          <span className="underline decoration-dotted underline-offset-2"><Words of={x.of} /></span>
          <bdi className={`${mono} ${muted}`}>
            <Plain text={oneLine(x.after)} />
            {x.to !== '' && <><Own> goes to </Own><Plain text={x.to} /></>}
          </bdi>
        </span>
      )
    }
  })
}

interface Said {
  canPick: boolean
  /** The part the tab key stops at. */
  stop: number | null
  marked: Set<number>
  below: Map<number, ReactNode>
  marks: Marks | null
  onSee: ((line: number | null) => void) | undefined
}
const SaidContext = createContext<Said>({ canPick: false, stop: null, marked: new Set(), below: new Map(), marks: null, onSee: undefined })

/** Leads to its line in the change. */
const See = ({ note, className, onSee, tab = true }: { note: Note; className: string; onSee: Said['onSee']; tab?: boolean }) => (
  <button type="button" tabIndex={tab ? undefined : -1} data-own="" aria-label={`${note.text}: show it in the change`} onClick={() => onSee?.(note.line)} className={`rounded-sm font-sans text-xs font-medium underline-offset-2 hover:underline ${focusRing} ${className}`}>{note.text}</button>
)
const GONE = 'text-rose-700 dark:text-rose-300'
const CAME = 'text-emerald-800 dark:text-emerald-300'

/** What is said at a part. `at` stands in it, before its text: its number, at the left edge of the view however deep the part stands. */
function useSpot({ from, to }: Spot): { at: ReactNode; under: ReactNode; attrs: { 'data-from': number; 'data-to': number; className: string } } {
  const { canPick, stop, marked, below, marks, onSee } = useContext(SaidContext)
  const lines = Array.from({ length: to - from + 1 }, (_, i) => from + i)
  const isMarked = lines.some((n) => marked.has(n))
  const word = marks?.words.get(from)
  // from the number of a part the tab key goes to its marks, and not through those of all the others
  const tab = !canPick || from === stop
  const number = 'absolute left-0 w-10 pr-0.5 text-right font-mono text-xs leading-6 tabular-nums select-none'
  const at = (
    <>
      {marks?.notes.get(from)?.map((n, i) => <span key={i} className="block"><See note={n} className={GONE} onSee={onSee} tab={tab} /></span>)}
      {canPick ? (
        <button
          type="button" data-own="" data-line={from} data-to={to} aria-label={`Comment on ${nameOf(spanOf(from, to)).toLowerCase()}`} aria-pressed={isMarked} tabIndex={from === stop ? 0 : -1}
          className={`${number} cursor-pointer rounded-sm group-hover/spot:bg-indigo-600 group-hover/spot:text-white ${isMarked ? 'font-bold text-indigo-700 dark:text-indigo-300' : `font-normal ${muted}`} ${focusRing}`}
        >
          {from}
        </button>
      ) : <span data-own="" className={`${number} font-normal ${muted}`}>{from}</span>}
      {word && <span className="float-right ml-2"><See note={{ text: word, line: from }} className={CAME} onSee={onSee} tab={tab} /></span>}
    </>
  )
  const said = lines.flatMap((n) => (below.has(n) ? [<div key={n}>{below.get(n)}</div>] : []))
  return {
    at,
    under: said.length > 0 && <div data-under="" className="my-2 divide-y divide-zinc-200 rounded-md border border-l-3 border-zinc-200 border-l-indigo-500 bg-white font-sans text-sm font-normal dark:divide-zinc-800 dark:border-zinc-700 dark:border-l-indigo-500 dark:bg-zinc-900">{said}</div>,
    attrs: { 'data-from': from, 'data-to': to, className: `group/spot ${canPick ? 'cursor-pointer' : ''} ${word ? 'shadow-[-3px_0_0] shadow-emerald-600 dark:shadow-emerald-400' : ''} ${isMarked ? 'bg-indigo-50 dark:bg-indigo-400/10' : ''}` },
  }
}

function Part({ as: Tag = 'div', from, to = from, level, className, children }: { as?: 'div' | 'p'; from: number; to?: number; level?: number; className: string; children?: ReactNode }) {
  const { at, under, attrs } = useSpot({ from, to })
  return (
    <>
      <Tag {...attrs} {...(level !== undefined && { role: 'heading', 'aria-level': level })} className={`${className} ${attrs.className}`}>{at}{children}</Tag>
      {under}
    </>
  )
}

function Row({ from, cells, head = false }: { from: number; cells: Inline[][]; head?: boolean }) {
  const { at, under, attrs } = useSpot({ from, to: from })
  const Cell = head ? 'th' : 'td'
  return (
    <>
      <tr {...attrs}>{cells.map((c, i) => <Cell key={i} {...(head && { scope: 'col' })} className={`${cell} ${head ? 'font-semibold' : ''}`}>{i === 0 && at}<Words of={c} /></Cell>)}</tr>
      {under && <tr><td colSpan={cells.length}>{under}</td></tr>}
    </>
  )
}

const WHAT = {
  code: 'Code',
  front: 'Front matter',
  html: 'HTML, shown as text',
  definition: 'Where a link goes',
  text: 'Shown as text: rendered, something of it would be missing',
}

function Lines({ of: w }: { of: Written }) {
  const title = (
    <>
      <Own>{WHAT[w.what]}{w.title !== '' && ': '}</Own>
      {w.title !== '' && <code className={mono}><Plain text={w.title} /></code>}
      {w.unclosed !== '' && <Own className="font-semibold"> The block is never closed: {w.unclosed === 'file' ? 'all that follows in the file is in it' : 'it ends with the list or the quote it stands in'}.</Own>}
    </>
  )
  return (
    <div className={box}>
      <div className={`border-b border-zinc-200 dark:border-zinc-700 ${wrap}`}>{w.fence === null ? <p className="px-3 py-1">{title}</p> : <Part from={w.fence} className="px-3 py-1">{title}</Part>}</div>
      <div className={`py-1 font-mono text-xs ${wrap}`}>
        {w.lines.map((l, i) => <Part key={i} from={w.from + i} className="min-h-6 px-3 leading-6 whitespace-pre-wrap [tab-size:4]"><Plain text={l} /></Part>)}
      </div>
    </div>
  )
}

/** A click waits so long: the second one of a double click selects a word, and that opens no form. */
export const DOUBLE_CLICK_MS = 250

const HEADING = ['mt-5 text-lg', 'mt-5 text-base', 'mt-4 text-sm']

function One({ of: b }: { of: Block }): ReactNode {
  switch (b.kind) {
    case 'written': return <Lines of={b} />
    // below the headings of the page, and no heading of the page for a program that lists them
    case 'heading': return <Part from={b.from} to={b.to} level={Math.min(6, b.depth + 3)} className={`mb-2 leading-6 font-semibold ${HEADING[Math.min(b.depth, 3) - 1]}`}><Words of={b.of} /></Part>
    case 'paragraph': return <Part as="p" from={b.from} to={b.to} className="my-2 leading-6"><Words of={b.of} /></Part>
    case 'rule': return <Part from={b.from} className="my-2 min-h-6"><hr className="relative top-3 border-zinc-300 dark:border-zinc-700" /></Part>
    case 'quote': return <blockquote className="my-2 flex gap-2 border-l-3 border-zinc-300 pl-2 dark:border-zinc-600"><span className={`mt-2 leading-6 ${muted}`}>&gt;</span><div className="min-w-0 grow"><All of={b.of} /></div></blockquote>
    case 'list': return (
      <ul role="list" className="my-2">
        {b.items.map((i) => (
          <li key={i.from} className="flex gap-2">
            <span className={`shrink-0 leading-6 ${muted}`}>{i.marker}</span>
            <div className="min-w-0 grow [&>*:first-child]:mt-0 [&>p]:mb-1">{i.of.length > 0 ? <All of={i.of} /> : <Part as="p" from={i.from} className="min-h-6 leading-6" />}</div>
          </li>
        ))}
      </ul>
    )
    case 'table': return (
      <div {...(b.head.length > 3 && { role: 'region', 'aria-label': `Table in line ${b.from}`, tabIndex: 0 })} className={`my-2 overflow-x-auto ${focusRing}`}>
        <table className="border-collapse text-left">
          <thead><Row head from={b.from} cells={b.head} /></thead>
          <tbody>{b.rows.map((r) => <Row key={r.from} {...r} />)}</tbody>
        </table>
      </div>
    )
  }
}
const cell = `min-w-20 border border-zinc-200 px-2 py-1 align-top leading-6 dark:border-zinc-700 ${wrap}`

const All = ({ of }: { of: Block[] }): ReactNode => of.map((b, i) => <One key={i} of={b} />)

/** What stands there instead of a rendered view. */
export const NotRendered = ({ why }: { why: string }) => <p className={`px-4 py-2 text-sm ${wrap}`}>It cannot be shown rendered: <Plain text={why} />.</p>

interface Props {
  of: View
  path: string
  /** What stands there when it cannot be rendered. */
  instead?: ReactNode
  marks?: Marks | null
  onSee?: (line: number | null) => void
  marked?: Set<number>
  below?: Map<number, ReactNode>
  onPick?: ((pick: { from: number; upTo: number; more: boolean; removed: boolean }) => void) | undefined
}

const NONE: Block[] = []

export function Rendered({ of, path, instead, marks = null, onSee, marked = new Set(), below = new Map(), onPick }: Props) {
  const blocks = of.ok ? of.blocks : NONE
  const drawn = useMemo(() => <All of={blocks} />, [blocks])
  const first = useMemo(() => spotsOf(blocks)[0]?.from ?? null, [blocks])
  const [stop, setStop] = useState<number | null>(null)
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined)
  const pressed = useRef<{ at: [number, number]; from: Spot | null }>({ at: [0, 0], from: null })
  useEffect(() => () => clearTimeout(timer.current), [])
  if (!of.ok) return <><NotRendered why={of.why} />{instead}</>

  /** The part something happened in. What stands below a part is none. */
  const spotAt = (target: EventTarget, inNumber = false): Spot | null => {
    const e = target as Element
    const spot = e.closest('[data-under]') || (inNumber && !e.closest('[data-line]')) ? null : e.closest<HTMLElement>('[data-from]')
    return spot && { from: Number(spot.dataset.from), to: Number(spot.dataset.to) }
  }
  const pick = (a: Spot, b: Spot, more: boolean) => {
    clearTimeout(timer.current)
    setStop(b.from)
    onPick?.({ from: Math.min(a.from, b.from), upTo: Math.max(a.to, b.to), more, removed: false })
  }
  const onClick = (e: MouseEvent) => {
    const spot = spotAt(e.target)
    const button = (e.target as Element).closest('button')
    if (!spot || (button && button.dataset.line === undefined)) return
    clearTimeout(timer.current)
    if (e.shiftKey || button) return pick(spot, spot, e.shiftKey)
    // the second click of a double one selects a word, and so does a mouse that went on with its button down
    const [x, y] = pressed.current.at
    if (e.detail === 1 && Math.hypot(e.clientX - x, e.clientY - y) < 5) timer.current = setTimeout(() => pick(spot, spot, false), DOUBLE_CLICK_MS)
  }
  const onKeyDown = (e: KeyboardEvent<HTMLElement>) => {
    const spot = spotAt(e.target, true)
    if (!spot) return
    if (e.key === 'Enter' && e.shiftKey) {
      e.preventDefault()
      return pick(spot, spot, true)
    }
    const step = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0
    if (step === 0) return
    e.preventDefault()
    const all = [...e.currentTarget.querySelectorAll<HTMLButtonElement>('button[data-line]')]
    const next = all[all.indexOf((e.target as Element).closest<HTMLButtonElement>('button[data-line]')!) + step]
    if (!next) return
    setStop(Number(next.dataset.line))
    next.focus()
  }
  const handlers = onPick && {
    onClick,
    onKeyDown,
    onMouseDown: (e: MouseEvent) => {
      clearTimeout(timer.current)
      pressed.current = { at: [e.clientX, e.clientY], from: e.button === 0 && !e.shiftKey ? spotAt(e.target, true) : null }
      // with Shift, or over the numbers, the browser would select text
      if (spotAt(e.target) && (e.shiftKey || pressed.current.from)) e.preventDefault()
    },
    // the mouse went over the numbers with its button down
    onPointerUp: (e: PointerEvent) => {
      const { from } = pressed.current
      const upTo = e.pointerType === 'mouse' && from ? spotAt(e.target) : null
      if (from && upTo && from.from !== upTo.from) pick(from, upTo, false)
    },
  }
  const said: Said = { canPick: onPick !== undefined, stop: stop ?? first, marked, below, marks, onSee }
  return (
    <>
      <p className={`px-4 py-2 text-xs ${muted}`}>
        You approve the file, not this view of it.
        {of.asText > 0 && ` ${plural(of.asText, 'part is', 'parts are')} shown as text, since something would be missing.`}
        {marks?.whole && ' All of the file is new.'}
        {onPick && ' Click a part to comment on its lines. Shift and click for a range. With the keyboard: arrow keys and Enter.'}
      </p>
      <div {...handlers} role="region" aria-label={`${path}, rendered`} className={`relative mx-4 mb-3 min-w-0 py-1 pr-3 pl-13 text-sm ${card} ${wrap}`}>
        <SaidContext value={said}>{drawn}</SaidContext>
        {marks?.notes.get('end')?.map((n, i) => <p key={i}><See note={n} className={GONE} onSee={onSee} /></p>)}
      </div>
      <p className={`px-4 pb-3 text-xs ${muted} ${wrap}`}>End of <Plain text={path} />, {plural(of.lines, 'line')}</p>
    </>
  )
}
