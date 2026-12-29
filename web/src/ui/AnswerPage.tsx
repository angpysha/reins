import { useCallback, useContext, useEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react'
import type { ComponentProps, KeyboardEvent, MouseEvent, PointerEvent, ReactNode } from 'react'
import type { Hub, ReviewComment, ReviewPart, Workspace } from '../api/types'
import { askWindow, get, getJson, hasSwitch, inPane, post, reviewReaders, sinceText, windowUrl } from '../lib/answer'
import type { Ask, Change, Diagram, GateDoc, GateFile, Got, OpenedWindow, ReviewDoc, SinceFile, View } from '../lib/answer'
import * as commands from '../lib/command'
import { readPatch } from '../lib/diff'
import type { DiffRow, Hunk } from '../lib/diff'
import {
  answerText, changeDraft, draftName, draftText, drafted, faults, isKept, isStored, linesOf, newer, olderDrafts, onDrafts, oneLine, rawDraft, readDraft, removeComment, removeDraft, setComment, settleDraft, stateIn,
  toggleOk, toggleRest, toggleUnread,
} from '../lib/draft'
import type { Draft, DraftComment } from '../lib/draft'
import { folderOf } from '../lib/hub'
import { MAX_ROWS, awaited, firstRows, holds, isShort, lineFor, nameOf, placeOf, rowCount, spanOf, startOf, textOfLines } from '../lib/lines'
import { isMarkdown, linesIn, marksOf, spotsOf, view as renderedView } from '../lib/rendered'
import { draftState, markState, partState, verdictState } from '../lib/status'
import type { StatusView } from '../lib/status'
import { plural } from '../lib/time'
import { ServerContext } from '../state/browser'
import { Button, Command, Empty, PageTitle, PillButton, Plain, Problems, Section, StatusPill, TextButton, card, field, focusRing, muted, wrap } from './kit'
import { AskDiagram, DiagramList } from './Diagrams'
import type { AskedAt } from './Diagrams'
import { DOUBLE_CLICK_MS, NotRendered, Rendered } from './Rendered'
import { AskedFor, CommentList, VerdictProblem, upperFirst } from './shared'

// Spec 022 step 3: what waits is read and answered on one page. Nothing is answered here: “Sign” opens a window at an address
// of its own, and only a signature that is made there counts.

const hasPasskey = (hub: Hub) => hub.keys?.some((k) => k.kind === 'passkey') ?? false

/** Reads a document of an answer, again when `version` changes and when the page is looked at again. */
function useDoc<T>(path: string, query: Record<string, string>, version: string): Got<T> | null {
  const [got, setGot] = useState<Got<T> | null>(null)
  const { live } = useContext(ServerContext)
  const asked = JSON.stringify(query)
  useEffect(() => {
    if (!live) return
    let stopped = false
    let last = 0
    const read = async () => {
      const mine = ++last
      const next = await getJson<T>(get, path, JSON.parse(asked) as Record<string, string>)
      // What is on screen stays when the server is away for a moment.
      if (!stopped && mine === last) setGot((before) => (!next.ok && next.status === 0 && before?.ok ? before : next))
    }
    const onShow = () => {
      if (document.visibilityState === 'visible') void read()
    }
    void read()
    document.addEventListener('visibilitychange', onShow)
    window.addEventListener('focus', onShow)
    return () => {
      stopped = true
      document.removeEventListener('visibilitychange', onShow)
      window.removeEventListener('focus', onShow)
    }
  }, [path, asked, version, live])
  return got
}

/** The diagrams of a session. A new one is no change of the session, so it is there when the page is looked at again. */
function Diagrams({ workspace, session }: { workspace: Workspace; session: string }) {
  const got = useDoc<{ diagrams: Diagram[] }>('/api/diagrams', { workspace: workspace.id, session }, workspace.sessions.find((s) => s.session === session)?.updated_at ?? '')
  return <DiagramList got={got} session={session} folder={folderOf(workspace, session)} />
}

interface Signing {
  opened: OpenedWindow | null
  problem: string | null
  busy: boolean
  pane: boolean
}

const pane = inPane(navigator.userAgent)

/** Asks for a window and opens it. The tab is made at the click, since a browser blocks one that comes later. */
function useSigning(): Signing & { sign: (ask: Ask) => void } {
  const [state, setState] = useState<Omit<Signing, 'pane'>>({ opened: null, problem: null, busy: false })
  const sign = useCallback((ask: Ask) => {
    const tab = pane ? null : window.open('', '_blank')
    if (tab) tab.opener = null
    setState({ opened: null, problem: null, busy: true })
    void askWindow(post, ask, pane).then((got) => {
      if (got.ok && tab) tab.location.href = windowUrl(got.value.port)
      else tab?.close()
      setState(got.ok ? { opened: got.value, problem: null, busy: false } : { opened: null, problem: got.why, busy: false })
    })
  }, [])
  return { ...state, pane, sign }
}

const Waits = ({ got }: { got: Got<unknown> | null }) =>
  got === null ? <p className={`text-sm ${muted}`}>Reading…</p> : got.ok ? null : <Problems title="It cannot be shown" items={[got.why]} />

function SavedPage({ children }: { children: ReactNode }) {
  return (
    <>
      <PageTitle>Answer</PageTitle>
      <div className={`mt-4 max-w-3xl space-y-3 p-4 text-sm ${card}`}>
        <p>This page is a saved copy without a server, so nothing can be read or signed here. In a terminal:</p>
        {children}
      </div>
    </>
  )
}

// ---------------------------------------------------------------------------
// Review
// ---------------------------------------------------------------------------

export function ReviewAnswer({ hub, workspace, session, round }: { hub: Hub; workspace: Workspace; session: string; round: number }) {
  const { live } = useContext(ServerContext)
  const now = workspace.sessions.find((s) => s.session === session)
  const got = useDoc<ReviewDoc>('/api/review', { workspace: workspace.id, session, round: `${round}` }, JSON.stringify([now?.updated_at, now?.review?.round, now?.review?.verdict]))
  const { sign, ...signing } = useSigning()
  const doc = got?.ok ? got.value : null
  const name = draftName(workspace.id, session, round)
  const stored = useDraft(name)
  const older = useSnapshot(() => olderDrafts(workspace.id, session, round))
  const kept = useSnapshot(() => isKept(name))
  const seen = doc?.seen
  const changes = doc?.changes
  const open = doc?.open ?? false
  // What fits to the page is only worked out here. It is written when the human changes something.
  const { draft, dropped } = useMemo(() => newer(stored, seen ?? '', open), [stored, seen, open])
  const onDraft = useCallback((change: (d: Draft) => Draft) => changeDraft(name, seen ?? '', open, change, doc?.parts.filter((p) => p.state === 'approved').map((p) => p.path)), [name, seen, open, doc])
  useEffect(() => {
    if (doc) settleDraft(name, doc)
  }, [name, doc])

  const readers = useMemo(() => reviewReaders(get, workspace.id, session, { round, changes: changes ?? '' }), [workspace.id, session, round, changes])
  const list = commands.reviewParts(session)
  if (!live) return <SavedPage>{list && <Command command={list} folder={folderOf(workspace, session)} />}</SavedPage>
  if (!doc) return <><PageTitle>Review, round {round}</PageTitle><div className="mt-4"><Waits got={got} /></div></>
  return (
    <>
      <ReviewView
        {...signing}
        doc={doc}
        draft={draft}
        dropped={dropped}
        older={older !== '' && older.split(' ').map((r) => <OlderDraft key={r} workspace={workspace.id} session={session} round={Number(r)} />)}
        commands={!hasPasskey(hub)}
        session={session}
        folder={folderOf(workspace, session)}
        diagrams={<Diagrams workspace={workspace} session={session} />}
        {...readers}
        onDraft={onDraft}
        onDelete={() => removeDraft(name)}
        onSign={() => sign({ workspace: workspace.id, session, round, answer: answerText(doc.parts, draft), seen: doc.seen })}
      />
      {!kept && <Problems title="Your draft is not kept" items={['This browser stores nothing for this page: the draft is gone when you leave it.']} />}
    </>
  )
}

const useSnapshot = <T extends string | boolean | null>(read: () => T): T => useSyncExternalStore(onDrafts, read, read)

function useDraft(name: string): Draft | null {
  const raw = useSnapshot(() => rawDraft(name))
  return useMemo(() => readDraft(raw), [raw])
}

/** A draft of a round before, unless it is the answer that round holds. */
function OlderDraft({ workspace, session, round }: { workspace: string; session: string; round: number }) {
  const name = draftName(workspace, session, round)
  const draft = useDraft(name)
  const got = useDoc<ReviewDoc>('/api/review', { workspace, session, round: `${round}` }, '')
  const doc = got?.ok ? got.value : null
  useEffect(() => {
    if (doc) settleDraft(name, doc)
  }, [name, doc])
  if (!draft || got === null || (doc && isStored(doc, draft))) return null
  return <NotSent round={round} title={`Your draft of round ${round}, not sent`} draft={draft} onDelete={() => removeDraft(name)} />
}

function NotSent({ round, title, draft, onDelete }: { round: number; title: string; draft: Draft; onDelete: () => void }) {
  return (
    <Section id={`draft-${round}`} title={title} note="It stays in this browser for 30 days. The files of another round have other numbers, so it is not carried over: copy what still holds.">
      <div className="space-y-2 text-sm">
        <Command command={draftText(draft)} what="draft" />
        <p><TextButton onClick={onDelete}>Delete this draft</TextButton></p>
      </div>
    </Section>
  )
}

interface ReviewProps extends Signing {
  doc: ReviewDoc
  draft: Draft
  /** Approvals of the draft were taken out, since the files changed. */
  dropped: boolean
  /** Drafts of the rounds before. */
  older?: ReactNode
  /** What an agent drew. It belongs to no answer. */
  diagrams?: ReactNode
  /** There is no passkey: the answer is given by a command. */
  commands: boolean
  session: string
  folder: string
  load: (part: number, view: View) => Promise<Got<Change>>
  /** The whole file, to be rendered. */
  loadFile: (part: number) => Promise<Got<GateFile>>
  onDraft: (change: (d: Draft) => Draft) => void
  onDelete: () => void
  onSign: () => void
}

export function ReviewView({ doc, draft, dropped, older, diagrams, commands: byCommand, session, folder, load, loadFile, onDraft, onDelete, onSign, ...signing }: ReviewProps) {
  const marked = doc.parts.filter((p) => p.marks.length > 0)
  const groups = doc.repos.map((r) => ({ id: r.id, parts: doc.parts.filter((p) => p.marks.length === 0 && (p.repo ?? '') === r.id) })).filter((g) => g.parts.length > 0)
  const why = faults(doc.parts, draft)
  const text = answerText(doc.parts, draft)
  const command = commands.signReview(session, doc.round)
  const early = awaited(doc.parts, doc.open)
  const { since } = doc
  const listed = new Set(doc.parts.map((p) => p.path))
  const gone = since?.files.filter((f) => !listed.has(f.path)) ?? []
  // A request stands next to its file. The others, and those of a file that is listed nowhere, stand at the top.
  const asked = doc.earlier?.comments ?? []
  const askedOn = (path: string) => ({ round: doc.earlier?.round ?? 0, comments: asked.filter((c) => c.path === path) })
  const above = asked.filter((c) => !listed.has(c.path) && !gone.some((f) => f.path === c.path))
  const tally = { changes: 0, marked: 0, ok: 0, rest: 0, kept: 0, unread: 0, open: 0 }
  const waiting = doc.parts.filter((p) => p.state === 'unread').length
  for (const p of doc.parts) {
    const s = stateIn(draft, p)
    tally[s === 'change' ? 'changes' : s === 'ok' && p.marks.length > 0 ? 'marked' : s] += 1
  }
  const panel = (p: ReviewPart) => (
    <FilePanel
      key={p.path} part={p} draft={draft} open={doc.open} now={doc.round} early={early.has(p.number)} load={load} loadFile={loadFile} onDraft={onDraft}
      round={since?.round ?? 0} since={since?.files.find((f) => f.path === p.path)} asked={askedOn(p.path)}
    />
  )
  return (
    <>
      <PageTitle>Review, round {doc.round}</PageTitle>
      {!doc.open && (
        <p className={`mt-2 flex flex-wrap items-center gap-2 text-sm ${wrap}`}>
          {doc.verdict !== null && <StatusPill status={verdictState(doc.verdict)} />}
          <span>It takes no answer: {doc.closed}</span>
        </p>
      )}
      {doc.open && doc.verdict === 'unread' && (
        <p className={`mt-2 flex flex-wrap items-center gap-2 text-sm ${wrap}`}>
          <StatusPill status={verdictState(doc.verdict)} />
          <span>{waiting > 0 && `You said that you have not read ${plural(waiting, 'file')}. `}You go on here, in this same round. What you approved stays approved, and what you wrote stays in the answer.</span>
        </p>
      )}
      {since && since.answered !== '' && <p className={`mt-2 text-sm ${muted} ${wrap}`}><Plain text={`${since.answered[0]!.toUpperCase()}${since.answered.slice(1)}.`} /></p>}
      <div className="mt-2 empty:hidden"><VerdictProblem of={doc} folder={folder} /></div>
      <Problems title="What you should know" items={[...doc.notes, ...doc.marks.notes, ...(since?.problems.map((p) => `No comparison with round ${since.round}: ${p}`) ?? [])].map((n) => <Plain text={n} />)} />
      {dropped && <Problems title="The files changed since you began" items={['The approvals in your draft were taken out: they were given to what was there before. Your comments are still there.']} />}
      {older}

      {doc.earlier && above.length > 0 && (
        <Section id="earlier" title={`Asked for in round ${doc.earlier.round}`} note={above.length < asked.length ? 'What was asked for on a file stands next to that file.' : undefined}>
          <CommentList comments={above} />
        </Section>
      )}
      {doc.open && doc.parts.length > 0 && <WholeChange draft={draft} onDraft={onDraft} />}
      {marked.length > 0 && (
        <Section id="marked" title={`Marked files (${marked.length})`} note={doc.open ? 'Read these first. Each of them needs an answer of its own: “The rest is ok” does not cover them.' : undefined}>
          <ul className="space-y-3">{marked.map(panel)}</ul>
        </Section>
      )}
      {groups.map((g, i) => (
        <Section
          key={g.id} id={`files-${g.id || 'workspace'}`} title={`${g.id || (doc.repos.length > 1 ? 'Workspace folder' : marked.length > 0 ? 'Other files' : 'Files')} (${g.parts.length})`}
          note={i === 0 && doc.marks.looked && 'Not marked: no rule found anything. That does not say it is safe.'}
        >
          <ul className="space-y-3">{g.parts.map(panel)}</ul>
        </Section>
      ))}
      {since && gone.length > 0 && (
        <Section id="gone" title={`In round ${since.round} and not in this one (${gone.length})`} note={`${gone.every((f) => f.state === 'back') ? 'They need no answer.' : 'They take no answer of their own. Look first at those that are not, or not surely, as before the change.'} To say something about them, comment on the whole change.`}>
          <ul className="space-y-3">
            {gone.map((f) => <GonePanel key={f.path} file={f} round={since.round} asked={askedOn(f.path)} load={load} />)}
          </ul>
        </Section>
      )}
      {!doc.open && drafted(draft) && !isStored(doc, draft) && <NotSent round={doc.round} title="Your draft, not sent" draft={draft} onDelete={onDelete} />}
      {doc.comments.length > 0 && (
        <Section id="comments" title={doc.open ? 'What you wrote in this round' : 'Comments'}>
          <CommentList comments={doc.comments} />
        </Section>
      )}

      {diagrams}
      {doc.open && (
        <Section id="answer" title="Your answer">
          <div className={`space-y-4 p-4 text-sm ${card}`}>
            <p className="flex flex-wrap items-center gap-x-3 gap-y-2">
              <PillButton on={draft.rest} onClick={() => onDraft((d) => toggleRest(d, 'ok'))}>The rest is ok</PillButton>
              <span className={muted}>It approves every file you have not answered by itself, and the answer says so.{marked.length > 0 && ' Marked files are not among them.'}</span>
            </p>
            <p className="flex flex-wrap items-center gap-x-3 gap-y-2">
              <PillButton on={draft.restUnread} onClick={() => onDraft((d) => toggleRest(d, 'unread'))}>The rest is unread</PillButton>
              <span className={muted}>To stop here. No agent changes anything for it, the gate stays closed, and you go on with this same round.</span>
            </p>
            <Tally {...tally} />
            <div>
              <p className={`mb-1 ${muted}`}>The answer as it will be recorded:</p>
              <Text text={text} />
            </div>
            {why.length > 0 && <Problems title="Not an answer yet" items={why.map((w) => <Plain text={w} />)} />}
            {byCommand ? (
              why.length === 0 && (
                <NoPasskey>
                  {command && (
                    <>
                      <p>With an SSH key, in a terminal of your own: run the command, paste the text and end with Ctrl-D on a new line (Windows: Ctrl-Z and Enter).</p>
                      <Command command={command} folder={folder} />
                    </>
                  )}
                  <Command command={text} what="answer" />
                  <p>Or send the text as a message of its own in the chat of the session, when the list of files was shown there.</p>
                </NoPasskey>
              )
            ) : (
              <Sign {...signing} ready={why.length === 0} onSign={onSign} />
            )}
          </div>
        </Section>
      )}
    </>
  )
}

/** The files of an answer in words, as the draft and the window say it. */
export function Tally({ changes, marked, ok, rest, kept, unread }: { changes: number; marked: number; ok: number; rest: number; kept: number; unread: number }) {
  const words = [
    changes > 0 && `${plural(changes, 'file')} with changes`,
    marked > 0 && (marked === 1 ? '1 marked file, by its own ok' : `${marked} marked files, each by its own ok`),
    ok > 0 && `${ok} approved one by one`,
    rest > 0 && `${rest} only by “rest ok”`,
    kept > 0 && `${kept} approved before and not changed since`,
    unread > 0 && `${unread} unread`,
  ].filter((w) => w !== false)
  return words.length === 0 ? null : <p className={wrap}>{words.join(', ')}.</p>
}

export const Text = ({ text }: { text: string }) => (
  <pre className={`rounded-md bg-zinc-100 p-3 font-mono text-xs whitespace-pre-wrap dark:bg-zinc-800 ${wrap}`}>
    {text.split('\n').map((line, i) => <span key={i}>{i > 0 && '\n'}<Plain text={line} /></span>)}
  </pre>
)

function NoPasskey({ children }: { children: ReactNode }) {
  return (
    <div className="space-y-2">
      <p>There is no passkey that signs your answers, so this page cannot take one. To add it: <span className="font-mono text-xs">{commands.keyAddPasskey}</span>.</p>
      {children}
    </div>
  )
}

function Sign({ ready, opened, problem, busy, pane, onSign }: Signing & { ready: boolean; onSign: () => void }) {
  return (
    <div className="space-y-3">
      <p className="flex flex-wrap items-center gap-x-3 gap-y-2">
        <Button primary disabled={!ready || busy} onClick={onSign}>Sign…</Button>
        <span className={muted}>It opens a window that shows the answer again and asks for your passkey. Nothing is stored before that.</span>
      </p>
      {pane && <p>It opens in your own browser: Claude can change what this pane shows, and your passkey is probably not found here.</p>}
      <div role="status">
        {opened && pane && (
          <p className={wrap}>
            {opened.in_browser ? 'The window is open in your browser' : <>Your browser did not open. Open this address in it: <span className="font-mono text-xs">{windowUrl(opened.port)}</span>. It waits for you</>}, at most until{' '}
            <Clock at={opened.expires} />. Your draft stays here until the answer is recorded.
          </p>
        )}
        {opened && !pane && (
          <p className={wrap}>
            The window waits for you, at most until <Clock at={opened.expires} />:{' '}
            <a href={windowUrl(opened.port)} target="_blank" rel="noreferrer" className={`text-indigo-700 underline underline-offset-2 dark:text-indigo-400 ${focusRing}`}>open it</a>. Your draft stays here until the answer is recorded.
          </p>
        )}
        {problem !== null && <Problems title="No window was opened" items={problem.split('\n').map((l) => <Plain text={l} />)} />}
      </div>
    </div>
  )
}

export function Clock({ at }: { at: string }) {
  const time = new Date(at)
  return <time dateTime={at}>{Number.isNaN(time.getTime()) ? at : time.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}</time>
}

function fileState(p: ReviewPart, draft: Draft, open: boolean): StatusView {
  const s = open ? stateIn(draft, p) : 'open'
  if (s === 'change' || s === 'ok' || s === 'rest' || s === 'unread') return draftState[s]
  const state = partState(p.state)
  return p.state === 'approved' && p.approved_in !== null ? { ...state, label: `Approved in round ${p.approved_in}` } : state
}

/** Comments that belong to no file, above the files. */
function WholeChange({ draft, onDraft }: { draft: Draft; onDraft: ReviewProps['onDraft'] }) {
  const [writing, setWriting] = useState<DraftComment | null>(null)
  const comments = draft.comments.filter((c) => c.path === '')
  // as in a file: another tab can change the draft while the form is open here
  const current = writing && (comments.find((c) => c.id === writing.id) ?? writing)
  return (
    <Section id="whole-change" title="The whole change">
      <div className={`divide-y divide-zinc-200 text-sm dark:divide-zinc-800 ${card}`}>
        <div className="flex flex-wrap items-center gap-x-4 gap-y-2 px-4 py-3">
          <p className={`min-w-0 grow basis-72 ${muted}`}>
            {comments.some((c) => c.kind === 'change') ? 'The answer asks for changes, whatever the files say. Files that are ok stay approved while nothing in them changes.' : 'For what concerns the work as a whole. Every file still needs its own answer.'}
          </p>
          <span className="text-xs">
            <TextButton onClick={() => setWriting({ id: crypto.randomUUID(), kind: 'change', path: '', lines: '', text: '' })}>Comment on the whole change</TextButton>
          </span>
        </div>
        {comments.filter((c) => c.id !== writing?.id).map((c) => (
          <CommentItem key={c.id} comment={c} onEdit={() => setWriting(c)} onDelete={() => onDraft((d) => removeComment(d, c.id))} />
        ))}
        {current && (
          <div className="p-4">
            <CommentForm
              key={current.id} comment={current} line={null} removed={false} onDone={() => setWriting(null)}
              onChange={(comment) => {
                setWriting(comment)
                onDraft((d) => (comment.text.trim() ? setComment(d, comment) : removeComment(d, comment.id)))
              }}
            />
          </div>
        )}
      </div>
    </Section>
  )
}

/** What a comment is about, for a screen reader. */
const labelOf = (c: DraftComment, removed = false) => (c.path === '' ? 'the whole change' : `${c.path}, ${nameOf(c.lines, removed).toLowerCase()}`)

/** One comment that is being written. It is in the draft from the first letter, so no reload loses it. */
interface Writing {
  comment: DraftComment
  /** The line below which the form stands; null: above all lines. It stays there while the lines are edited. */
  below: number | null
  /** The line it was opened for by a click on a removed line beside it. */
  beside: string | null
}

/** Lines that were chosen in a change. Null: the file has no line left, so it is about the whole file. */
export type Pick = { from: number; upTo: number; more: boolean; removed: boolean } | null

interface Asked { round: number; comments: ReviewComment[] }

/** A view of a file that is read while `wanted`. */
function useChange<V extends string, T>(load: (part: number, view: V) => Promise<Got<T>>, number: number, view: V, wanted: boolean): Got<T> | null {
  const [got, setGot] = useState<Partial<Record<V, Got<T>>>>({})
  useEffect(() => {
    if (!wanted) return
    let stopped = false
    void load(number, view).then((next) => {
      if (!stopped) setGot((before) => ({ ...before, [view]: next }))
    })
    return () => {
      stopped = true
    }
  }, [wanted, number, view, load])
  // never one view under the name of the other
  return got[view] ?? null
}

/** A file of the last answer that this round does not list. */
function GonePanel({ file: f, round, asked, load }: { file: SinceFile; round: number; asked: Asked; load: ReviewProps['load'] }) {
  const [shown, setShown] = useState(false)
  const got = useChange(load, f.number, 'since', shown)
  return (
    <li className={`min-w-0 ${card}`}>
      <div className="flex flex-wrap items-start gap-x-4 gap-y-2 px-4 py-3">
        <div className="min-w-0 grow basis-72">
          <h3 className={`font-mono text-sm font-medium ${wrap}`}><Plain text={f.path} /></h3>
          <p className={`mt-1 text-sm ${wrap}`}><Plain text={sinceText(round, f)} /></p>
        </div>
        {f.shown && <ShowButton shown={shown} what="what was taken back" path={f.path} onClick={() => setShown(!shown)} />}
      </div>
      {asked.comments.length > 0 && <AskedFor {...asked} />}
      {shown && (
        <div className="border-t border-zinc-200 dark:border-zinc-800">
          {got?.ok ? <ChangeView change={got.value} /> : <div className="px-4 py-3"><Waits got={got} /></div>}
        </div>
      )}
    </li>
  )
}

const ShowButton = ({ shown, what, path, loud = false, onClick }: { shown: boolean; what: string; path: string; loud?: boolean; onClick: () => void }) => (
  <button
    type="button" aria-expanded={shown} aria-label={`${shown ? 'Hide' : 'Show'} ${what}: ${path}`} onClick={onClick}
    className={`h-8 rounded-full px-3 text-xs font-medium ${shown || !loud ? 'text-indigo-700 ring-1 ring-zinc-300 ring-inset hover:bg-zinc-50 dark:text-indigo-400 dark:ring-zinc-700 dark:hover:bg-zinc-800' : 'bg-indigo-600 text-white hover:bg-indigo-700'} ${focusRing}`}
  >
    {shown ? 'Hide' : 'Show'} {what}
  </button>
)

interface PanelProps {
  part: ReviewPart
  draft: Draft
  open: boolean
  /** The round on the page. */
  now: number
  /** The change is read before it is asked for, and shown when it is short. */
  early: boolean
  /** The round of the last answer, and what became of the file since. */
  round: number
  since: SinceFile | undefined
  asked: Asked
  load: ReviewProps['load']
  loadFile: ReviewProps['loadFile']
  onDraft: ReviewProps['onDraft']
}

function FilePanel({ part: p, draft, open, now, early, round, since, asked, load, loadFile, onDraft }: PanelProps) {
  const [chosen, setChosen] = useState<boolean | null>(null)
  const [picked, setPicked] = useState<View | null>(null)
  const canSwitch = hasSwitch(since)
  const view = canSwitch ? (picked ?? (since?.whole ? 'whole' : 'since')) : 'whole'
  const [writing, setWriting] = useState<Writing | null>(null)
  const [all, setAll] = useState(false)
  const [rendered, setRendered] = useState(false)
  // a line of the change a mark in the rendered text leads to
  const [goTo, setGoTo] = useState<number | null>(null)
  const panel = useRef<HTMLLIElement>(null)
  const got = useChange(load, p.number, view, chosen ?? early)
  const short = useMemo(() => got?.ok === true && isShort(got.value), [got])
  const shown = chosen ?? (early && short)

  const hunks = useMemo(() => (got?.ok && got.value.patch !== null ? readPatch(got.value.patch).hunks : []), [got])
  const file = useChange(loadFile, p.number, 'file', rendered && shown)
  const content = file?.ok ? file.value.content : null
  const page = useMemo(() => (content === null ? null : renderedView(content)), [content])
  const spots = useMemo(() => (page?.ok ? spotsOf(page.blocks) : []), [page])
  const marks = useMemo(() => (got?.ok && got.value.patch !== null ? marksOf(hunks, spots) : null), [got, hunks, spots])
  const texts = useMemo(() => textOfLines(content, hunks), [content, hunks])
  const inView = useMemo(() => {
    if (!shown) return new Set<number>()
    return rendered ? linesIn(spots) : new Set(textOfLines(null, firstRows(hunks, all ? Infinity : MAX_ROWS)).keys())
  }, [hunks, spots, rendered, shown, all])
  useEffect(() => {
    const row = goTo === null || rendered ? null : panel.current?.querySelector(`tr[data-row="${goTo}"]`)
    if (!row) return
    row.scrollIntoView({ block: 'center' })
    row.querySelector('button')?.focus({ preventScroll: true })
    setGoTo(null)
  }, [goTo, rendered, got, shown])

  // the first thing to do, but only for a file that waits
  const loud = open && p.state !== 'approved'
  const comments = draft.comments.filter((c) => c.path === p.path)
  // The draft can be changed in another tab while the form is open here; the form shows what it holds.
  const current = writing && (comments.find((c) => c.id === writing.comment.id) ?? writing.comment)
  const onPick = (pick: Pick) => {
    setChosen(true)
    if (pick?.more && writing && current?.lines) {
      const comment = { ...current, lines: spanOf(pick.from, pick.upTo, current.lines) }
      setWriting({ comment, below: placeOf(comment.lines, inView), beside: null })
      if (comment.text.trim()) onDraft((d) => setComment(d, comment))
      return
    }
    const lines = pick ? spanOf(pick.from, pick.upTo) : ''
    setWriting({ comment: { id: crypto.randomUUID(), kind: 'change', path: p.path, lines, text: '' }, below: placeOf(lines, inView), beside: pick?.removed ? lines : null })
  }
  const at: AskedAt = { number: p.number, about: `round ${now}` }
  const inLines = writing?.below != null && inView.has(writing.below) ? writing.below : null
  const form = writing && current && (
    <CommentForm
      key={current.id}
      comment={current}
      line={texts.get(parseInt(current.lines, 10)) ?? null}
      removed={writing.beside === current.lines}
      ask={at}
      onChange={(comment) => {
        setWriting({ ...writing, comment })
        onDraft((d) => (comment.text.trim() ? setComment(d, comment) : removeComment(d, comment.id)))
      }}
      onDone={() => {
        setWriting(null)
        // back to the line, for the ones who go on with the keyboard
        const at = [...panel.current!.querySelectorAll<HTMLElement>('button[data-line]')].find((b) => inLines !== null && Number(b.dataset.line) <= inLines && inLines <= Number(b.dataset.to ?? b.dataset.line))
        at?.focus({ preventScroll: true })
      }}
    />
  )
  const item = (c: DraftComment, below: number | null) => (
    <CommentItem key={c.id} comment={c} onEdit={() => setWriting({ comment: c, below, beside: null })} onDelete={() => onDraft((d) => removeComment(d, c.id))} />
  )
  // A comment stands below its line. The list above the change holds the ones that have no line in view.
  const listed: DraftComment[] = []
  const below = new Map<number, ReactNode>()
  if (open) {
    for (const c of comments) {
      if (c.id === writing?.comment.id) continue
      const at = placeOf(c.lines, inView)
      if (at === null) listed.push(c)
      else below.set(at, <>{below.get(at)}{item(c, at)}</>)
    }
    if (form && inLines !== null) below.set(inLines, <>{below.get(inLines)}<div className="p-4">{form}</div></>)
  }
  const marked = new Set([...inView].filter((n) => [...comments, ...(current ? [current] : [])].some((c) => holds(c.lines, n))))
  return (
    <li ref={panel} className={`min-w-0 ${card}`}>
      <div className="flex flex-wrap items-start gap-x-4 gap-y-2 px-4 py-3">
        <div className="min-w-0 grow basis-72">
          <h3 className={`font-mono text-sm font-medium ${wrap}`}>{p.number}. <Plain text={p.path} /></h3>
          <p className="mt-1 flex flex-wrap items-center gap-x-2 gap-y-1 text-xs">
            <StatusPill status={fileState(p, draft, open)} />
            {since && !canSwitch && <span className={`${muted} ${wrap}`}><Plain text={sinceText(round, since)} /></span>}
            {p.note !== null && <span className={`${muted} ${wrap}`}>{p.note}</span>}
          </p>
          <Marks part={p} ask={open ? at : undefined} />
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <ShowButton shown={shown} what="the change" path={p.path} loud={loud} onClick={() => setChosen(!shown)} />
          {open && (
            <>
              <PillButton on={draft.ok.includes(p.path)} disabled={stateIn(draft, p) === 'change'} label={`OK: ${p.path}`} onClick={() => onDraft((d) => toggleOk(d, p.path))}>OK</PillButton>
              <PillButton on={draft.unread.includes(p.path)} disabled={stateIn(draft, p) === 'change'} label={`Unread: ${p.path}`} onClick={() => onDraft((d) => toggleUnread(d, p.path))}>Unread</PillButton>
              <span className="text-xs">
                <TextButton label={`Comment on the whole file: ${p.path}`} onClick={() => setWriting({ comment: { id: crypto.randomUUID(), kind: 'change', path: p.path, lines: '', text: '' }, below: null, beside: null })}>Comment on the whole file</TextButton>
              </span>
              <AskDiagram {...at} what="what this change does" of={p.path} />
            </>
          )}
        </div>
      </div>
      {since && canSwitch && (
        <div className="flex flex-wrap items-center gap-x-4 gap-y-2 border-t border-zinc-200 px-4 py-3 text-sm dark:border-zinc-800">
          <p className={`min-w-0 grow basis-72 ${wrap}`}>
            <Plain text={sinceText(round, since)} />
            {since.said !== '' && <> <Plain text={`${since.said}.`} /></>}
            {open && <span className={muted}> OK is for the whole file as it is now, not for the difference alone.</span>}
          </p>
          <span role="group" aria-label={`What is shown of ${p.path}`} className="flex flex-wrap gap-1.5">
            {([['since', 'Since your last answer'], ['whole', 'The whole change']] as const).map(([v, name]) => (
              <PillButton
                key={v} on={view === v}
                onClick={() => {
                  setPicked(v)
                  setChosen(true)
                }}
              >
                {name}
              </PillButton>
            ))}
          </span>
        </div>
      )}
      {isMarkdown(p.path) && (
        <div role="group" aria-label={`How ${p.path} is shown`} className="flex flex-wrap gap-1.5 border-t border-zinc-200 px-4 py-3 dark:border-zinc-800">
          {([[false, 'Change'], [true, 'Rendered']] as const).map(([v, name]) => (
            <PillButton
              key={name} on={rendered === v}
              onClick={() => {
                setRendered(v)
                setChosen(true)
              }}
            >
              {name}
            </PillButton>
          ))}
        </div>
      )}
      {asked.comments.length > 0 && <AskedFor {...asked} />}
      {listed.length > 0 && <div className="divide-y divide-zinc-200 border-t border-zinc-200 dark:divide-zinc-800 dark:border-zinc-800">{listed.map((c) => item(c, null))}</div>}
      {form && inLines === null && <div className="border-t border-zinc-200 p-4 dark:border-zinc-800">{form}</div>}
      {shown && (
        <div className="border-t border-zinc-200 dark:border-zinc-800">
          {rendered ? (
            page ? (
              <RenderedChange
                got={got} of={page} path={p.path} marks={marks} marked={marked} below={below} onPick={open ? onPick : undefined}
                onSee={(line) => {
                  setAll(true)
                  setRendered(false)
                  setGoTo(line)
                }}
              />
            ) : file === null ? <div className="px-4 py-3"><Waits got={null} /></div> : <NotRendered why={file.ok ? file.value.why : file.why} />
          ) : got?.ok ? (
            <ChangeView change={got.value} marked={marked} onPick={open ? onPick : undefined} below={below} all={all} onAll={() => setAll(true)} />
          ) : (
            <div className="px-4 py-3"><Waits got={got} /></div>
          )}
        </div>
      )}
    </li>
  )
}

/** Above a rendered file: why it does not show what changed. */
export function NotMarked({ got }: { got: Got<Change> | null }) {
  const why = got?.ok ? (got.value.patch === null ? got.value.why : null) : got?.why
  return why == null ? null : <p className={`px-4 pt-2 text-sm ${wrap}`}>What changed is not marked: <Plain text={why} /></p>
}

/** The file of a change as it is rendered at a review, and above it why nothing is marked when that is so. */
export function RenderedChange({ got, ...view }: { got: Got<Change> | null } & ComponentProps<typeof Rendered>) {
  return (
    <>
      <NotMarked got={got} />
      <Rendered {...view} />
    </>
  )
}

/** Beside its badge. What is lost stands above already, so a destructive mark says only where. */
function whyMarked({ kind, text }: ReviewPart['marks'][number], lost: string): string {
  const why = text.startsWith(`${kind}: `) ? text.slice(kind.length + 2) : text
  if (kind !== 'destructive' || lost === '' || !why.startsWith(lost)) return why
  const where = /^(?: \(([^()]*)\))?$/.exec(why.slice(lost.length))
  return where ? upperFirst(where[1] ?? '') : why
}

/** What is lost, then why the file is marked: above its change, and there without a click. */
export function Marks({ part: p, ask }: { part: ReviewPart; ask?: AskedAt | undefined }) {
  if (p.marks.length === 0) return null
  return (
    <div className="mt-2 space-y-2 text-sm">
      {p.loss.length > 0 && (
        <dl className={`rounded-md border-l-3 border-rose-600 bg-rose-50 px-3 py-2 dark:border-rose-400 dark:bg-rose-400/10 ${wrap}`}>
          {p.loss.map((l) => (
            <div key={l.name}>
              <dt className="inline font-semibold">{l.name[0]!.toUpperCase() + l.name.slice(1)}:</dt> <dd className="inline"><Plain text={l.text} /></dd>
            </div>
          ))}
        </dl>
      )}
      <ul aria-label={`Why ${p.path} is marked`} className="space-y-1">
        {p.marks.map((m, i) => (
          <li key={i} className="flex flex-wrap items-baseline gap-x-2 gap-y-1">
            <StatusPill status={markState(m.kind)} />
            <span className={`min-w-0 grow basis-60 ${wrap}`}><Plain text={whyMarked(m, p.loss[0]?.text ?? '')} /></span>
          </li>
        ))}
      </ul>
      {ask && p.marks.some((m) => m.kind === 'destructive') && <div className="flex flex-wrap gap-y-2"><AskDiagram {...ask} what="what a deletion takes with it" of={p.path} label="what is lost" /></div>}
    </div>
  )
}

/** A comment of the draft, below its line or above the change. */
export function CommentItem({ comment: c, onEdit, onDelete }: { comment: DraftComment; onEdit: () => void; onDelete: () => void }) {
  return (
    <div role="group" aria-label={`Your comment on ${labelOf(c)}`} className="flex flex-wrap items-start gap-x-4 gap-y-1 px-4 py-2 text-sm">
      <p className={`min-w-0 grow basis-60 ${wrap}`}>
        <span className="font-medium">{c.kind === 'change' ? 'Change' : 'Remark'}{c.path !== '' && `, ${nameOf(c.lines).toLowerCase()}`}:</span> <Plain text={oneLine(c.text)} />
      </p>
      <span className="flex gap-3 text-xs">
        <TextButton onClick={onEdit}>Edit</TextButton>
        <TextButton onClick={onDelete}>Delete</TextButton>
      </span>
    </div>
  )
}

/** `line`: the text of its first line, when the change shows it. `removed`: it was opened by a click on a removed line. */
export function CommentForm({ comment: c, line, removed, ask, onChange, onDone }: { comment: DraftComment; line: string | null; removed: boolean; ask?: AskedAt; onChange: (c: DraftComment) => void; onDone: () => void }) {
  const [lines, setLines] = useState(c.lines)
  const [from, setFrom] = useState(c.lines)
  // A second line was chosen in the change below.
  if (from !== c.lines) {
    setFrom(c.lines)
    if (linesOf(lines) !== c.lines) setLines(c.lines)
  }
  const area = useRef<HTMLTextAreaElement>(null)
  useEffect(() => area.current?.focus(), [])
  const wrong = linesOf(lines) === null
  return (
    <div role="group" aria-label={`Comment on ${labelOf(c, removed)}`} className="max-w-3xl space-y-2 font-sans text-sm">
      <p className={wrap}>
        <strong className="font-semibold">{c.path === '' ? 'The whole change' : nameOf(c.lines, removed)}</strong>
        {line !== null && <span className={`ml-2 font-mono text-xs ${muted}`}><Plain text={startOf(line)} />{c.lines.includes('-') && ' ⋯'}</span>}
      </p>
      <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
        <span className="flex gap-1.5">
          <PillButton on={c.kind === 'change'} onClick={() => onChange({ ...c, kind: 'change' })}>Change</PillButton>
          <PillButton on={c.kind === 'remark'} onClick={() => onChange({ ...c, kind: 'remark' })}>Remark</PillButton>
        </span>
        {c.path !== '' && (
          <label className="flex items-center gap-2">
            Lines
            <input
              value={lines} placeholder="all" inputMode="text" aria-invalid={wrong} className={`w-28 ${field}`}
              onChange={(e) => {
                setLines(e.target.value)
                const next = linesOf(e.target.value)
                if (next !== null) onChange({ ...c, lines: next })
              }}
            />
          </label>
        )}
        {wrong && <span role="status" className="text-rose-700 dark:text-rose-300">One line or a range, as 7 or 7-9</span>}
      </div>
      <textarea
        ref={area} value={c.text} rows={3} aria-label={c.kind === 'change' ? 'What must be changed' : 'What the agent shall know'}
        placeholder={c.kind === 'change' ? 'What must be changed' : 'What the agent shall know. It approves nothing: choose OK, or approve the rest'} className={`block w-full ${field}`}
        onChange={(e) => onChange({ ...c, text: e.target.value })}
        onKeyDown={(e) => {
          if (e.key === 'Escape') onDone()
        }}
      />
      <p className="flex flex-wrap items-center gap-x-3 gap-y-1">
        <Button disabled={wrong} onClick={onDone}>Done</Button>
        <span className={`text-xs ${muted}`}>It is in your draft as you write. An empty comment is none.</span>
      </p>
      {ask && c.lines !== '' && !wrong && <div className="flex flex-wrap gap-y-2"><AskDiagram key={c.lines} {...ask} lines={c.lines} what="the flow in these lines" of={c.path} label="these lines" /></div>}
    </div>
  )
}

// ---------------------------------------------------------------------------
// Lines of a change or a file
// ---------------------------------------------------------------------------

interface LineProps {
  marked?: Set<number>
  onPick?: ((pick: Pick) => void) | undefined
  /** What stands below a line. */
  below?: Map<number, ReactNode>
  all?: boolean
  onAll?: () => void
}

export function ChangeView({ change, ...rest }: { change: Change } & LineProps) {
  if (change.kind !== 'text' || change.patch === null) return <p className={`px-4 py-3 text-sm ${wrap}`}>Not shown: <Plain text={change.why} /></p>
  const { hunks, facts } = readPatch(change.patch)
  const empty = hunks.every((h) => h.rows.every((r) => r.now === null))
  const hint = empty ? 'A comment is for the whole file: click a line to write one.' : 'Click a line to comment on it. Shift and click for a range. With the keyboard: arrow keys and Enter.'
  return (
    <>
      {facts.length > 0 && <p className="px-4 py-2 text-sm">{facts.join(' ')}</p>}
      {hunks.length > 0 && rest.onPick && <p className={`px-4 py-2 text-xs ${muted}`}>{hint}</p>}
      {hunks.length > 0 && <Lines {...rest} groups={hunks} label={`Changes of ${change.path}`} />}
    </>
  )
}

function Lines({ groups, label, marked = new Set(), onPick, below, all = false, onAll, plain = false }: LineProps & { groups: Hunk[]; label: string; plain?: boolean }) {
  const to = useMemo(() => lineFor(groups), [groups])
  const first = groups.flatMap((g) => g.rows).find((r) => r.now !== null)?.now ?? null
  const [stop, setStop] = useState<number | null>(null)
  // The mouse goes over the numbers with its button down.
  const [drag, setDrag] = useState<{ from: number | null; upTo: number | null; first: DiffRow; last: DiffRow } | null>(null)
  const table = useRef<HTMLTableElement>(null)
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined)
  const pressed = useRef<[number, number]>([0, 0])
  useEffect(() => () => clearTimeout(timer.current), [])
  const total = rowCount(groups)

  const pick = (from: number | null, upTo: number | null, more: boolean, removed: boolean) => {
    if (from === null || upTo === null) return onPick?.(null)
    setStop(upTo)
    onPick?.({ from, upTo, more, removed })
  }
  useEffect(() => {
    if (!drag) return
    const onUp = () => {
      setDrag(null)
      // on one row it is a click; several removed rows can have one line in their place
      if (drag.first !== drag.last) pick(drag.from, drag.upTo, false, drag.from === drag.upTo && drag.first.now === null && drag.last.now === null)
    }
    const onCancel = () => setDrag(null)
    window.addEventListener('pointerup', onUp)
    window.addEventListener('pointercancel', onCancel)
    return () => {
      window.removeEventListener('pointerup', onUp)
      window.removeEventListener('pointercancel', onCancel)
    }
  })
  const onRow = (e: MouseEvent, r: DiffRow, at: number | null) => {
    clearTimeout(timer.current)
    const go = () => pick(at, at, e.shiftKey, r.now === null)
    if (e.shiftKey) return go()
    if (e.detail > 1) return
    if ((e.target as Element).closest('[data-gutter]')) return go()
    // The mouse went on with its button down: text was selected.
    const [x, y] = pressed.current
    if (Math.hypot(e.clientX - x, e.clientY - y) < 5) timer.current = setTimeout(go, DOUBLE_CLICK_MS)
  }
  const handlers = (r: DiffRow, at: number | null | undefined) =>
    onPick && at !== undefined
      ? {
          onClick: (e: MouseEvent) => onRow(e, r, at),
          // With Shift the browser would select text.
          onMouseDown: (e: MouseEvent) => {
            clearTimeout(timer.current)
            pressed.current = [e.clientX, e.clientY]
            if (e.shiftKey || (e.target as Element).closest('[data-gutter]')) e.preventDefault()
          },
          onPointerDown: (e: PointerEvent) => {
            // a finger scrolls
            if (e.button === 0 && !e.shiftKey && e.pointerType === 'mouse' && (e.target as Element).closest('[data-gutter]')) setDrag({ from: at, upTo: at, first: r, last: r })
          },
          onPointerEnter: () => {
            if (drag) setDrag({ ...drag, upTo: at, last: r })
          },
        }
      : {}
  const move = (e: KeyboardEvent, line: number) => {
    if (e.key === 'Enter' && e.shiftKey) {
      e.preventDefault()
      pick(line, line, true, false)
      return
    }
    const step = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0
    if (step === 0) return
    e.preventDefault()
    const buttons = [...table.current!.querySelectorAll<HTMLButtonElement>('button[data-line]')]
    const next = buttons[buttons.findIndex((b) => b.dataset.line === `${line}`) + step]
    if (next) {
      setStop(Number(next.dataset.line))
      next.focus()
    }
  }
  const dragged = drag && drag.from !== null && drag.upTo !== null ? spanOf(drag.from, drag.upTo) : null
  const colour = { '+': 'bg-emerald-50 dark:bg-emerald-400/10', '-': 'bg-rose-50 dark:bg-rose-400/10', ' ': '', '\\': muted }
  const word = { '+': 'added', '-': 'removed', ' ': '', '\\': 'note' }
  const number = `w-px px-2 text-right align-top whitespace-nowrap tabular-nums select-none ${muted}`
  const over = onPick ? 'group-hover/row:bg-zinc-500/10' : ''
  return (
    <>
      <table ref={table} aria-label={label} className="w-full border-collapse font-mono text-xs leading-5">
        <tbody>
          {firstRows(groups, all ? Infinity : MAX_ROWS).map((g, i) => (
            <Group key={i}>
              {!plain && (
                <tr className="bg-zinc-100 dark:bg-zinc-800/60">
                  <td colSpan={3} className={`px-2 py-0.5 ${muted} ${wrap}`}>{i > 0 ? '⋯ ' : ''}<Plain text={g.title} /></td>
                </tr>
              )}
              {g.rows.map((r, n) => {
                const at = to.get(r)
                const isMarked = r.now !== null && (marked.has(r.now) || (dragged !== null && holds(dragged, r.now)))
                const under = r.now === null ? undefined : below?.get(r.now)
                const plus = onPick && at !== undefined && <Plus />
                return (
                  <Group key={n}>
                    <tr {...handlers(r, at)} data-row={r.now ?? undefined} className={`group/row ${colour[r.sign]} ${onPick && at !== undefined ? 'cursor-pointer' : ''} ${isMarked ? 'shadow-[inset_3px_0_0] shadow-indigo-500' : ''}`}>
                      {!plain && <td data-gutter className={`hidden sm:table-cell ${number} ${over}`}>{r.old}</td>}
                      <td data-gutter className={`${number} ${over}`}>
                        {r.now !== null && onPick ? (
                          <button
                            type="button" data-line={r.now} aria-label={`Comment on line ${r.now}`} aria-pressed={isMarked} tabIndex={r.now === (stop ?? first) ? 0 : -1} onKeyDown={(e) => move(e, r.now!)}
                            className={`group/line inline-flex cursor-pointer items-center justify-end gap-1 rounded-sm align-top ${isMarked ? 'font-bold text-indigo-700 dark:text-indigo-300' : ''} ${focusRing}`}
                          >
                            {r.now}
                            {plus}
                          </button>
                        ) : <span className="inline-flex items-center justify-end gap-1 align-top">{r.now}{plus}</span>}
                      </td>
                      <td className={`pr-3 whitespace-pre-wrap [tab-size:4] ${wrap} ${over}`}>
                        {!plain && <span aria-hidden className="inline-block w-4 select-none">{r.sign === '\\' ? '' : r.sign}</span>}
                        {word[r.sign] && <span className="sr-only">{word[r.sign]} </span>}
                        <Plain text={r.text} />
                      </td>
                    </tr>
                    {under && (
                      <tr>
                        <td colSpan={3} className="border-y border-l-3 border-zinc-200 border-l-indigo-500 bg-white p-0 font-sans dark:border-zinc-800 dark:border-l-indigo-500 dark:bg-zinc-900">
                          <div className="divide-y divide-zinc-200 dark:divide-zinc-800">{under}</div>
                        </td>
                      </tr>
                    )}
                  </Group>
                )
              })}
            </Group>
          ))}
        </tbody>
      </table>
      {!all && total > MAX_ROWS && <p className="px-4 py-3 text-sm">{MAX_ROWS} of {total} lines are shown. <TextButton onClick={() => onAll?.()}>Show all</TextButton></p>}
    </>
  )
}

