import type { Plugin } from 'vite'
import hub from '../src/fixtures/hub.json' with { type: 'json' }
import reports from '../src/fixtures/reports.json' with { type: 'json' }

const DAY_MS = 86_400_000

/**
 * Moves every time in `json` so that `from` becomes `to`: the fixture then always looks fresh. Its days (`"day"`) move
 * by whole days, from the day of `from` to the day of `to`.
 */
export function shiftTimes(json: string, from: string, to: number): string {
  const by = to - Date.parse(from)
  const byDays = (Math.floor(to / DAY_MS) - Math.floor(Date.parse(from) / DAY_MS)) * DAY_MS
  const moved = json.replace(/"(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z)"/g, (_m, at: string) =>
    JSON.stringify(new Date(Date.parse(at) + by).toISOString().replace(/\.\d+Z$/, 'Z')),
  )
  return moved.replace(/("day": ?)"(\d{4}-\d{2}-\d{2})"/g, (_m, key: string, day: string) => key + JSON.stringify(new Date(Date.parse(day) + byDays).toISOString().slice(0, 10)))
}

/** Dev server only: answers /api/hub and /api/report from the fixture, like `reins dashboard --serve`. */
export function fixtureApi(): Plugin {
  const started = Date.now()
  return {
    name: 'reins-fixture-api',
    apply: 'serve',
    configureServer(server) {
      server.middlewares.use((req, res, next) => {
        const url = new URL((req as { url?: string }).url ?? '/', 'http://localhost')
        if (!url.pathname.startsWith('/api/')) return next()
        const send = (status: number, type: string, body: string) => {
          res.statusCode = status
          res.setHeader('Content-Type', `${type}; charset=utf-8`)
          res.setHeader('Cache-Control', 'no-store')
          res.end(body)
        }
        if (url.pathname === '/api/hub') {
          const data = JSON.parse(shiftTimes(JSON.stringify(hub), hub.generated_at, started)) as typeof hub
          data.generated_at = new Date().toISOString().replace(/\.\d+Z$/, 'Z')
          return send(200, 'application/json', JSON.stringify(data))
        }
        const key = `${url.searchParams.get('workspace')}/${url.searchParams.get('session')}`
        const text = url.pathname === '/api/report' ? new Map(Object.entries(reports)).get(key) : undefined
        return text === undefined ? send(404, 'text/plain', 'not found') : send(200, 'text/plain', text)
      })
    },
  }
}
