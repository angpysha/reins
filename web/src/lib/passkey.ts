// The browser's part of a passkey (spec 022). The page only makes the key or the signature and hands it to the `reins key`
// command that waits in a terminal. That command checks it and asks the human; nothing is decided here.

export interface KeyRequest {
  id: string
  kind: 'add' | 'sign'
  /** The name the key has or will have. */
  name: string
  /** The text that is signed; empty for `add`. */
  text: string
  challenge: string
  /** The passkeys that may sign, or that are there already when one is added. */
  known: string[]
}

/** What GET /api/key says: `none` means that no `reins key` command serves this page. */
export type KeyDesk = { state: 'loading' } | { state: 'none' } | { state: 'lost' } | { state: 'open'; request: KeyRequest | null }

export type KeyResult = Record<string, string | number>

export function toBase64Url(data: ArrayBuffer | Uint8Array): string {
  const bytes = data instanceof Uint8Array ? data : new Uint8Array(data)
  return btoa(Array.from(bytes, (b) => String.fromCharCode(b)).join('')).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}

export function fromBase64Url(text: string): Uint8Array<ArrayBuffer> {
  return Uint8Array.from(atob(text.replace(/-/g, '+').replace(/_/g, '/')), (c) => c.charCodeAt(0))
}

/** The same as `fingerprint` in Proof.fs, so that the human can compare the page with the terminal. */
export async function fingerprint(publicKey: ArrayBuffer): Promise<string> {
  const hash = new Uint8Array(await crypto.subtle.digest('SHA-256', publicKey))
  const hex = Array.from(hash.slice(0, 8), (b) => b.toString(16).padStart(2, '0')).join('').toUpperCase()
  return hex.match(/.{4}/g)!.join('-')
}

const isRequest = (r: unknown): r is KeyRequest => {
  const o = r as Partial<KeyRequest> | null
  return typeof o === 'object' && o !== null && typeof o.id === 'string' && (o.kind === 'add' || o.kind === 'sign') && typeof o.name === 'string'
    && typeof o.text === 'string' && typeof o.challenge === 'string' && Array.isArray(o.known) && o.known.every((k) => typeof k === 'string')
}

export async function readDesk(get: () => Promise<Response>): Promise<KeyDesk> {
  try {
    const response = await get()
    if (response.status === 404) return { state: 'none' }
    if (!response.ok) return { state: 'lost' }
    const { request } = (await response.json()) as { request?: unknown }
    return { state: 'open', request: isRequest(request) ? request : null }
  } catch {
    return { state: 'lost' }
  }
}

const descriptors = (ids: string[]): PublicKeyCredentialDescriptor[] => ids.map((id) => ({ type: 'public-key', id: fromBase64Url(id) }))

export function createOptions(r: KeyRequest): PublicKeyCredentialCreationOptions {
  return {
    challenge: fromBase64Url(r.challenge),
    rp: { id: 'localhost', name: 'reins' },
    // A random id: with the same one a new key would replace the old one in the store.
    user: { id: crypto.getRandomValues(new Uint8Array(16)), name: `reins ${r.name}`, displayName: `reins ${r.name}` },
    pubKeyCredParams: [{ type: 'public-key', alg: -7 }, { type: 'public-key', alg: -257 }],
    authenticatorSelection: { authenticatorAttachment: 'platform', userVerification: 'required', residentKey: 'preferred' },
    excludeCredentials: descriptors(r.known),
    attestation: 'none',
    timeout: 120_000,
  }
}

export function getOptions(r: KeyRequest): PublicKeyCredentialRequestOptions {
  return { challenge: fromBase64Url(r.challenge), rpId: 'localhost', allowCredentials: descriptors(r.known), userVerification: 'required', timeout: 120_000 }
}

/** Asks the browser for the key or the signature. `print` is the fingerprint of a new key. */
export async function answer(r: KeyRequest, credentials: Pick<CredentialsContainer, 'create' | 'get'>): Promise<{ result: KeyResult; print: string | null }> {
  if (r.kind === 'add') {
    const made = (await credentials.create({ publicKey: createOptions(r) })) as PublicKeyCredential
    const response = made.response as AuthenticatorAttestationResponse
    const key = response.getPublicKey()
    if (!key) throw new DOMException('The browser gave no public key', 'NotSupportedError')
    return {
      result: {
        id: r.id, credential: made.id, algorithm: response.getPublicKeyAlgorithm(), public_key: toBase64Url(key),
        client_data: toBase64Url(response.clientDataJSON), authenticator_data: toBase64Url(response.getAuthenticatorData()),
      },
      print: await fingerprint(key),
    }
  }
  const used = (await credentials.get({ publicKey: getOptions(r) })) as PublicKeyCredential
  const response = used.response as AuthenticatorAssertionResponse
  return {
    result: {
      id: r.id, credential: used.id, client_data: toBase64Url(response.clientDataJSON),
      authenticator_data: toBase64Url(response.authenticatorData), signature: toBase64Url(response.signature),
    },
    print: null,
  }
}

const reasons: Record<string, string> = {
  NotAllowedError: 'The window was closed, the time was over, or the fingerprint or password was not accepted. You can try again.',
  InvalidStateError: 'This computer already has one of your passkeys for reins.',
  NotSupportedError: 'This browser or computer cannot make the kind of key that is needed.',
  SecurityError: 'A passkey for reins works only on the address localhost.',
  ConstraintError: 'This computer cannot verify you: set up a fingerprint, a face or a password for passkeys first.',
}

export function explain(error: unknown): string {
  const name = error instanceof Error ? error.name : ''
  return (Object.hasOwn(reasons, name) ? reasons[name] : undefined) ?? `The browser says: ${error instanceof Error ? `${name}: ${error.message}` : String(error)}`
}

/** Hands the result to the terminal. Null when it was taken, else why not. */
export async function handOver(result: KeyResult, post: (body: string) => Promise<Response>): Promise<string | null> {
  try {
    const response = await post(JSON.stringify(result))
    return response.ok ? null : (await response.text()).trim() || `The command answered with ${response.status}.`
  } catch {
    return 'The command in the terminal does not answer. Is it still running?'
  }
}