/** Says that a line can be commented on: under the mouse, at the focus, and quietly on a screen that knows no hover. */
const Plus = () => (
  <span
    aria-hidden data-plus
    className="inline-flex size-4 items-center justify-center rounded-sm font-sans text-sm leading-none font-semibold opacity-0 group-hover/row:bg-indigo-600 group-hover/row:text-white group-hover/row:opacity-100 group-focus-visible/line:bg-indigo-600 group-focus-visible/line:text-white group-focus-visible/line:opacity-100 [@media(hover:none)]:opacity-100"
  >
    +
  </span>
)

const Group = ({ children }: { children: ReactNode }) => <>{children}</>

// ---------------------------------------------------------------------------
// Gate
// ---------------------------------------------------------------------------

export function GateAnswer({ hub, workspace, session, gate }: { hub: Hub; workspace: Workspace; session: string; gate: string }) {
  const { live } = useContext(ServerContext)
  const now = workspace.sessions.find((s) => s.session === session)
  const got = useDoc<GateDoc>('/api/gate', { workspace: workspace.id, session, gate }, JSON.stringify([now?.updated_at, now?.gates.find((g) => g.gate === gate)]))
  const { sign, ...signing } = useSigning()
  const doc = got?.ok ? got.value : null
  // What was chosen counts for what was on screen then.
  const [choice, setChoice] = useState<{ seen: string; verdict: string } | null>(null)
  const chosen = doc && choice?.seen === doc.seen ? choice.verdict : null
  const seen = doc?.seen ?? ''
  const load = useCallback((file: number) => getJson<GateFile>(get, '/api/gate/file', { workspace: workspace.id, session, gate, file: `${file}`, seen }), [workspace.id, session, gate, seen])
  if (!live) {
    const both = ['approve', 'reject'].flatMap((v) => commands.signGate(session, gate, v) ?? [])
    return <SavedPage>{both.map((c) => <Command key={c} command={c} folder={folderOf(workspace, session)} />)}</SavedPage>
  }
  if (!doc) return <><PageTitle>Gate {gate}</PageTitle><div className="mt-4"><Waits got={got} /></div></>
  return (
    <GateView
      {...signing}
      doc={doc}
      choice={chosen}
      commands={!hasPasskey(hub)}
      session={session}
      folder={folderOf(workspace, session)}
      diagrams={<Diagrams workspace={workspace} session={session} />}
      load={load}
      onChoice={(verdict) => setChoice({ seen: doc.seen, verdict })}
      onSign={() => chosen !== null && sign({ workspace: workspace.id, session, gate, verdict: chosen, seen: doc.seen })}
    />
  )
}

