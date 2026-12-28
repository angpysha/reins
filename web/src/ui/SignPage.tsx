import { useEffect, useState } from 'react'
import type { ReactNode } from 'react'
import { get, post, readWindow, signWindow } from '../lib/answer'
import type { SigningDesk, SigningWindow } from '../lib/answer'
import { formatRoute } from '../lib/route'
import { verdictState } from '../lib/status'
import { Clock, Tally, Text } from './AnswerPage'
import { Button, Command, PageTitle, Plain, Problems, Section, StatusPill, card, focusRing, muted, wrap } from './kit'
import { IconLogo } from './icons'

const POLL_MS = 2_000

/** The window that takes one signature, at an address of its own (spec 022 step 3). */
export function SignPage() {
  const [desk, setDesk] = useState<SigningDesk>({ state: 'loading' })
  const [why, setWhy] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const over = desk.state === 'none' || (desk.state === 'open' && ['done', 'refused', 'closed'].includes(desk.window.state))
  useEffect(() => {
    document.title = 'Sign · reins'
  }, [])
  useEffect(() => {
    if (over) return
    let stopped = false
    let timer: ReturnType<typeof setTimeout>
    const read = async () => {
      const next = await readWindow(get)
      if (stopped) return
      setDesk(next)
      timer = setTimeout(() => void read(), POLL_MS)
    }
    void read()
    return () => {
      stopped = true
      clearTimeout(timer)
    }
  }, [over])
  const onSign = async () => {
    if (desk.state !== 'open') return
    setBusy(true)
    setWhy(null)
    setWhy(await signWindow(desk.window, navigator.credentials, post))
    setDesk(await readWindow(get))
    setBusy(false)
  }
  const onClose = async () => {
    await post('/api/answer/close', '{}').catch(() => undefined)
    setDesk(await readWindow(get))
  }
  return <SignView desk={desk} why={why} busy={busy} onSign={() => void onSign()} onClose={() => void onClose()} />
}

export function SignView({ desk, why, busy, onSign, onClose }: { desk: SigningDesk; why: string | null; busy: boolean; onSign: () => void; onClose: () => void }) {
  return (
    <div className="min-h-screen font-sans">
      <header className="border-b border-zinc-200 bg-white dark:border-zinc-800 dark:bg-zinc-950">
        <p className="mx-auto flex h-12 max-w-3xl items-center gap-1.5 px-4 font-semibold tracking-tight">
          <span className="grid size-6 place-items-center rounded-md bg-indigo-600 text-white"><IconLogo size={14} /></span>
          reins <span className={`text-sm font-normal ${muted}`}>signs one answer</span>
        </p>
      </header>
      <main className="mx-auto max-w-3xl px-4 pt-6 pb-16">
        {desk.state === 'open' ? (
          <Window w={desk.window} why={why} busy={busy} onSign={onSign} onClose={onClose} />
        ) : (
          <>
            <PageTitle>{desk.state === 'loading' ? 'Reading…' : 'Nothing to sign here'}</PageTitle>
            {desk.state === 'none' && <p className="mt-2 text-sm">This address takes no signature. Open the answer in the dashboard and choose Sign there.</p>}
            {desk.state === 'lost' && (
              <p className="mt-2 text-sm">
                This window is gone: its time is over, or the dashboard was ended. Look at the item in the dashboard: it says whether the answer was recorded. If not, your draft is kept there and Sign opens a new window.
              </p>
            )}
          </>
        )}
      </main>
    </div>
  )
}

