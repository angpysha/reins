import { describe, expect, test } from 'vitest'
import { askWindow, getJson, inPane, putOff, readWindow, reviewReaders, signWindow, windowUrl } from './answer'
import type { SigningWindow } from './answer'

const json = (body: unknown, status = 200) => Promise.resolve(new Response(typeof body === 'string' ? body : JSON.stringify(body), { status }))
const buffer = (...bytes: number[]) => new Uint8Array(bytes).buffer

describe('the requests of an answer', () => {
  test('what is read comes with its values encoded, and a refusal in the words of the tool', async () => {
    const asked: string[] = []
    const get = (url: string) => {
      asked.push(url)
      return json({ a: 1 })
    }
    expect(await getJson(get, '/api/gate', { workspace: 'w', session: 'a&b', gate: 'g h' })).toEqual({ ok: true, value: { a: 1 } })
    expect(asked).toEqual(['/api/gate?workspace=w&session=a%26b&gate=g+h'])
    expect(await getJson(() => json('it changed since\n', 409), '/api/gate', {})).toEqual({ ok: false, why: 'it changed since', status: 409 })
    expect(await getJson(() => Promise.reject(new Error('x')), '/api/gate', {})).toMatchObject({ ok: false, status: 0 })
  })

  test('changes and files are asked for with the hash of the changes', async () => {
    const asked: string[] = []
    const get = (url: string) => {
      asked.push(url)
      return json({})
    }
    const { load, loadFile } = reviewReaders(get, 'w', 's', { round: 2, changes: 'c1' })
    await load(1, 'whole')
    await load(1, 'since')
    await loadFile(3)
    expect(asked).toEqual(['/api/review/change?workspace=w&session=s&round=2&part=1&changes=c1', '/api/review/change?workspace=w&session=s&round=2&part=1&changes=c1&view=since', '/api/review/file?workspace=w&session=s&round=2&part=3&changes=c1'])
  })

  test('a window is asked for with the answer, and its address is always localhost', async () => {
    const sent: unknown[] = []
    const post = (_url: string, body: string) => {
      sent.push(JSON.parse(body))
      return json({ port: 23456, expires: '2026-12-25T10:00:00Z' })
    }
    expect(await askWindow(post, { workspace: 'w', session: 's', round: 2, answer: 'review\nrest ok', seen: 'x' })).toEqual({ ok: true, value: { port: 23456, expires: '2026-12-25T10:00:00Z' } })
    expect(sent).toEqual([{ workspace: 'w', session: 's', round: 2, answer: 'review\nrest ok', seen: 'x' }])
    expect(windowUrl(23456)).toBe('http://localhost:23456/#/sign')
    expect(await askWindow(() => json({ port: 'evil.example/' }), { workspace: 'w', session: 's', gate: 'g', verdict: 'approve', seen: 'x' })).toMatchObject({ ok: false })
  })

  test('in the pane of the app the server opens the window, and the page sends no address', async () => {
    const pane = 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Claude/19.39161.7 Chrome/156.0.0.0 Safari/537.36'
    expect(inPane(pane)).toBe(true)
    for (const other of [pane.replace('Claude/19.39161.7 ', ''), 'ClaudeBot/1.0', '']) expect(inPane(other)).toBe(false)
    const sent: unknown[] = []
    const post = (_url: string, body: string) => (sent.push(JSON.parse(body)), json({ port: 23456, expires: '2026-12-25T10:00:00Z', in_browser: true }))
    const ask = { workspace: 'w', session: 's', gate: 'g', verdict: 'approve', seen: 'x' }
    expect(await askWindow(post, ask, true)).toMatchObject({ ok: true, value: { in_browser: true } })
    expect(sent).toEqual([{ ...ask, own_browser: true }])
  })

  test('an item is put off with what was said, and nothing else', async () => {
    const sent: unknown[] = []
    const post = (url: string, body: string) => (sent.push([url, JSON.parse(body)]), json({}))
    expect(await putOff(post, { item: 'a1', until: '', note: ' ' })).toBeNull()
    expect(await putOff(post, { item: 'a1', until: '4h', note: ' tired ' })).toBeNull()
    expect(sent).toEqual([['/api/later', { item: 'a1' }], ['/api/later', { item: 'a1', until: '4h', note: 'tired' }]])
    expect(await putOff(() => json('no item waits', 404), { item: 'a1', until: '', note: '' })).toBe('no item waits')
  })

  test('the window signs the text that it shows', async () => {
    const w = { text: 'abc', known: ['BAUG'] } as SigningWindow
    const seen: PublicKeyCredentialRequestOptions[] = []
    const credentials = {
      get: async (o: CredentialRequestOptions) => {
        seen.push(o.publicKey!)
        return { id: 'BAUG', response: { clientDataJSON: buffer(2), authenticatorData: buffer(3), signature: buffer(4) } }
      },
    } as unknown as CredentialsContainer
    const posts: unknown[] = []
    const why = await signWindow(w, credentials, (_u, body) => (posts.push(JSON.parse(body)), json({})))
    expect(why).toBeNull()
    expect(posts).toEqual([{ credential: 'BAUG', client_data: 'Ag', authenticator_data: 'Aw', signature: 'BA' }])
    // printf abc | shasum -a 256
    expect(Array.from(seen[0]!.challenge as Uint8Array, (b) => b.toString(16).padStart(2, '0')).join('')).toMatch(/^ba7816bf8f01cfea/)
    expect([seen[0]!.rpId, seen[0]!.userVerification, seen[0]!.allowCredentials!.length]).toEqual(['localhost', 'required', 1])
    expect(await signWindow(w, credentials, () => json('not the key\n', 409))).toBe('not the key')
    expect(await signWindow(w, { get: async () => { throw new DOMException('x', 'NotAllowedError') } } as unknown as CredentialsContainer, () => json({}))).toContain('try again')
  })

  test('a window that is gone, and an address that is no window', async () => {
    expect(await readWindow(() => json({}, 404))).toEqual({ state: 'none' })
    expect(await readWindow(() => Promise.reject(new Error('x')))).toEqual({ state: 'lost' })
    expect(await readWindow(() => json({ state: 'waiting', text: 't' }))).toMatchObject({ state: 'open' })
  })
})
