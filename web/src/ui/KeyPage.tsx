import { useEffect, useState } from 'react'
import type { ReactNode } from 'react'
import type { Hub, SigningKey } from '../api/types'
import * as commands from '../lib/command'
import { answer, explain, handOver, readDesk } from '../lib/passkey'
import type { KeyDesk, KeyRequest } from '../lib/passkey'
import { Command, Empty, PageTitle, Section, Table, Time, card, focusRing, muted, wrap } from './kit'

const POLL_MS = 2_000

/** The keys that sign the human's answers, and the step in the browser that a passkey needs (spec 022). */
export function KeyPage({ hub, live }: { hub: Hub | null; live: boolean }) {
  return (
    <>
      <PageTitle>Your keys</PageTitle>
      <p className={`mt-1 max-w-3xl text-sm ${muted}`}>
        A key proves that an answer is yours. Keys are added and removed only by you, in a terminal; this page does the one step that needs a browser.
      </p>
      {live && <Desk />}
      <KeyList keys={hub?.keys ?? null} />
    </>
  )
}

function Desk() {
  const [desk, setDesk] = useState<KeyDesk>({ state: 'loading' })
  useEffect(() => {
    let stopped = false
    let timer: ReturnType<typeof setTimeout>
    const read = async () => {
      const next = await readDesk(() => fetch('/api/key', { cache: 'no-store' }))
      if (stopped) return
      setDesk(next)
      timer = setTimeout(() => void read(), POLL_MS)
    }
    void read()
    return () => {
      stopped = true
      clearTimeout(timer)
    }
  }, [])
  // What was handed over stays on screen until the terminal asks for something else.
  const [last, setLast] = useState<KeyRequest | null>(null)
  const open = desk.state === 'open' ? desk.request : null
  useEffect(() => {
    if (open && open.id !== last?.id) setLast(open)
  }, [open, last])
  const shown = open ?? last
  if (shown) return <Ask key={shown.id} request={shown} waits={open !== null} />
  return desk.state === 'loading' ? null : <DeskState desk={desk} here={location} />
}

/** What is said while nothing is asked. */
export function DeskState({ desk, here }: { desk: Exclude<KeyDesk, { state: 'loading' }>; here: { hostname: string; port: string } }) {
  let text: ReactNode
  if (here.hostname !== 'localhost') {
    text = <>A passkey belongs to the address localhost. Open <span className="font-mono">http://localhost:{here.port}/#/key</span> instead.</>
  } else if (desk.state === 'open') text = 'Nothing is asked now. Go on in the terminal.'
  else {
    return (
      <Box title="Add a passkey">
        <p>Run this in a terminal of your own and open the address it shows: it is another one each time. This page can stay open.</p>
        <Command command={commands.keyAddPasskey} />
      </Box>
    )
  }
  return <Box title="The terminal"><p className={wrap}>{text}</p></Box>
}

type Progress = { state: 'ready' | 'busy' } | { state: 'sent'; print: string | null } | { state: 'failed'; why: string }

function Ask({ request, waits }: { request: KeyRequest; waits: boolean }) {
  const [progress, setProgress] = useState<Progress>({ state: 'ready' })
  const go = async () => {
    setProgress({ state: 'busy' })
    try {
      const { result, print } = await answer(request, navigator.credentials)
      const post = (body: string) => fetch('/api/key', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body })
      const why = await handOver(result, post)
      setProgress(why === null ? { state: 'sent', print } : { state: 'failed', why })
    } catch (error) {
      setProgress({ state: 'failed', why: explain(error) })
    }
  }
  return <AskView request={request} waits={waits} progress={progress} onGo={() => void go()} />
}

export function AskView({ request, waits, progress, onGo }: { request: KeyRequest; waits: boolean; progress: Progress; onGo: () => void }) {
  const add = request.kind === 'add'
  return (
    <Box title={add ? `Make the passkey ${request.name}` : 'Sign with your passkey'}>
      {add ? (
        <p>
          Your computer asks for your fingerprint, face or password. Choose Apple Passwords, Windows Hello or a key that stays on this computer: a passkey in another password manager is refused.
        </p>
      ) : (
        <>
          <p>This is what you sign. It must be the same text as in your terminal.</p>
          <pre className={`overflow-x-auto rounded-md bg-zinc-100 p-3 font-mono text-xs whitespace-pre-wrap dark:bg-zinc-800 ${wrap}`}>{request.text}</pre>
        </>
      )}
      {progress.state !== 'sent' && waits && (
        <button
          type="button"
          onClick={onGo}
          disabled={progress.state === 'busy'}
          className={`h-9 rounded-md bg-indigo-600 px-4 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60 ${focusRing}`}
        >
          {progress.state === 'busy' ? 'Waiting for you…' : add ? 'Make the passkey' : 'Sign'}
        </button>
      )}
      <div role="status">
        {progress.state === 'sent' && progress.print !== null && (
          <p>
            Go on in the terminal. It shows a fingerprint of the new key and asks you: answer yes only when it is <strong className="font-mono font-semibold whitespace-nowrap">{progress.print}</strong>.
          </p>
        )}
        {progress.state === 'sent' && progress.print === null && <p>Signed. Go on in the terminal.</p>}
        {progress.state === 'failed' && <p className={`text-rose-700 dark:text-rose-300 ${wrap}`}>{progress.why}</p>}
        {progress.state !== 'sent' && !waits && <p>The terminal does not wait for this any more.</p>}
      </div>
    </Box>
  )
}

function Box({ title, children }: { title: string; children: ReactNode }) {
  return (
    <Section id="desk" title={title}>
      <div className={`max-w-3xl space-y-3 p-4 text-sm ${card}`}>{children}</div>
    </Section>
  )
}

const kinds: Record<string, string> = { ssh_key: 'SSH key', passkey: 'Passkey' }

export function KeyList({ keys }: { keys: SigningKey[] | null }) {
  if (keys === null) return null
  return (
    <Section id="keys" title="Keys that sign your answers" note={keys.length > 0 && 'When one of them is not yours, remove all of them in a terminal and add yours again.'}>
      {keys.length === 0 ? (
        <Empty>There is no key yet. An answer in the chat counts as before.</Empty>
      ) : (
        <Table label="Keys" head={['Name', 'Kind', 'Added', 'Where it is kept', 'Fingerprint']}>
          {keys.map((k) => (
            <tr key={k.name} className="border-t border-zinc-200 align-top dark:border-zinc-800">
              <td className={`px-3 py-2 pl-4 font-medium ${wrap}`}>{k.name}</td>
              <td className="px-3 py-2">{kinds[k.kind] ?? k.kind}</td>
              <td className="px-3 py-2"><Time at={k.added} /></td>
              <td className={`px-3 py-2 ${wrap}`}>{k.store}</td>
              <td className={`px-3 py-2 pr-4 font-mono text-xs ${wrap}`}>{k.fingerprint}</td>
            </tr>
          ))}
        </Table>
      )}
      {keys.length > 0 && <div className="mt-3"><Command command={commands.keyReset} /></div>}
    </Section>
  )
}
