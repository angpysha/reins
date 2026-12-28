// The requests that belong to an answer (spec 022 step 3). The dashboard gives out what is read and opens a window; only that
// window, at an address of its own, takes the signature.

import type { ReviewComment, ReviewPart } from '../api/types'
import { explain, fromBase64Url, toBase64Url } from './passkey'

export interface ReviewDoc {
  round: number
  open: boolean
  /** Why it takes no answer; `` when it does. */
  closed: string
  /** Stands for all that is shown; it goes back with the answer. */
  seen: string
  /** Stands for the changes and their numbers alone; an answer does not alter it. */
  changes: string
  verdict: string | null
  verdict_from: string | null
  verdict_problem: string | null
  verdict_back: string | null
  verdict_new_round: string | null
  repos: { id: string; path: string }[]
  /** The marked files first, the destructive ones before the others. */
  parts: ReviewPart[]
  marks: { looked: boolean; notes: string[] }
  comments: ReviewComment[]
  /** Of the answer that is stored: the numbers of the files that only “rest ok” approved. */
  by_rest: number[]
  /** The stored answer goes on from an earlier one to this round, which had unread files. */
  went_on: boolean
  /** What was asked for in the round before, with what the fix says. */
  earlier: { round: number; comments: ReviewComment[] } | null
  /** What became of the files since the last answer. Null: nobody answered before, or this round takes no answer. */
  since: Since | null
  notes: string[]
}

export interface Since {
  round: number
  /** How that answer was given, in words. */
  answered: string
  /** Why something is not compared. */
  problems: string[]
  files: SinceFile[]
}

export interface SinceFile {
  /** That of the round; a file that is not in it any more has one after its last. */
  number: number
  path: string
  repo: string
  /**
   * `restored`: deleted then, there again now. `new`: not in that round. `not_shown`: it changed where no diff looks. `back`: as it
   * was before the whole change. `unlisted`: not in this round either, and not as it was. `unknown`: none of these is certain.
   */
  state: 'same' | 'changed' | 'deleted' | 'restored' | 'new' | 'not_shown' | 'back' | 'unlisted' | 'unknown'
  /** The difference can be read. */
  shown: boolean
  note: string
  /** The same file under another name, as git takes it; `` when there is none. */
  other: string
  /** The whole change is what to look at first. */
  whole: boolean
  /** What that answer says of the file when it is no `ok` of its own, as a sentence; `` else. */
  said: string
}

/** What a panel shows of a file. */
export type View = 'since' | 'whole'

/** A file that is in both rounds and not the same: there is something to compare. */
export const hasSwitch = (f: SinceFile | undefined): boolean => f !== undefined && f.shown && ['changed', 'deleted', 'restored'].includes(f.state)

/** What happened to a file since the answer to `round`, in words. */
export function sinceText(round: number, { state, note, other }: SinceFile): string {
  const renamed = other && `, or renamed to ${other}`
  const said = {
    same: `Not changed since your answer to round ${round}`,
    changed: `Changed since your answer to round ${round}`,
    deleted: `Deleted since your answer to round ${round}${renamed}`,
    restored: `It was deleted in round ${round} and is there again`,
    new: `New in this round: ${other ? `it looks like ${other} under a new name` : `it was not in round ${round}`}`,
    not_shown: `Changed since your answer to round ${round}, but the difference does not show it`,
    unlisted: 'Not in this round, and not as before the change',
    back: `Back as it was before the change${renamed}`,
    unknown: `Not compared with round ${round}`,
  }[state]
  return `${said}${note && `: ${note}`}.`
}

export type Shown = 'text' | 'binary' | 'too_large' | 'none'

export interface Change {
  number: number
  path: string
  kind: Shown
  why: string
  patch: string | null
}

export interface GateDoc {
  gate: string
  question: string
  options: string[]
  answered: string | null
  seen: string
  files: { number: number; path: string }[]
  /** What the steps before the gate handed over and `files` does not have. */
  not_listed: { step: string; path: string }[]
  /** Steps whose record could not be read: what they handed over is not known. */
  not_read: string[]
}

export interface GateFile {
  number: number
  path: string
  kind: Shown
  why: string
  content: string | null
}

/** A diagram a human asked for, with what `reins` says of it. All of it but `says`, `faults` and `warning` is the text of an agent. */
export interface Diagram {
  /** 0: the files in the folder that are none by their name. */
  number: number
  request: string
  /** `round 3` or `gate approve-plan`. */
  about: string
  at: string
  /** Its name, and its path in the workspace; `` when there is none to open. */
  file: string
  path: string
  says: string[]
  /** How it breaks its form. */
  faults: string[]
  /** What an editor may do with it; `` for nothing that was found. */
  warning: string
  /** Those whose place is not there come first. */
  parts: { name: string; place: string; exists: boolean; line: string; why: string }[]
  left_out: string[]
  source: string
}

export interface OpenedWindow {
  port: number
  expires: string
  /** Whether the server could open it in the browser of the human; only when it was asked to. */
  in_browser?: boolean
}

