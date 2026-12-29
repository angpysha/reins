import { useEffect, useRef, useState } from 'react'
import type { ButtonHTMLAttributes, ReactNode } from 'react'
import { copyText } from '../lib/copy'
import { pieces } from '../lib/diff'
import { formatRoute } from '../lib/route'
import type { Route } from '../lib/route'
import type { StatusView, Tone } from '../lib/status'
import { absoluteTime, clockTime, relativeTime } from '../lib/time'
import { useNow } from '../state/browser'
import { IconAlert, IconCheck, IconCopy, StatusGlyph } from './icons'

export const focusRing = 'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500'
export const muted = 'text-zinc-600 dark:text-zinc-400'
export const card = 'rounded-xl border border-zinc-200 bg-white shadow-sm dark:border-zinc-800 dark:bg-zinc-900'
/** Long names and paths break anywhere rather than widen the page. */
export const wrap = '[overflow-wrap:anywhere]'

const pillTone: Record<Tone, string> = {
  neutral: 'bg-zinc-100 text-zinc-700 ring-zinc-500/20 dark:bg-zinc-400/10 dark:text-zinc-300 dark:ring-zinc-400/30',
  info: 'bg-sky-50 text-sky-800 ring-sky-600/20 dark:bg-sky-400/10 dark:text-sky-300 dark:ring-sky-400/30',
  good: 'bg-emerald-50 text-emerald-800 ring-emerald-600/20 dark:bg-emerald-400/10 dark:text-emerald-300 dark:ring-emerald-400/30',
  warning: 'bg-amber-50 text-amber-900 ring-amber-600/30 dark:bg-amber-400/10 dark:text-amber-300 dark:ring-amber-400/30',
  critical: 'bg-rose-50 text-rose-800 ring-rose-600/20 dark:bg-rose-400/10 dark:text-rose-300 dark:ring-rose-400/30',
}

/** A box in a graph; its status stands in it as a word too. */
export const boxTone: Record<Tone, string> = {
  neutral: 'bg-zinc-50 border-zinc-300 dark:bg-zinc-800/60 dark:border-zinc-700',
  info: 'bg-sky-50 border-sky-300 dark:bg-sky-950 dark:border-sky-800',
  good: 'bg-emerald-50 border-emerald-300 dark:bg-emerald-950 dark:border-emerald-800',
  warning: 'bg-amber-50 border-amber-300 dark:bg-amber-950 dark:border-amber-800',
  critical: 'bg-rose-50 border-rose-300 dark:bg-rose-950 dark:border-rose-800',
}

export const iconTone: Record<Tone, string> = {
  neutral: 'text-zinc-500 dark:text-zinc-400',
  info: 'text-sky-600 dark:text-sky-400',
  good: 'text-emerald-600 dark:text-emerald-400',
  warning: 'text-amber-600 dark:text-amber-400',
  critical: 'text-rose-600 dark:text-rose-400',
}

/** A status: always icon and text, never color alone (FR-020). */
export function StatusPill({ status }: { status: StatusView }) {
  return (
    <span
      title={status.hint}
      className={`inline-flex max-w-full items-center gap-1 rounded-full px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${pillTone[status.tone]}`}
    >
      <StatusGlyph icon={status.icon} size={12} />
      <span className="min-w-0 break-words">{status.label}</span>
    </span>
  )
}

export function Tag({ children, title }: { children: ReactNode; title?: string }) {
  return (
    <span title={title} className={`inline-block max-w-full rounded-md bg-zinc-100 px-1.5 py-0.5 text-xs text-zinc-700 dark:bg-zinc-800 dark:text-zinc-300 ${wrap}`}>
      {children}
    </span>
  )
}

export function Tags({ items, empty = 'None' }: { items: string[]; empty?: string }) {
  if (items.length === 0) return <span className={muted}>{empty}</span>
  return (
    <ul className="flex flex-wrap gap-1">
      {items.map((x, i) => (
        <li key={`${i}:${x}`} className="max-w-full">
          <Tag>{x}</Tag>
        </li>
      ))}
    </ul>
  )
}

export function Link({ to, className = '', children, title, current = false }: { to: Route; className?: string; children: ReactNode; title?: string; current?: boolean }) {
  return (
    <a
      href={formatRoute(to)}
      title={title}
      aria-current={current ? 'page' : undefined}
      className={`rounded-sm text-indigo-700 underline-offset-2 hover:underline dark:text-indigo-400 ${wrap} ${focusRing} ${className}`}
    >
      {children}
    </a>
  )
}

