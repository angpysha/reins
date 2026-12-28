import { count } from './number'

const MINUTE = 60
const HOUR = 60 * MINUTE
const DAY = 24 * HOUR

/** `3 min ago`, `in 2 h`. Null when `iso` is not a time. */
export function relativeTime(iso: string, now: number): string | null {
  const at = Date.parse(iso)
  if (Number.isNaN(at)) return null
  const s = Math.round((now - at) / 1000)
  const abs = Math.abs(s)
  // A few seconds of clock difference is still "now".
  if (abs < 10) return 'just now'
  const text =
    abs < MINUTE
      ? `${abs} s`
      : abs < HOUR
        ? `${Math.floor(abs / MINUTE)} min`
        : abs < DAY
          ? `${Math.floor(abs / HOUR)} h`
          : abs < 60 * DAY
            ? plural(Math.floor(abs / DAY), 'day')
            : plural(Math.floor(abs / (30 * DAY)), 'month')
  return s >= 0 ? `${text} ago` : `in ${text}`
}

/** Date and time in the reader's time zone, with the zone named. The raw text when it is not a time. */
export function absoluteTime(iso: string): string {
  const at = Date.parse(iso)
  if (Number.isNaN(at)) return iso
  return new Intl.DateTimeFormat(undefined, {
    year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', timeZoneName: 'short',
  }).format(at)
}

/** `45 s`, `12 min`, `1 h 5 min`, `2 days 3 h`. */
export function formatDuration(seconds: number | null): string | null {
  if (seconds === null || !Number.isFinite(seconds) || seconds < 0) return null
  if (seconds < MINUTE) return `${Math.floor(seconds)} s`
  if (seconds < HOUR) return `${Math.floor(seconds / MINUTE)} min`
  const [big, bigUnit, small, smallUnit] =
    seconds < DAY
      ? [Math.floor(seconds / HOUR), 'h', Math.floor((seconds % HOUR) / MINUTE), 'min']
      : [Math.floor(seconds / DAY), Math.floor(seconds / DAY) === 1 ? 'day' : 'days', Math.floor((seconds % DAY) / HOUR), 'h']
  return small ? `${big} ${bigUnit} ${small} ${smallUnit}` : `${big} ${bigUnit}`
}

export function plural(n: number, one: string, many = `${one}s`): string {
  return `${count(n)} ${n === 1 ? one : many}`
}

const dayText = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' })

/** A UTC day of the document: `22 Dec 2026`. The raw text when it is not a day. */
export function formatDay(day: string): string {
  const at = Date.parse(day)
  return Number.isNaN(at) ? day || 'Day not known' : dayText.format(at)
}
