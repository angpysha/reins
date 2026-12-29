import { expect, test } from 'vitest'
import { showRuns, stepNext, stepRetry, usageCollect } from './command'

test('commands for plain names', () => {
  expect(stepNext('20261222-checkout')).toBe('reins step next 20261222-checkout')
  expect(stepRetry('20261222-checkout', 'fan__impl__0')).toBe('reins step next 20261222-checkout --retry fan__impl__0')
  expect(showRuns('20261222-checkout')).toBe('reins runs 20261222-checkout')
  expect(usageCollect('20261222-checkout')).toBe('reins usage collect 20261222-checkout')
})

test('no command for a name that a shell would read as more than a name', () => {
  for (const name of ['a; rm -rf ~', '$(id)', 'a b', '--target', '`id`', "a'b", 'a\nb', '']) {
    expect(stepNext(name)).toBeNull()
    expect(usageCollect(name)).toBeNull()
    expect(stepRetry('ok', name)).toBeNull()
  }
})
