// Per-tab storage. A page opened from disk may have none, or throw on every call: then nothing is remembered.

export function load(key: string): unknown {
  try {
    const text = window.sessionStorage.getItem(`reins-dashboard:${key}`)
    return text === null ? null : (JSON.parse(text) as unknown)
  } catch {
    return null
  }
}

export function save(key: string, value: unknown): void {
  try {
    window.sessionStorage.setItem(`reins-dashboard:${key}`, JSON.stringify(value))
  } catch {
    // Nothing to do: the page works without it.
  }
}
