import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest'
import { hub, reports, workspaceNamed } from '../fixtures'
import { POLL_MS, TIMEOUT_MS, createHubSource, mayBeCut, readBlock } from './hubSource'
import type { SourceEnv } from './hubSource'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status })

function setup(over: Partial<SourceEnv> = {}) {
  let visible = true
  const listeners = new Set<() => void>()
  const fetch = vi.fn<SourceEnv['fetch']>(async () => json(hub))
  const source = createHubSource({
    block: 'null',
    fromDisk: false,
    fetch,
    now: () => Date.now(),
    isVisible: () => visible,
    onVisibility: (l) => {
      listeners.add(l)
      return () => listeners.delete(l)
    },
    ...over,
  })
  const show = (v: boolean) => {
    visible = v
    listeners.forEach((l) => l())
  }
  return { source, fetch, show, listeners }
}

const wait = (ms: number) => vi.advanceTimersByTimeAsync(ms)

beforeEach(() => vi.useFakeTimers({ now: Date.parse('2026-12-22T14:00:00Z') }))
afterEach(() => vi.useRealTimers())

describe('served page', () => {
  test('reads at once and then every 5 seconds', async () => {
    const { source, fetch } = setup()
    expect(source.getState()).toEqual({ mode: 'live', hub: null, receivedAt: null, error: null })
    source.start()
    await wait(0)
    expect(fetch).toHaveBeenCalledTimes(1)
    expect(fetch.mock.calls[0]?.[0]).toBe('/api/hub')
    expect(source.getState().hub?.workspaces).toHaveLength(hub.workspaces.length)
    await wait(POLL_MS - 1)
    expect(fetch).toHaveBeenCalledTimes(1)
    await wait(1)
    expect(fetch).toHaveBeenCalledTimes(2)
  })

  test('stops while hidden and reads at once on return', async () => {
    const { source, fetch, show } = setup()
    source.start()
    await wait(0)
    show(false)
    await wait(10 * POLL_MS)
    expect(fetch).toHaveBeenCalledTimes(1)
    show(true)
    await wait(0)
    expect(fetch).toHaveBeenCalledTimes(2)
    await wait(POLL_MS)
    expect(fetch).toHaveBeenCalledTimes(3)
  })

  test('never has two requests out', async () => {
    let answer: (r: Response) => void = () => {}
    const { source, fetch, show } = setup()
    fetch.mockImplementationOnce(() => new Promise((resolve) => (answer = resolve)))
    source.start()
    await wait(3 * POLL_MS)
    show(false)
    show(true)
    await wait(0)
    expect(fetch).toHaveBeenCalledTimes(1)
    answer(json(hub))
    await wait(POLL_MS)
    expect(fetch).toHaveBeenCalledTimes(2)
  })

  test('keeps the last data when the server stops answering, and recovers', async () => {
    const { source, fetch } = setup()
    source.start()
    await wait(0)
    const { receivedAt } = source.getState()
    fetch.mockRejectedValueOnce(new TypeError('Failed to fetch'))
    await wait(POLL_MS)
    expect(source.getState()).toMatchObject({ error: 'The server does not answer', receivedAt })
    expect(source.getState().hub).not.toBeNull()
    await wait(POLL_MS)
    expect(source.getState()).toMatchObject({ error: null, receivedAt: receivedAt! + 2 * POLL_MS })
  })

  test('a request that hangs is given up and the refresh goes on', async () => {
    const { source, fetch } = setup()
    fetch.mockImplementationOnce((_url, { signal }) => new Promise((_ok, fail) => signal.addEventListener('abort', () => fail(new DOMException('x', 'AbortError')))))
    source.start()
    await wait(TIMEOUT_MS)
    expect(source.getState().error).toBe('The server did not answer in time')
    await wait(POLL_MS)
    expect(source.getState()).toMatchObject({ error: null })
    expect(source.getState().hub).not.toBeNull()
  })

  test.each([
    ['an error status', () => json({}, 500), 'The server answered 500'],
    ['no JSON', () => new Response('<html>'), 'The server sent data that cannot be read'],
    ['another document', () => json({ hello: 1 }), 'The server sent something that is not a hub document'],
  ])('%s is an error, not a crash', async (_name, answer, error) => {
    const { source, fetch } = setup()
    fetch.mockImplementation(async () => answer())
    source.start()
    await wait(0)
    expect(source.getState()).toMatchObject({ hub: null, error })
  })

  test('can be stopped and started again (React runs effects twice in development)', async () => {
    const { source, fetch, listeners } = setup()
    source.start()()
    expect(listeners.size).toBe(0)
    source.start()
    await wait(POLL_MS)
    expect(fetch).toHaveBeenCalledTimes(3)
    expect(source.getState().error).toBeNull()
  })

  test('reads a report by workspace id and session name', async () => {
    const { source, fetch } = setup()
    const signal = new AbortController().signal
    fetch.mockResolvedValueOnce(new Response('# Report'))
    expect(await source.report('abc', 'a&b', signal)).toEqual({ ok: true, text: '# Report' })
    expect(fetch.mock.calls[0]?.[0]).toBe('/api/report?workspace=abc&session=a%26b')
    fetch.mockResolvedValueOnce(new Response('', { status: 404 }))
    expect(await source.report('abc', 'x', signal)).toEqual({ ok: false, error: 'The report was not found.' })
    fetch.mockRejectedValueOnce(new TypeError())
    expect(await source.report('abc', 'x', signal)).toMatchObject({ ok: false })
  })
})

describe('generated page', () => {
  const block = JSON.stringify({ hub, reports }).replace(/</g, '\\u003c').replace(/>/g, '\\u003e').replace(/&/g, '\\u0026')

  test('uses its own data and makes no request', async () => {
    const { source, fetch, listeners } = setup({ block, fromDisk: true })
    source.start()
    await wait(10 * POLL_MS)
    expect(source.getState()).toMatchObject({ mode: 'snapshot', error: null })
    expect(source.getState().hub?.generated_at).toBe(hub.generated_at)
    const signal = new AbortController().signal
    const shop = workspaceNamed('Shop').id
    expect(await source.report(shop, '20261219-product-search', signal)).toEqual({ ok: true, text: reports[`${shop}/20261219-product-search`] })
    expect(await source.report(shop, 'constructor', signal)).toMatchObject({ ok: false })
    expect(fetch).not.toHaveBeenCalled()
    expect(listeners.size).toBe(0)
  })

  test.each([
    ['a broken block', '{"hub":'],
    ['a block without a hub', '{"hub":null,"reports":{}}'],
    ['an empty page opened from disk', 'null'],
  ])('%s says so and makes no request', async (_name, text) => {
    const { source, fetch } = setup({ block: text, fromDisk: true })
    source.start()
    await wait(POLL_MS)
    expect(source.getState()).toMatchObject({ mode: 'snapshot', hub: null })
    expect(source.getState().error).toBeTruthy()
    expect(fetch).not.toHaveBeenCalled()
  })

  test('an empty or missing block asks the server', () => {
    for (const text of ['null', ' null\n', '', null, undefined]) expect(readBlock(text).kind).toBe('empty')
  })
})

test('a report of 64 KB may have been cut', () => {
  expect(mayBeCut('a'.repeat(1000))).toBe(false)
  expect(mayBeCut('a'.repeat(64 * 1024))).toBe(true)
})
