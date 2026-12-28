// The pages of the canvas (spec 022 step 5b) with a stand-in for `reins`, over the real port. What Copilot itself does with the folder is
// not seen here.

import { request } from 'node:http'
import { afterEach, describe, expect, it } from 'vitest'

type Ran = { exitCode: number; stdout: string; stderr: string; isStdoutTruncated: boolean }
type Panels = { open: (key: string, chat: string, folder?: string) => Promise<string>; close: (key: string) => void; stop: () => void }
type Run = (args: string[], folder: string | undefined, timeout: number) => Promise<Ran | undefined>
const load = import.meta.glob<{ panels: (run?: Run) => Panels }>('../../copilot-extension/reins/server.mjs')
const { panels } = await Object.values(load)[0]!()

const ran = (stdout: string, exitCode = 0, stderr = ''): Ran => ({ exitCode, stdout, stderr, isStdoutTruncated: false })
const doc = JSON.stringify({ version: 1, read: '14:00', row: null, workspace: 'shop', session: null, waiting: 0, items: [], more: 0, warnings: [], problems: [] })

const made: Panels[] = []
afterEach(() => made.splice(0).forEach(p => p.stop()))
const make = (answer: Ran | undefined | Promise<Ran>) => {
  const calls: { args: string[]; folder: string | undefined; timeout: number }[] = []
  const shown = panels(async (args, folder, timeout) => {
    calls.push({ args, folder, timeout })
    return answer
  })
  made.push(shown)
  return { shown, calls }
}

/** Not `fetch`: it lets nobody choose Host and Origin, and a program that reaches the port can. */
const ask = (address: string, { method = 'GET', headers = {}, body = '' }: { method?: string; headers?: Record<string, string>; body?: string } = {}) =>
  new Promise<{ status: number; headers: Record<string, unknown>; text: string }>((done, failed) => {
    const url = new URL(address)
    const r = request({ host: '127.0.0.1', port: url.port, path: url.pathname, method, headers: { host: url.host, ...headers } }, answer => {
      let text = ''
      answer.on('data', part => (text += part))
      answer.on('end', () => done({ status: answer.statusCode!, headers: answer.headers, text }))
    })
    r.on('error', failed)
    r.end(body)
  })
const origin = (address: string) => new URL(address).origin

it('Windows does not look for reins in the folder of the chat first', () => {
  expect((globalThis as unknown as { process: { env: Record<string, string | undefined> } }).process.env.NoDefaultCurrentDirectoryInExePath).toBe('1')
})