function Window({ w, why, busy, onSign, onClose }: { w: SigningWindow; why: string | null; busy: boolean; onSign: () => void; onClose: () => void }) {
  const waits = w.state === 'waiting'
  const problem = why ?? (w.problem || null)
  return (
    <>
      <PageTitle>{lines(w.question)}</PageTitle>
      <p className={`mt-1 text-sm ${muted} ${wrap}`}>{w.workspace} / {w.session}</p>
      <div role="status">
        <Result w={w} />
      </div>
      {waits && w.from_app && <p role="note" className={`mt-4 p-4 text-sm ${card}`}>Asked for from the Claude app. If it was not you, close it: nothing is stored.</p>}
      {waits && <Problems title="Closed before this one" items={(w.closed_before ?? []).map((l) => <Plain text={l} />)} />}
      <Problems title="What you should know" items={(w.notes ?? []).map((n) => <Plain text={n} />)} />
      <Section id="said" title={waits || w.state === 'storing' ? 'What you sign' : 'What was asked'}>
        <div className={`space-y-4 p-4 text-sm ${card}`}>
          {w.kind === 'gate' ? (
            <p className={wrap}>Gate <span className="font-mono">{w.gate}</span><br />Your answer: <strong className="text-base font-semibold">{w.verdict}</strong></p>
          ) : (
            <>
              <p className="flex flex-wrap items-center gap-2">Your answer: <StatusPill status={verdictState(w.verdict)} /></p>
              {w.files && <Tally {...w.files} />}
              {w.comments && w.comments.length > 0 && (
                <ul className="space-y-2">
                  {w.comments.map((c) => (
                    <li key={c.id} className={wrap}>
                      <span className="font-medium">{c.id}, {c.kind}</span> <span className="font-mono text-xs"><Plain text={c.place} /></span>
                      <br /><Plain text={c.text} />
                    </li>
                  ))}
                </ul>
              )}
            </>
          )}
          <div>
            <p className={`mb-1 ${muted}`}>The text that is signed:</p>
            <Text text={w.text} />
          </div>
        </div>
      </Section>
      {(waits || w.state === 'storing') && (
        <div className="mt-6 space-y-3 text-sm">
          {w.hurried && <Hurried w={w} {...w.hurried} />}
          <p className="flex flex-wrap gap-3">
            <Button primary disabled={busy || !waits} onClick={onSign}>{!waits ? 'Storing…' : busy ? 'Waiting for you…' : 'Sign with your passkey'}</Button>
            {waits && <Button disabled={busy} onClick={onClose}>Close without an answer</Button>}
          </p>
          {waits && <p className={muted}>This window waits until <Clock at={w.expires} />. Nothing is stored before you sign.</p>}
          <div role="alert">{problem !== null && <Problems title="Not signed yet" items={rows(problem)} />}</div>
        </div>
      )}
    </>
  )
}

/** Said once, beside the button, which stays as it is (spec 022 FR-031). The links lead to what the dashboard has already. */
function Hurried({ w, why, places }: { w: SigningWindow } & NonNullable<SigningWindow['hurried']>) {
  const { dashboard, workspace_id: workspace, session, round } = w
  const link = (hash: string, words: string) =>
    dashboard ? <a href={`${dashboard}/${hash}`} className={`rounded-sm text-indigo-700 underline underline-offset-2 dark:text-indigo-400 ${focusRing}`}>{words}</a> : words
  return (
    <div role="note" className={`space-y-1 p-4 ${card} ${wrap}`}>
      <p><span className="font-medium">This approval looks hurried:</span> {why}. You can sign it all the same.</p>
      <p>Worth reading:</p>
      <ul className="list-disc space-y-1 pl-5">
        {places.map((p) => <li key={p.path}><span className="font-mono text-xs"><Plain text={p.path} /></span>: <Plain text={p.why} /></li>)}
      </ul>
      <p>
        {w.kind === 'review' && workspace !== undefined && round !== undefined && <>{link(formatRoute({ kind: 'review', workspace, session, round }), 'Leaving files unread')} or </>}
        {link('#/', w.kind === 'review' && workspace !== undefined ? 'putting it off' : 'Putting it off')} is an honest answer too.
      </p>
    </div>
  )
}

const rows = (text: string): ReactNode[] => text.split('\n').map((l) => <Plain text={l} />)
const lines = (text: string) => <Plain text={text} />

function Result({ w }: { w: SigningWindow }) {
  if (w.state === 'done') {
    return (
      <div className={`mt-4 space-y-3 p-4 text-sm ${card}`}>
        <p><StatusPill status={{ label: 'Recorded', tone: 'good', icon: 'check' }} /></p>
        <ul className={`space-y-1 ${wrap}`}>{w.lines.flatMap((l) => l.split('\n')).map((l, i) => <li key={i}><Plain text={l} /></li>)}</ul>
        {w.chat !== null ? (
          <div className="space-y-1.5">
            <p>The agent does not notice this by itself. Send this in the chat of the session:</p>
            <Command command={w.chat} what="message" />
          </div>
        ) : (
          <p>Nothing has to be sent in the chat.</p>
        )}
        <p className={muted}>You can close this tab; the dashboard is in the other one.</p>
      </div>
    )
  }
  if (w.state === 'refused' || w.state === 'closed') {
    return (
      <>
        <Problems title="Nothing was stored" items={w.state === 'closed' ? ['This window was closed without an answer.'] : w.lines.flatMap(rows)} />
        <p className="mt-3 text-sm">Go back to the tab of the dashboard: your draft is kept there, and Sign opens a new window.</p>
      </>
    )
  }
  return null
}