/** Relative time, with date, time and zone in the title. */
export function Time({ at, unknown = 'time not known' }: { at: string | null; unknown?: string }) {
  const now = useNow()
  if (!at) return <span className={muted}>{unknown}</span>
  const relative = relativeTime(at, now)
  if (relative === null) return <span className={wrap}>{at}</span>
  return (
    <time dateTime={at} title={absoluteTime(at)} className="whitespace-nowrap">
      {relative}
    </time>
  )
}

/** The time of day, where the order of things matters more than their age. */
export function Clock({ at, day = false }: { at: string | null; day?: boolean }) {
  const text = clockTime(at, day)
  if (at === null || text === null) return <span className={muted}>{at ?? 'Not known'}</span>
  return <time dateTime={at} title={absoluteTime(at)} className="whitespace-nowrap tabular-nums">{text}</time>
}

/** The page heading. It takes the focus after navigation. */
export function PageTitle({ children, hidden = false }: { children: ReactNode; hidden?: boolean }) {
  return (
    <h1 tabIndex={-1} className={hidden ? 'sr-only' : `text-xl font-semibold tracking-tight outline-none ${wrap}`}>
      {children}
    </h1>
  )
}

export function Section({ title, note, children, id }: { title: ReactNode; note?: ReactNode; children: ReactNode; id: string }) {
  return (
    <section aria-labelledby={id} className="mt-8 min-w-0">
      <h2 id={id} className="text-base font-semibold tracking-tight">
        {title}
      </h2>
      {note && <p className={`mt-1 text-sm ${muted}`}>{note}</p>}
      <div className="mt-3">{children}</div>
    </section>
  )
}

export function Empty({ children }: { children: ReactNode }) {
  return <p className={`rounded-xl border border-dashed border-zinc-300 px-4 py-5 text-sm dark:border-zinc-700 ${muted}`}>{children}</p>
}

/** Problems of the document, a workspace, a repo or a session. */
export function Problems({ items, title = 'Problems' }: { items: ReactNode[]; title?: string }) {
  if (items.length === 0) return null
  return (
    <div className="mt-3 flex gap-2 rounded-md bg-amber-50 px-3 py-2 text-sm text-amber-900 ring-1 ring-amber-600/25 ring-inset dark:bg-amber-400/10 dark:text-amber-200 dark:ring-amber-400/30">
      <IconAlert className="mt-0.5" />
      <div className="min-w-0">
        <p className="font-medium">{title}</p>
        <ul className={wrap}>
          {items.map((p, i) => (
            <li key={i}>{p}</li>
          ))}
        </ul>
      </div>
    </div>
  )
}

/** Text of a repository or a person: a sign that cannot be seen is shown by its number. */
export function Plain({ text }: { text: string }) {
  return (
    <>
      {pieces(text).map((p, i) =>
        p.hidden ? <span key={i} title="A sign that cannot be seen" className="rounded-sm bg-amber-100 px-0.5 text-[0.85em] text-amber-900 ring-1 ring-amber-600/40 ring-inset dark:bg-amber-400/20 dark:text-amber-200">{p.text}</span> : p.text,
      )}
    </>
  )
}

export const TextButton = ({ onClick, children, label, expanded }: { onClick: () => void; children: ReactNode; label?: string; expanded?: boolean }) => (
  <button type="button" onClick={onClick} aria-label={label} aria-expanded={expanded} className={`rounded-sm text-indigo-700 underline-offset-2 hover:underline dark:text-indigo-400 ${focusRing}`}>{children}</button>
)

export function Button({ primary = false, children, ...rest }: ButtonHTMLAttributes<HTMLButtonElement> & { primary?: boolean }) {
  const look = primary
    ? 'bg-indigo-600 font-medium text-white hover:bg-indigo-700'
    : 'bg-white text-zinc-800 ring-1 ring-zinc-300 ring-inset hover:bg-zinc-50 dark:bg-zinc-900 dark:text-zinc-200 dark:ring-zinc-700 dark:hover:bg-zinc-800'
  return (
    <button type="button" {...rest} className={`inline-flex h-9 items-center gap-1.5 rounded-md px-3.5 text-sm disabled:cursor-not-allowed disabled:opacity-50 ${look} ${focusRing}`}>
      {children}
    </button>
  )
}

export const field = `rounded-md bg-white px-3 py-1.5 text-sm ring-1 ring-zinc-300 ring-inset dark:bg-zinc-900 dark:ring-zinc-700 ${focusRing}`

