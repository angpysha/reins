import { normalizeHub, normalizeSnapshot } from '../api/normalize'
import type { Hub, Snapshot } from '../api/types'

// Where the data comes from: the block inside a generated page, or the server of `reins dashboard --serve`.

export const POLL_MS = 5_000
/** A server that hangs must not stop the refresh for good. */
export const TIMEOUT_MS = 30_000

export interface SourceState {
  mode: 'live' | 'snapshot'
  hub: Hub | null
  /** When `hub` was received (live mode), in milliseconds. */
  receivedAt: number | null
  /** Why the last read failed; null when it did not. With `hub` set, the data on screen is old. */
  error: string | null
}

export type Block = { kind: 'empty' } | { kind: 'snapshot'; snapshot: Snapshot } | { kind: 'broken' }

/** Reads the text of the data block: `null` (or no block) means that there is a server to ask. */
export function readBlock(text: string | null | undefined): Block {
  if (text === null || text === undefined || text.trim() === '') return { kind: 'empty' }
  try {
    const raw: unknown = JSON.parse(text)
    if (raw === null) return { kind: 'empty' }
    const snapshot = normalizeSnapshot(raw)
    return snapshot ? { kind: 'snapshot', snapshot } : { kind: 'broken' }
  } catch {
    return { kind: 'broken' }
  }
}

/** The parts of the browser the source needs; tests pass their own. */
export interface SourceEnv {
  block: string | null | undefined
  /** Opened from disk: there is no server to ask. */
  fromDisk: boolean
  fetch: (url: string, init: { signal: AbortSignal; cache: 'no-store' }) => Promise<Response>
  now: () => number
  isVisible: () => boolean
  /** Calls back when the page is shown or hidden; returns the way to stop. */
  onVisibility: (listener: () => void) => () => void
}

export interface HubSource {
  getState: () => SourceState
  subscribe: (listener: () => void) => () => void
  /** Starts reading; returns the way to stop. */
  start: () => () => void
  /** Reads again now, not at the next turn. */
  refresh: () => void
  report: (workspace: string, session: string, signal: AbortSignal) => Promise<ReportResult>
}

export type ReportResult = { ok: true; text: string } | { ok: false; error: string }

export function createHubSource(env: SourceEnv): HubSource {
  const block = readBlock(env.block)
  let state: SourceState =
    block.kind === 'snapshot'
      ? { mode: 'snapshot', hub: block.snapshot.hub, receivedAt: null, error: null }
      : block.kind === 'broken'
        ? { mode: 'snapshot', hub: null, receivedAt: null, error: 'The data inside this page cannot be read. Generate the page again.' }
        : env.fromDisk
          ? { mode: 'snapshot', hub: null, receivedAt: null, error: 'This page was opened from disk and holds no data. Run reins dashboard to generate it with data.' }
          : { mode: 'live', hub: null, receivedAt: null, error: null }
  const listeners = new Set<() => void>()
  const set = (next: Partial<SourceState>) => {
    state = { ...state, ...next }
    for (const l of listeners) l()
  }

  let timer: ReturnType<typeof setTimeout> | undefined
  let request: AbortController | null = null

  const read = async () => {
    clearTimeout(timer)
    // One request at a time: the running one schedules the next.
    if (request) return
    const mine = new AbortController()
    request = mine
    let timedOut = false
    const limit = setTimeout(() => {
      timedOut = true
      mine.abort()
    }, TIMEOUT_MS)
    let next: Partial<SourceState>
    try {
      const res = await env.fetch('/api/hub', { signal: mine.signal, cache: 'no-store' })
      if (!res.ok) throw new Error(`The server answered ${res.status}`)
      const hub = normalizeHub(await res.json())
      if (!hub) throw new Error('The server sent something that is not a hub document')
      next = { hub, receivedAt: env.now(), error: null }
    } catch (e) {
      const known = e instanceof Error && e.message.startsWith('The server')
      next = { error: timedOut ? 'The server did not answer in time' : known ? e.message : e instanceof SyntaxError ? 'The server sent data that cannot be read' : 'The server does not answer' }
    } finally {
      clearTimeout(limit)
    }
    // Stopped or replaced while waiting.
    if (request !== mine) return
    request = null
    set(next)
    if (env.isVisible()) timer = setTimeout(() => void read(), POLL_MS)
  }

  return {
    getState: () => state,
    subscribe: (l) => {
      listeners.add(l)
      return () => void listeners.delete(l)
    },
    start: () => {
      if (state.mode === 'snapshot') return () => {}
      const off = env.onVisibility(() => {
        if (env.isVisible()) void read()
        else clearTimeout(timer)
      })
      void read()
      return () => {
        off()
        clearTimeout(timer)
        const running = request
        request = null
        running?.abort()
      }
    },
    refresh: () => {
      if (state.mode === 'live') void read()
    },
    report: async (workspace, session, signal) => {
      if (block.kind === 'snapshot') {
        const { reports } = block.snapshot
        const key = `${workspace}/${session}`
        const text = Object.hasOwn(reports, key) ? reports[key] : undefined
        return text === undefined ? { ok: false, error: 'The report is not part of this snapshot.' } : { ok: true, text }
      }
      const query = new URLSearchParams({ workspace, session })
      try {
        const res = await env.fetch(`/api/report?${query}`, { signal, cache: 'no-store' })
        if (res.ok) return { ok: true, text: await res.text() }
        return { ok: false, error: res.status === 404 ? 'The report was not found.' : `The server answered ${res.status}.` }
      } catch {
        return { ok: false, error: 'The report could not be loaded: the server does not answer.' }
      }
    },
  }
}

/** The report text holds the first 64 KB of the file; the contract does not say whether more was cut. */
export function mayBeCut(text: string): boolean {
  return new TextEncoder().encode(text).length >= 64 * 1024 - 3
}