describe('a panel', () => {
  it('has an address of its own on this computer, and the same one when it is opened again', async () => {
    const { shown, calls } = make(ran(doc))
    const one = await shown.open('s/a', 'chat-1', '/work')
    expect(one).toMatch(/^http:\/\/127\.0\.0\.1:\d+\/[\w-]{43}\/$/)
    expect(await shown.open('s/a', 'chat-1', '/work')).toBe(one)
    expect(await shown.open('s/b', 'chat-1', '/work')).not.toBe(one)
    expect(calls).toEqual([])
    const page = await ask(one)
    expect([page.status, page.headers['content-type'], page.headers['cache-control']]).toEqual([200, 'text/html; charset=utf-8', 'no-store'])
    expect(page.headers['content-security-policy']).toContain("default-src 'none'")
    expect(page.headers['access-control-allow-origin']).toBeUndefined()
    expect((await ask(`${one}page.js`)).headers['content-type']).toBe('text/javascript; charset=utf-8')
  })

  it('asks reins for its own chat and folder', async () => {
    const { shown, calls } = make(ran(doc))
    const seen = await ask(`${await shown.open('s/a', 'chat-1', '/work')}panel`)
    expect(JSON.parse(seen.text)).toMatchObject({ kind: 'panel', panel: { title: 'shop, read at 14:00', waiting: 0 } })
    expect(calls).toEqual([{ args: ['panel', '--json', '--chat', 'chat-1'], folder: '/work', timeout: 5000 }])
    // an id that would be another argument is none
    await ask(`${await shown.open('s/b', '--port')}panel`)
    expect(calls[1]!.args).toEqual(['panel', '--json'])
  })

  it('asks in the folder the chat has now, also while the old one is still asked', async () => {
    let end = (_: Ran) => {}
    const { shown, calls } = make(new Promise<Ran>(done => (end = done)))
    const address = await shown.open('s/a', 'chat-1', '/work')
    const both = [ask(`${address}panel`)]
    await expect.poll(() => calls.length).toBe(1)
    expect(await shown.open('s/a', 'chat-1', '/other')).toBe(address)
    both.push(ask(`${address}panel`))
    await expect.poll(() => calls.map(c => c.folder)).toEqual(['/work', '/other'])
    end(ran(doc))
    await Promise.all(both)
    await ask(`${address}open`, { method: 'POST', headers: { origin: origin(address) }, body: '{}' })
    expect(calls[2]!.folder).toBe('/other')
  })

  it('never asks twice at once', async () => {
    let end = (_: Ran) => {}
    const { shown, calls } = make(new Promise<Ran>(done => (end = done)))
    const address = await shown.open('s/a', 'chat-1')
    const both = [ask(`${address}panel`), ask(`${address}panel`)]
    await expect.poll(() => calls.length).toBe(1)
    await ask(address)
    end(ran(doc))
    expect((await Promise.all(both)).map(a => a.status)).toEqual([200, 200])
    expect(calls.length).toBe(1)
    await ask(`${address}panel`)
    expect(calls.length).toBe(2)
  })

  it.each([
    ['reins is not there or too slow', undefined, { kind: 'silent', said: '' }],
    ['an older reins', ran('', 1, 'WARN x\nERROR unknown command: panel'), { kind: 'silent', said: 'ERROR unknown command: panel' }],
    ['a newer reins', ran('{"version":2}'), { kind: 'newer' }],
    ['no JSON', ran('hello'), { kind: 'silent', said: '' }],
    ['half an answer', ran('{"version":1,"workspace":"shop"}'), { kind: 'silent', said: '' }],
    ['no workspace', ran('{"version":1,"workspace":null}'), { kind: 'outside' }],
  ])('says so: %s', async (_, answer, seen) => {
    const { shown } = make(answer)
    expect(JSON.parse((await ask(`${await shown.open('s/a', 'c')}panel`)).text)).toEqual(seen)
  })

  it('opens the dashboard, or an item by its id, and says why it did not', async () => {
    const { shown, calls } = make(ran('', 1, 'ERROR the port is taken'))
    const address = await shown.open('s/a', 'c', '/work')
    const press = (body: string) => ask(`${address}open`, { method: 'POST', headers: { origin: origin(address) }, body })
    expect(JSON.parse((await press('{}')).text)).toEqual({ trouble: 'ERROR the port is taken' })
    await press('{"id":"0a1b2c3d"}')
    expect(calls).toEqual([
      { args: ['dashboard', '--open'], folder: '/work', timeout: 45_000 },
      { args: ['dashboard', '--open', '0a1b2c3d'], folder: '/work', timeout: 45_000 },
    ])
    for (const body of ['{"id":"--port"}', '{"id":"0a1b2c3d x"}', '{"id":["0a1b2c3d"]}', '{"id":7}', 'x', 'null', `{"x":"${'x'.repeat(5000)}"}`]) expect((await press(body)).status, body.slice(0, 30)).toBe(400)
    expect(calls.length).toBe(2)
  })
})

describe('who may not', () => {
  it('another page, another name for this computer, and who has no address', async () => {
    const { shown, calls } = make(ran(doc))
    const address = await shown.open('s/a', 'c')
    const at = origin(address)
    const post = (path: string, headers: Record<string, string>) => ask(path, { method: 'POST', headers, body: '{}' })
    const tries = [
      ask(`${at}/`), ask(`${at}/panel`), ask(`${at}/${'A'.repeat(43)}/panel`), ask(`${at}/__proto__/panel`), ask(`${address}constructor`), ask(`${address}../panel.mjs`), ask(`${address}panel/x`),
      // a name that somebody else's DNS leads here
      ask(`${address}panel`, { headers: { host: `example.com:${new URL(address).port}` } }), ask(`${address}panel`, { headers: { host: `localhost:${new URL(address).port}` } }),
      ask(`${address}panel`, { headers: { origin: 'http://example.com' } }), ask(`${address}panel`, { headers: { origin: 'null' } }),
      post(`${address}open`, {}), post(`${address}open`, { origin: 'null' }), post(`${address}open`, { origin: 'http://127.0.0.1:1' }), post(`${address}panel`, { origin: at }),
      ask(`${address}open`), ask(`${address}open`, { method: 'OPTIONS', headers: { origin: 'http://example.com' } }),
    ]
    for (const [i, answer] of (await Promise.all(tries)).entries()) expect([403, 404, 405], `${i}`).toContain(answer.status)
    expect(calls).toEqual([])
  })

  it('a panel that was closed', async () => {
    const { shown, calls } = make(ran(doc))
    const [one, two] = [await shown.open('s/a', 'c'), await shown.open('s/b', 'c')]
    shown.close('s/a')
    expect((await ask(`${one}panel`)).status).toBe(404)
    expect((await ask(`${two}panel`)).status).toBe(200)
    expect(calls.length).toBe(1)
    expect(await shown.open('s/a', 'c')).not.toBe(one)
  })
})
