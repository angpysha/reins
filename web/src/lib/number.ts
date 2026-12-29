// Amounts as text. The page is in English, so numbers are too, whatever the browser's language.

const whole = new Intl.NumberFormat('en-US', { maximumFractionDigits: 0 })
const short = new Intl.NumberFormat('en-US', { notation: 'compact', maximumFractionDigits: 1 })
const cents = new Intl.NumberFormat('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
const tenth = new Intl.NumberFormat('en-US', { maximumFractionDigits: 1 })

/** `39,174,260` */
export const count = (n: number) => whole.format(n)

/** `39.2M`; below 10,000 every digit. */
export const compact = (n: number) => (Math.abs(n) < 10_000 ? whole.format(n) : short.format(n))

/** Something small is not shown as zero. */
const money = (n: number, sign: string) => (n > 0 && n < 0.005 ? `under ${sign}0.01` : sign + cents.format(n))

/** `$12.46`. Where it stands must say that it is an estimate. */
export const dollars = (n: number) => money(n, '$')
/** `45.89` */
export const credits = (n: number) => money(n, '')

/** `94.2%`. Null when there is no whole. A part is never rounded to nothing or to everything. */
export function share(part: number, all: number): string | null {
  if (!(all > 0)) return null
  const p = (100 * part) / all
  if (part > 0 && p < 0.1) return 'under 0.1%'
  if (part < all && p >= 99.95) return 'over 99.9%'
  return `${tenth.format(p)}%`
}

/** The end of an axis from 0: the next 1, 2, 4, 5 or 8 times a power of ten, so that half of it is a plain number too. */
export function niceMax(n: number): number {
  if (!(n > 0) || !Number.isFinite(n)) return 1
  const power = 10 ** Math.floor(Math.log10(n))
  const step = [1, 2, 4, 5, 8, 10].find((s) => s * power >= n * (1 - 1e-9)) ?? 10
  return step * power
}