/** A command to run elsewhere, or with `what` another text to copy. The page itself never runs anything (FR-021). */
export function Command({ command, folder, what = 'command' }: { command: string; folder?: string | undefined; what?: string }) {
  const [result, setResult] = useState<'idle' | 'copied' | 'failed'>('idle')
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined)
  const code = useRef<HTMLElement>(null)
  useEffect(() => () => clearTimeout(timer.current), [])

  const onCopy = async () => {
    const ok = await copyText(command)
    if (!ok && code.current) window.getSelection()?.selectAllChildren(code.current)
    setResult(ok ? 'copied' : 'failed')
    clearTimeout(timer.current)
    timer.current = setTimeout(() => setResult('idle'), ok ? 2_000 : 8_000)
  }

  return (
    <span className="flex max-w-full flex-wrap items-center gap-x-2 gap-y-1">
      <code ref={code} className={`rounded-md bg-zinc-100 px-2 py-1 font-mono text-xs text-zinc-800 dark:bg-zinc-800 dark:text-zinc-200 whitespace-pre-wrap ${wrap}`}>
        {command}
      </code>
      <button
        type="button"
        onClick={() => void onCopy()}
        aria-label={`Copy ${what}: ${command}`}
        className={`inline-flex h-7 shrink-0 items-center gap-1 rounded-md bg-white px-2 text-xs font-medium text-zinc-700 ring-1 ring-zinc-300 ring-inset hover:bg-zinc-50 dark:bg-zinc-800 dark:text-zinc-200 dark:ring-zinc-700 dark:hover:bg-zinc-700 ${focusRing}`}
      >
        {result === 'copied' ? <IconCheck size={12} /> : <IconCopy size={12} />}
        {result === 'copied' ? 'Copied' : 'Copy'}
      </button>
      <span role="status" className={result === 'failed' ? `text-xs ${muted}` : 'sr-only'}>
        {result === 'copied' ? 'Copied' : result === 'failed' ? 'Could not copy. The text is selected: copy it with the keyboard.' : ''}
      </span>
      {folder && (
        <span className={`text-xs ${muted} ${wrap}`}>
          in <span className="font-mono">{folder}</span>
        </span>
      )}
    </span>
  )
}

/** Name and value pairs. */
export function Facts({ items }: { items: [string, ReactNode][] }) {
  return (
    <dl className={`grid gap-x-8 gap-y-3 p-4 text-sm sm:grid-cols-2 lg:grid-cols-3 ${card}`}>
      {items.map(([name, value]) => (
        <div key={name} className="min-w-0">
          <dt className={`text-xs ${muted}`}>{name}</dt>
          <dd className={`mt-0.5 ${wrap}`}>{value}</dd>
        </div>
      ))}
    </dl>
  )
}

/** One choice of a filter: pressed or not, never by color alone (aria-pressed and the filled shape). */
export function PillButton({ on, onClick, children, disabled = false, label }: { on: boolean; onClick: () => void; children: ReactNode; disabled?: boolean; label?: string }) {
  return (
    <button
      type="button"
      aria-pressed={on}
      aria-label={label}
      disabled={disabled}
      onClick={onClick}
      className={`inline-flex h-8 items-center gap-1.5 rounded-full px-3 text-xs font-medium ring-1 ring-inset disabled:cursor-not-allowed disabled:opacity-50 ${focusRing} ${
        on
          ? 'bg-zinc-900 text-white ring-zinc-900 dark:bg-zinc-100 dark:text-zinc-900 dark:ring-zinc-100'
          : 'bg-white text-zinc-700 ring-zinc-300 hover:bg-zinc-50 dark:bg-zinc-900 dark:text-zinc-300 dark:ring-zinc-700 dark:hover:bg-zinc-800'
      }`}
    >
      {children}
    </button>
  )
}

/** A table that scrolls inside its own box on a narrow screen, also with the keyboard. Columns from `numbersFrom` on hold numbers. */
export function Table({ label, head, children, minWidth = '40rem', numbersFrom = Infinity }: {
  label: string
  head: ReactNode[]
  children: ReactNode
  minWidth?: string
  numbersFrom?: number
}) {
  return (
    <div role="region" aria-label={label} tabIndex={0} className={`relative overflow-x-auto ${card} ${focusRing}`}>
      <table className="w-full border-collapse text-left text-sm" style={{ minWidth }}>
        <thead className={`text-xs ${muted}`}>
          <tr>
            {head.map((h, i) => (
              <th key={i} scope="col" className={`px-3 py-2 align-bottom font-medium first:pl-4 last:pr-4 ${i >= numbersFrom ? 'text-right' : ''}`}>
                {h}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>{children}</tbody>
      </table>
    </div>
  )
}

export const row = 'border-t border-zinc-200 align-top dark:border-zinc-800'
export const cell = 'px-3 py-2 first:pl-4 last:pr-4'
