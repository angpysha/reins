import { createContext, useContext, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { load, save } from '../lib/storage'
import { createHubSource } from './hubSource'
import type { HubSource } from './hubSource'

export function browserSource(): HubSource {
  return createHubSource({
    block: document.getElementById('reins-data')?.textContent,
    fromDisk: location.protocol === 'file:',
    fetch: (url, init) => fetch(url, init),
    now: () => Date.now(),
    isVisible: () => document.visibilityState === 'visible',
    onVisibility: (listener) => {
      document.addEventListener('visibilitychange', listener)
      return () => document.removeEventListener('visibilitychange', listener)
    },
  })
}

/** The current time for relative times, renewed often enough for "3 min ago" to stay true. */
export const NowContext = createContext<number | null>(null)
export const useNow = () => useContext(NowContext) ?? Date.now()

/** When the data on screen was made. A step in old data or a snapshot was out until then, not until now. */
export const DataTimeContext = createContext<number | null>(null)
export function useDataTime(): number {
  const now = useNow()
  return useContext(DataTimeContext) ?? now
}

/** Whether there is a server to ask; a page saved as a file has none, so it only shows commands. `refresh` reads the hub again now. */
export const ServerContext = createContext<{ live: boolean; refresh: () => void }>({ live: false, refresh: () => {} })

export function useClock(everyMs = 10_000): number {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    const tick = () => setNow(Date.now())
    const timer = setInterval(tick, everyMs)
    document.addEventListener('visibilitychange', tick)
    return () => {
      clearInterval(timer)
      document.removeEventListener('visibilitychange', tick)
    }
  }, [everyMs])
  return now
}

export function useHash(): string {
  return useSyncExternalStore(
    (listener) => {
      window.addEventListener('hashchange', listener)
      return () => window.removeEventListener('hashchange', listener)
    },
    () => window.location.hash,
    () => '',
  )
}

const entryKey = (): string | null => {
  const state: unknown = window.history.state
  return typeof state === 'object' && state !== null && 'reins' in state && typeof state.reins === 'string' ? state.reins : null
}

/** Where the page is now, but not below the tabs of a session. */
function besideTabs(): number {
  const tabs = document.querySelector('[data-tabs]')
  const header = 56
  return tabs ? Math.max(0, Math.min(window.scrollY, tabs.getBoundingClientRect().top + window.scrollY - header)) : 0
}

/**
 * Keeps the scroll position per history entry: a new page starts at the top, back and reload return to the old
 * place once the data is there. The focus moves to the heading of a new page, so a keyboard or screen reader user
 * starts there. Another tab of the same `place` is no new page: the focus goes to the open tab, and the page does not jump,
 * but it shows the tabs when it was scrolled past them.
 */
export function useScrollMemory(hash: string, ready: boolean, place: string): void {
  const key = useRef<string | null>(null)
  const seen = useRef<string | null>(null)
  const seenPlace = useRef<string | null>(null)

  useEffect(() => {
    let frame = 0
    const onScroll = () => {
      cancelAnimationFrame(frame)
      frame = requestAnimationFrame(() => {
        if (key.current) save(`scroll:${key.current}`, Math.round(window.scrollY))
      })
    }
    window.addEventListener('scroll', onScroll, { passive: true })
    return () => {
      cancelAnimationFrame(frame)
      window.removeEventListener('scroll', onScroll)
    }
  }, [])

  useLayoutEffect(() => {
    if (!ready) return
    let current: string | null = null
    try {
      window.history.scrollRestoration = 'manual'
      current = entryKey()
      if (current === null) {
        const fresh = `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`
        window.history.replaceState({ reins: fresh }, '')
        key.current = fresh
      }
    } catch {
      // No history access: every page starts at the top.
    }
    if (current !== null) key.current = current
    const samePlace = seenPlace.current === place
    const at = current === null ? (samePlace ? besideTabs() : 0) : load(`scroll:${current}`)
    window.scrollTo(0, typeof at === 'number' ? at : 0)
    if (current === null && key.current) save(`scroll:${key.current}`, Math.round(window.scrollY))
    if (seen.current !== null && seen.current !== hash) document.querySelector<HTMLElement>(samePlace ? '[data-tabs] [aria-current]' : 'main h1')?.focus({ preventScroll: true })
    seen.current = hash
    seenPlace.current = place
  }, [hash, ready, place])
}
