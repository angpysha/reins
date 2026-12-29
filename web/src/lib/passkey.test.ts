import { describe, expect, test } from 'vitest'
import { answer, createOptions, explain, fingerprint, fromBase64Url, getOptions, handOver, readDesk, toBase64Url } from './passkey'
import type { KeyRequest } from './passkey'

const add: KeyRequest = { id: 'r1', kind: 'add', name: 'mac', text: '', challenge: 'AQID', known: ['BAUG'] }
const sign: KeyRequest = { ...add, kind: 'sign', text: 'reins answer' }
const buffer = (...bytes: number[]) => new Uint8Array(bytes).buffer
const json = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }))

describe('passkey', () => {
  test('base64url both ways', () => {
    expect(toBase64Url(new Uint8Array([251, 255, 190, 0]))).toBe('-_--AA')
    expect([...fromBase64Url('-_--AA')]).toEqual([251, 255, 190, 0])
  })

  test('the fingerprint is the one of the terminal: SHA-256, 16 digits', async () => {
    // printf abc | shasum -a 256
    expect(await fingerprint(new TextEncoder().encode('abc').buffer as ArrayBuffer)).toBe('BA78-16BF-8F01-CFEA')
  })

  test('the person is verified for every key and every signature, on localhost', () => {
    const made = createOptions(add)
    expect(made.rp.id).toBe('localhost')
    expect(made.authenticatorSelection).toMatchObject({ authenticatorAttachment: 'platform', userVerification: 'required' })
    expect(made.pubKeyCredParams.map((p) => p.alg)).toEqual([-7, -257])
    expect(made.excludeCredentials).toHaveLength(1)
    expect([...(made.challenge as Uint8Array)]).toEqual([1, 2, 3])
    expect(made.user.id).not.toEqual(createOptions(add).user.id)
    const used = getOptions(sign)
    expect([used.rpId, used.userVerification]).toEqual(['localhost', 'required'])
    expect([...(used.allowCredentials![0]!.id as Uint8Array)]).toEqual([4, 5, 6])
  })

  test('what the browser gives is handed over as it is', async () => {
    const credentials = {
      create: async () => ({
        id: 'BAUG',
        response: { getPublicKey: () => buffer(1), getPublicKeyAlgorithm: () => -7, clientDataJSON: buffer(2), getAuthenticatorData: () => buffer(3) },
      }),
      get: async () => ({ id: 'BAUG', response: { clientDataJSON: buffer(2), authenticatorData: buffer(3), signature: buffer(4) } }),
    } as unknown as CredentialsContainer
    const made = await answer(add, credentials)
    expect(made.result).toEqual({ id: 'r1', credential: 'BAUG', algorithm: -7, public_key: 'AQ', client_data: 'Ag', authenticator_data: 'Aw' })
    expect(made.print).toBe(await fingerprint(buffer(1)))
    expect(await answer(sign, credentials)).toEqual({ result: { id: 'r1', credential: 'BAUG', client_data: 'Ag', authenticator_data: 'Aw', signature: 'BA' }, print: null })
  })

  test('the desk: a request, none, no command, no answer', async () => {
    expect(await readDesk(() => json({ request: add }))).toEqual({ state: 'open', request: add })
    expect(await readDesk(() => json({ request: null }))).toEqual({ state: 'open', request: null })
    expect(await readDesk(() => json({ request: { ...add, kind: 'other' } }))).toEqual({ state: 'open', request: null })
    expect(await readDesk(() => json({}, 404))).toEqual({ state: 'none' })
    expect(await readDesk(() => json({}, 500))).toEqual({ state: 'lost' })
    expect(await readDesk(() => Promise.reject(new Error('x')))).toEqual({ state: 'lost' })
  })

  test('a refusal is told in words', async () => {
    expect(await handOver({ id: 'r1' }, () => Promise.resolve(new Response('ok')))).toBeNull()
    expect(await handOver({ id: 'r1' }, () => Promise.resolve(new Response('not any more\n', { status: 409 })))).toBe('not any more')
    expect(await handOver({ id: 'r1' }, () => Promise.reject(new Error('x')))).toContain('does not answer')
    expect(explain(new DOMException('x', 'NotAllowedError'))).toContain('try again')
    expect(explain(new DOMException('odd', 'constructor'))).toBe('The browser says: constructor: odd')
  })
})