interface GateProps extends Signing {
  doc: GateDoc
  diagrams?: ReactNode
  choice: string | null
  commands: boolean
  session: string
  folder: string
  load: (file: number) => Promise<Got<GateFile>>
  onChoice: (verdict: string) => void
  onSign: () => void
}

/** So many files or steps are named in a notice; a longer list hides the answer below it. */
const MAX_NAMED = 50

export function GateView({ doc, choice, diagrams, commands: byCommand, session, folder, load, onChoice, onSign, ...signing }: GateProps) {
  const command = choice === null ? null : commands.signGate(session, doc.gate, choice)
  const { not_listed: missing, not_read: unread } = doc
  return (
    <>
      <PageTitle>Gate {doc.gate}</PageTitle>
      <p className={`mt-2 max-w-3xl whitespace-pre-wrap ${wrap}`}>{doc.question.split('\n').map((l, i) => <span key={i}>{i > 0 && '\n'}<Plain text={l} /></span>)}</p>
      <Section id="files" title={`Files of this gate (${doc.files.length})`} note={doc.files.length > 0 && 'Your signature names each of them with its hash, as it is now.'}>
        {doc.files.length === 0 ? <Empty>The card of this gate names no files.</Empty> : (
          <ul className="space-y-3">{doc.files.map((f) => <GateFilePanel key={f.path} file={f} seen={doc.seen} first={doc.files.length === 1} ask={doc.answered === null ? { number: f.number, about: `gate ${doc.gate}` } : undefined} load={load} />)}</ul>
        )}
        {missing.length > 0 && (
          <div className={`mt-3 p-4 text-sm ${card}`}>
            <p>
              The steps before this gate handed over {missing.length === 1 ? '1 file that is' : `${missing.length} files that are`} not in this list. Your signature does not name {missing.length === 1 ? 'it' : 'them'}.
            </p>
            <ul className="mt-2 space-y-1">{missing.slice(0, MAX_NAMED).map((m) => <li key={m.path} className={wrap}><span className="font-mono text-xs"><Plain text={m.path} /></span> from <Plain text={m.step} /></li>)}</ul>
            {missing.length > MAX_NAMED && <p className="mt-1">and {missing.length - MAX_NAMED} more</p>}
          </div>
        )}
        {unread.length > 0 && (
          <p className={`mt-3 p-4 text-sm ${card} ${wrap}`}>
            The {unread.length === 1 ? 'record of the step' : 'records of the steps'} <Plain text={unread.slice(0, MAX_NAMED).join(', ')} />{unread.length > MAX_NAMED && ` and ${unread.length - MAX_NAMED} more`} could not be read. Files {unread.length === 1 ? 'it' : 'they'} handed over may be missing here.
          </p>
        )}
      </Section>
      {diagrams}
      <Section id="answer" title="Your answer">
        {doc.answered !== null ? (
          <p className="text-sm">It is answered already: <strong className="font-semibold">{doc.answered}</strong>.</p>
        ) : (
          <div className={`space-y-4 p-4 text-sm ${card}`}>
            <fieldset className="flex flex-wrap gap-x-6 gap-y-2">
              <legend className="sr-only">Your answer</legend>
              {doc.options.map((o) => (
                <label key={o} className="flex items-center gap-2">
                  <input type="radio" name="verdict" value={o} checked={choice === o} onChange={() => onChoice(o)} className={`size-4 accent-indigo-600 ${focusRing}`} />
                  <span className="font-medium">{o}</span>
                </label>
              ))}
            </fieldset>
            {byCommand ? (
              <NoPasskey>
                {choice === null ? <p>Choose an answer to see its command.</p> : command && <><p>With an SSH key, in a terminal of your own:</p><Command command={command} folder={folder} /></>}
              </NoPasskey>
            ) : (
              <Sign {...signing} ready={choice !== null} onSign={onSign} />
            )}
          </div>
        )}
      </Section>
    </>
  )
}

