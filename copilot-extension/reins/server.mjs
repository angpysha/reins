// The pages of the canvas, for this computer only. Any page in a browser and any program can reach a local port, so each panel has a
// secret in its address, and only its own page may ask. Who has the address can do no more than run the two commands below.

import { execFile } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { said, understand } from './panel.mjs'

// Windows would look for `reins` in the folder of the chat before the PATH, and a repository could bring one. It is this process that looks.
process.env.NoDefaultCurrentDirectoryInExePath = '1'

/** One of the two commands, as a list of arguments and without a shell. `undefined`: it could not be started, or took too long. */
const reins = (args, cwd, timeout) =>
  new Promise(done => {
    const options = { cwd, timeout, windowsHide: true, maxBuffer: 4_000_000, killSignal: 'SIGKILL' }
    const child = execFile('reins', args, options, (error, stdout, stderr) =>
      done(error === null || typeof error.code === 'number' ? { exitCode: error?.code ?? 0, stdout, stderr, isStdoutTruncated: false } : undefined),
    )
    child.stdin?.end()
  })

const file = name => readFileSync(new URL(name, import.meta.url))
const pages = { '': ['text/html', file('page.html')], 'page.js': ['text/javascript', file('page.js')] }

const headers = {
  'Cache-Control': 'no-store',
  'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'",
  'Cross-Origin-Resource-Policy': 'same-origin',
  'Referrer-Policy': 'same-origin',
  'X-Content-Type-Options': 'nosniff',
}

/** The id of an item that a request names; '' for none, `undefined` when the request is no such thing. */
const idOf = async request => {
  let body = ''
  for await (const part of request) {
    body += part
    if (body.length > 200) return undefined
  }
  try {
    const id = JSON.parse(body).id ?? ''
    return id === '' || (typeof id === 'string' && /^[0-9a-f]{8}$/.test(id)) ? id : undefined
  } catch {
    return undefined
  }
}

export const panels = (run = reins) => {
  /** By the secret in the address. */
  const open = new Map()
  let at = ''

  const answer = async (request, response) => {
    const give = (status, type = 'text/plain', body = '') => response.writeHead(status, { ...headers, 'Content-Type': `${type}; charset=utf-8` }).end(body)
    const { host, origin } = request.headers
    const [, secret, what, ...more] = (request.url ?? '').split('/')
    const panel = open.get(secret)
    if (`http://${host}` !== at || (origin !== undefined && origin !== at)) return give(403)
    if (panel === undefined || what === undefined || more.length > 0) return give(404)
    if (request.method === 'GET' && Object.hasOwn(pages, what)) return give(200, ...pages[what])
    if (request.method === 'GET' && what === 'panel') {
      // never two questions at once for one panel
      panel.asking ??= run(['panel', '--json', ...(panel.chat === '' ? [] : ['--chat', panel.chat])], panel.folder, 5000).finally(() => (panel.asking = undefined))
      return give(200, 'application/json', JSON.stringify(understand(await panel.asking)))
    }
    if (request.method === 'POST' && what === 'open' && origin === at) {
      const id = await idOf(request)
      if (id === undefined) return give(400)
      const ran = await run(['dashboard', '--open', ...(id === '' ? [] : [id])], panel.folder, 45_000)
      return give(200, 'application/json', JSON.stringify({ trouble: ran?.exitCode === 0 ? '' : said(ran) || 'reins did not answer' }))
    }
    return give(405)
  }

  const server = createServer((request, response) => {
    answer(request, response).catch(() => response.destroy())
  })
  let listening

  return {
    /** The address of a panel; the same one for a panel that is open. */
    open: async (key, chat, folder) => {
      listening ??= new Promise((done, failed) => {
        server.once('error', failed)
        server.listen(0, '127.0.0.1', done)
      })
      await listening
      at = `http://127.0.0.1:${server.address().port}`
      let secret = [...open].find(([, panel]) => panel.key === key)?.[0]
      secret ??= randomBytes(32).toString('base64url')
      // the folder of a chat can change; what is asked in the old one is then no answer for this one
      if (!open.has(secret) || open.get(secret).folder !== folder) {
        open.set(secret, { key, chat: /^\w[\w-]{0,99}$/.test(chat) ? chat : '', folder, asking: undefined })
      }
      return `${at}/${secret}/`
    },
    close: key => {
      for (const [secret, panel] of open) if (panel.key === key) open.delete(secret)
    },
    /** For the tests. */
    stop: () => server.close(),
  }
}