export interface SigningWindow {
  state: 'waiting' | 'storing' | 'done' | 'refused' | 'closed'
  /** Why the last signature was not taken yet. */
  problem: string
  lines: string[]
  /** The words for the agent, when it has something to do. */
  chat: string | null
  /** What is signed. */
  text: string
  /** The passkeys that may sign. */
  known: string[]
  expires: string
  kind: 'review' | 'gate'
  question: string
  workspace: string
  session: string
  verdict: string
  gate?: string | undefined
  round?: number | undefined
  files?: { changes: number; marked: number; ok: number; rest: number; kept: number; unread: number } | undefined
  comments?: { id: string; kind: string; place: string; text: string }[] | undefined
  /** What no diff shows. */
  notes?: string[] | undefined
  /** The approval looks hurried beside the pace of this human: why, and at most three places to read. It changes nothing else. */
  hurried?: { why: string; places: { path: string; why: string }[] } | undefined
  /** Asked for by the page in the pane of the desktop app, where an agent can click too. */
  from_app?: boolean | undefined
  /** The windows from there that were closed without an answer in the last minutes. */
  closed_before?: string[] | undefined
  /** The address of the dashboard that asked, and its id of the workspace. */
  dashboard?: string | undefined
  workspace_id?: string | undefined
}

export type Got<T> = { ok: true; value: T } | { ok: false; why: string; status: number }

type Get = (url: string) => Promise<Response>
type Post = (url: string, body: string) => Promise<Response>

export const get: Get = (url) => fetch(url, { cache: 'no-store' })
export const post: Post = (url, body) => fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body })

const noAnswer = 'The dashboard does not answer. Is it still running?'

async function read<T>(response: Promise<Response>): Promise<Got<T>> {
  try {
    const r = await response
    if (!r.ok) return { ok: false, why: (await r.text()).trim() || `The server answered ${r.status}`, status: r.status }
    return { ok: true, value: (await r.json()) as T }
  } catch {
    return { ok: false, why: noAnswer, status: 0 }
  }
}

export const getJson = <T>(from: Get, path: string, query: Record<string, string>): Promise<Got<T>> => read<T>(from(`${path}?${new URLSearchParams(query)}`))

/** What reads the changes and the files of a round. The server gives them out only for the `changes` the list came with. */
export function reviewReaders(from: Get, workspace: string, session: string, { round, changes }: Pick<ReviewDoc, 'round' | 'changes'>) {
  const at = (part: number) => ({ workspace, session, round: `${round}`, part: `${part}`, changes })
  return {
    load: (part: number, view: 'whole' | 'since') => getJson<Change>(from, '/api/review/change', { ...at(part), ...(view === 'since' && { view }) }),
    /** The whole file, to be rendered. */
    loadFile: (part: number) => getJson<GateFile>(from, '/api/review/file', at(part)),
  }
}

export type Ask = { workspace: string; session: string; seen: string } & ({ round: number; answer: string } | { gate: string; verdict: string })

/** The browser pane of the desktop app. An agent of the chat can change the page there. This is a help and no guard. */
export const inPane = (userAgent: string) => /\bClaude\/\d/.test(userAgent)

/** `ownBrowser`: the server opens the window, in the browser of the human. */
export async function askWindow(to: Post, ask: Ask, ownBrowser = false): Promise<Got<OpenedWindow>> {
  const got = await read<OpenedWindow>(to('/api/window', JSON.stringify({ ...ask, ...(ownBrowser && { own_browser: true }) })))
  // The number becomes an address.
  return got.ok && !Number.isInteger(got.value.port) ? { ok: false, why: 'The dashboard named no window', status: 0 } : got
}

/** Marks an item of the queue as put off. Null when it is marked, else why not. */
export async function putOff(to: Post, later: { item: string; until: string; note: string }): Promise<string | null> {
  const { item, until, note } = later
  const got = await read(to('/api/later', JSON.stringify({ item, ...(until && { until }), ...(note.trim() && { note: note.trim() }) })))
  return got.ok ? null : got.why
}

/** A passkey belongs to `localhost`, so the window works at no other name. */
export const windowUrl = (port: number) => `http://localhost:${port}/#/sign`

export type SigningDesk = { state: 'loading' } | { state: 'none' } | { state: 'lost' } | { state: 'open'; window: SigningWindow }

export async function readWindow(from: Get): Promise<SigningDesk> {
  const got = await read<SigningWindow>(from('/api/answer'))
  if (got.ok) return { state: 'open', window: got.value }
  return got.status === 404 ? { state: 'none' } : { state: 'lost' }
}

/** Signs the text that is on screen: its hash is made here, from that text. Null when the signature was taken, else why not. */
export async function signWindow(w: SigningWindow, credentials: Pick<CredentialsContainer, 'get'>, to: Post): Promise<string | null> {
  let body: string
  try {
    const challenge = new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(w.text)))
    const used = (await credentials.get({
      publicKey: {
        challenge, rpId: 'localhost', userVerification: 'required', timeout: 120_000,
        allowCredentials: w.known.map((id) => ({ type: 'public-key', id: fromBase64Url(id) })),
      },
    })) as PublicKeyCredential
    const r = used.response as AuthenticatorAssertionResponse
    body = JSON.stringify({ credential: used.id, client_data: toBase64Url(r.clientDataJSON), authenticator_data: toBase64Url(r.authenticatorData), signature: toBase64Url(r.signature) })
  } catch (error) {
    return explain(error)
  }
  const got = await read(to('/api/answer', body))
  return got.ok ? null : got.why
}