export function FileText({ content, label }: { content: string; label: string }) {
  const [all, setAll] = useState(false)
  const lines = content.replace(/\r\n/g, '\n').replace(/\n$/, '').split('\n')
  return <Lines plain label={label} all={all} onAll={() => setAll(true)} groups={[{ title: '', rows: lines.map((l, i) => ({ sign: ' ', old: null, now: i + 1, text: l })) }]} />
}

/** The text of a file at a gate. Markdown can be read rendered too; what is signed is the file, whichever is open. */
export function GateText({ path, content, first = true }: { path: string; content: string; /** Rendered at first. */ first?: boolean }) {
  const [rendered, setRendered] = useState(first)
  const text = <FileText content={content} label={`Text of ${path}`} />
  const page = useMemo(() => (rendered && isMarkdown(path) ? renderedView(content) : null), [content, path, rendered])
  if (!isMarkdown(path)) return text
  return (
    <>
      <div role="group" aria-label={`How ${path} is shown`} className="flex flex-wrap gap-2 px-4 pt-3 pb-1">
        <PillButton on={!rendered} onClick={() => setRendered(false)}>Text</PillButton>
        <PillButton on={rendered} onClick={() => setRendered(true)}>Rendered</PillButton>
      </div>
      {page ? <Rendered of={page} path={path} instead={text} /> : text}
    </>
  )
}

