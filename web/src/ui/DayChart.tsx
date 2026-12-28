import { useState } from 'react'
import type { KeyboardEvent, PointerEvent, ReactNode } from 'react'
import type { Sum } from '../api/types'
import { niceMax } from '../lib/number'
import { formatDay } from '../lib/time'
import type { Bucket, Timeline } from '../lib/usage'
import { card, focusRing, muted } from './kit'

export interface Series {
  key: string
  name: string
  color: string
  value: (sum: Sum) => number
}

export const bucketName = (b: Pick<Bucket, 'from' | 'to'>) => (b.from === b.to ? formatDay(b.from) : `${formatDay(b.from)} to ${formatDay(b.to)}`)

/**
 * Columns per day with one axis from zero. One measure per chart: dollars and credits never share one. The line above
 * the plot tells the day under the pointer or, with the arrow keys, the chosen one; the table on the page has every number.
 */
export function DayChart({ title, note, time, series, format, describe, partial, legend }: {
  title: string
  note: ReactNode
  time: Timeline
  series: Series[]
  format: (n: number) => string
  /** The day in words. */
  describe: (b: Bucket) => string
  /** The day used more than the column shows. */
  partial: (b: Bucket) => boolean
  legend?: ReactNode
}) {
  const { buckets, unit } = time
  const [active, setActive] = useState<number | null>(null)
  const at = active === null ? undefined : buckets[active]
  const totals = buckets.map((b) => series.reduce((n, s) => n + s.value(b.sum), 0))
  const max = niceMax(Math.max(0, ...totals))
  const anyPartial = buckets.some(partial)

  const onPointer = (e: PointerEvent<HTMLDivElement>) => {
    const box = e.currentTarget.getBoundingClientRect()
    const i = Math.floor(((e.clientX - box.left) / box.width) * buckets.length)
    setActive(Math.min(buckets.length - 1, Math.max(0, i)))
  }
  const onKey = (e: KeyboardEvent) => {
    const last = buckets.length - 1
    const now = active ?? last
    const next = { ArrowLeft: now - 1, ArrowRight: now + 1, Home: 0, End: last }[e.key]
    if (next === undefined) return
    e.preventDefault()
    setActive(Math.min(last, Math.max(0, next)))
  }

  const ends = buckets.length > 1 ? [buckets[0]!, buckets[buckets.length - 1]!] : buckets
  return (
    <figure className={`min-w-0 p-4 ${card}`}>
      <figcaption>
        <h3 className="text-sm font-semibold">{title}</h3>
        <p className={`text-xs ${muted}`}>{note}</p>
      </figcaption>
      <p role="status" className="mt-2 min-h-15 text-sm">
        {at ? <><strong className="font-semibold">{describe(at)}</strong><span className={muted}>, {bucketName(at)}</span></> : <span className={muted}>Point at a {unit}, or use the arrow keys.</span>}
      </p>
      <div className="mt-3 flex gap-2">
        <div aria-hidden className={`flex h-36 flex-col justify-between text-right text-xs tabular-nums ${muted}`}>
          {[max, max / 2, 0].map((n) => (
            <span key={n} className="-my-2">{format(n)}</span>
          ))}
        </div>
        <div className="min-w-0 flex-1">
          <div
            role="group"
            tabIndex={0}
            aria-label={`${title}. Left and right arrow keys move from ${unit} to ${unit}.`}
            onKeyDown={onKey}
            onFocus={() => setActive((i) => i ?? buckets.length - 1)}
            onBlur={() => setActive(null)}
            onPointerMove={onPointer}
            onPointerDown={onPointer}
            onPointerLeave={() => setActive(null)}
            className={`relative h-36 touch-pan-y ${focusRing}`}
          >
            <div aria-hidden className="pointer-events-none absolute inset-0 flex flex-col justify-between">
              {[0, 1, 2].map((i) => (
                <span key={i} className={`h-px ${i === 2 ? 'bg-zinc-400 dark:bg-zinc-600' : 'bg-zinc-200 dark:bg-zinc-800'}`} />
              ))}
            </div>
            <div aria-hidden className="absolute inset-0 flex">
              {buckets.map((b, i) => (
                <div key={b.from} className={`relative flex min-w-0 flex-1 flex-col items-center justify-end px-px ${i === active ? 'bg-zinc-500/15' : ''}`}>
                  {partial(b) && <span className={`text-xs leading-none font-semibold ${muted}`}>+</span>}
                  <div className="flex w-full max-w-6 flex-col justify-end overflow-hidden rounded-t-sm" style={{ height: `${(100 * totals[i]!) / max}%` }}>
                    {series.map((s, k) => {
                      const v = s.value(b.sum)
                      return v > 0 ? (
                        <span
                          key={s.key}
                          className={`w-full forced-color-adjust-none ${k > 0 ? 'border-b border-white dark:border-zinc-900' : ''} ${s.color}`}
                          style={{ flex: `${v} 0 0`, order: -k }}
                        />
                      ) : null
                    })}
                  </div>
                </div>
              ))}
            </div>
          </div>
          <div aria-hidden className={`mt-1 flex justify-between text-xs ${muted}`}>
            {ends.map((b) => (
              <span key={b.from}>{formatDay(b.from)}</span>
            ))}
          </div>
        </div>
      </div>
      {(legend || anyPartial) && (
        <div className={`mt-2 flex flex-wrap items-center gap-x-4 gap-y-1 text-xs ${muted}`}>
          {legend}
          {anyPartial && <span><strong className="font-semibold">+</strong> some data of this {unit} is missing, so it may be more</span>}
        </div>
      )}
    </figure>
  )
}
