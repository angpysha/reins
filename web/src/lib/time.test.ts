import { expect, test } from 'vitest'
import { absoluteTime, formatDuration, relativeTime } from './time'

const now = Date.parse('2026-12-22T14:00:00Z')

test.each([
  ['2026-12-22T13:59:55Z', 'just now'],
  ['2026-12-22T14:00:05Z', 'just now'],
  ['2026-12-22T13:59:15Z', '45 s ago'],
  ['2026-12-22T13:57:00Z', '3 min ago'],
  ['2026-12-22T09:00:00Z', '5 h ago'],
  ['2026-12-21T13:00:00Z', '1 day ago'],
  ['2026-12-01T14:00:00Z', '21 days ago'],
  ['2026-08-01T14:00:00Z', '4 months ago'],
  ['2026-12-22T16:30:00Z', 'in 2 h'],
])('%s is %s', (iso, text) => expect(relativeTime(iso, now)).toBe(text))

test('a time that cannot be read is not made up', () => {
  expect(relativeTime('yesterday', now)).toBeNull()
  expect(absoluteTime('yesterday')).toBe('yesterday')
})

test.each([
  [null, null],
  [-1, null],
  [0, '0 s'],
  [59, '59 s'],
  [720, '12 min'],
  [3600, '1 h'],
  [3900, '1 h 5 min'],
  [90_000, '1 day 1 h'],
  [172_800, '2 days'],
])('%s seconds is %s', (s, text) => expect(formatDuration(s)).toBe(text))