function GateFilePanel({ file, seen, first, ask, load }: { file: GateDoc['files'][number]; seen: string; first: boolean; ask: AskedAt | undefined; load: GateProps['load'] }) {
  const [shown, setShown] = useState(first)
  const [got, setGot] = useState<Got<GateFile> | null>(null)
  useEffect(() => {
    if (!shown) return
    let stopped = false
    void load(file.number).then((next) => {
      if (!stopped) setGot(next)
    })
    return () => {
      stopped = true
    }
  }, [shown, file.number, seen, load])
  const text = got?.ok ? got.value.content : null
  return (
    <li className={`min-w-0 ${card}`}>
      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 px-4 py-3">
        <h3 className={`min-w-0 font-mono text-sm font-medium ${wrap}`}>{file.number}. <Plain text={file.path} /></h3>
        <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
          <button type="button" aria-expanded={shown} aria-label={`${shown ? 'Hide' : 'Show'} the file: ${file.path}`} onClick={() => setShown(!shown)} className={`h-8 rounded-full px-3 text-xs font-medium text-indigo-700 ring-1 ring-zinc-300 ring-inset hover:bg-zinc-50 dark:text-indigo-400 dark:ring-zinc-700 dark:hover:bg-zinc-800 ${focusRing}`}>
            {shown ? 'Hide the file' : 'Show the file'}
          </button>
          {ask && <AskDiagram {...ask} what="how its parts work together" of={file.path} />}
        </div>
      </div>
      {shown && (
        <div className="border-t border-zinc-200 dark:border-zinc-800">
          {got?.ok && text !== null && <GateText path={file.path} content={text} />}
          {got?.ok && text === null && <p className={`px-4 py-3 text-sm ${wrap}`}>Not shown: {got.value.why}</p>}
          {!got?.ok && <div className="px-4 py-3"><Waits got={got} /></div>}
        </div>
      )}
    </li>
  )
}
