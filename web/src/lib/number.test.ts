import { expect, test } from 'vitest'
import { compact, count, credits, dollars, niceMax, share } from './number'

test('amounts read the same in every language of the browser', () => {
  expect(count(39_174_260)).toBe('39,174,260')
  expect(compact(39_174_260)).toBe('39.2M')
  expect(compact(9_999)).toBe('9,999')
  expect(dollars(1234.5)).toBe('$1,234.50')
  expect(credits(45.89)).toBe('45.89')
})

test('something small is never shown as zero', () => {
  expect(dollars(0.002)).toBe('under $0.01')
  expect(credits(0.002)).toBe('under 0.01')
  expect(dollars(0)).toBe('$0.00')
})

test('a share is never rounded to nothing or to everything', () => {
  expect(share(942, 1000)).toBe('94.2%')
  expect(share(1, 1_000_000)).toBe('under 0.1%')
  expect(share(999_999, 1_000_000)).toBe('over 99.9%')
  expect(share(5, 5)).toBe('100%')
  expect(share(0, 5)).toBe('0%')
  expect(share(0, 0)).toBeNull()
})

test('an axis ends at a round number that holds the largest value', () => {
  expect([0, 0.003, 0.9, 1, 1.1, 3, 25.5, 60, 81, 1_234_567].map(niceMax)).toEqual([1, 0.004, 1, 1, 2, 4, 40, 80, 100, 2_000_000])
  expect(niceMax(NaN)).toBe(1)
})
