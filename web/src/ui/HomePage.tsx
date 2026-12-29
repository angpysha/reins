import { useContext, useState } from 'react'
import type { Attention, Counts, Hub, Workspace } from '../api/types'
import { post, putOff } from '../lib/answer'
import * as commands from '../lib/command'
import { findWorkspace, homeList, isAnswered, repoName, statusFilters } from '../lib/hub'
import type { HomeView, SortOrder, StatusFilter } from '../lib/hub'
import { rollupStatus, sessionStatus, workspaceStatus } from '../lib/status'
import type { StatusIcon, StatusView, Tone } from '../lib/status'
import { plural } from '../lib/time'
import { ServerContext } from '../state/browser'
import { IconCheck, IconKey, IconSearch, StatusGlyph } from './icons'
import { Button, Command, Empty, Link, PageTitle, PillButton, Problems, Section, StatusPill, Tag, Time, card, field, focusRing, iconTone, muted, wrap } from './kit'
import { FailedHelp, GateHelp, RefusedHelp, RepoRow, Unrouted, Updated, UsageLimitHelp, upperFirst } from './shared'

export function HomePage({ hub, view, onView }: { hub: Hub; view: HomeView; onView: (next: HomeView) => void }) {
  return (
    <>
      <PageTitle hidden>Dashboard</PageTitle>
      <AttentionList hub={hub} />
      <Workspaces hub={hub} view={view} onView={onView} />
    </>
  )
}

// ---------------------------------------------------------------------------
// Waiting on you
// ---------------------------------------------------------------------------

function AttentionList({ hub }: { hub: Hub }) {
  // A warning waits for no answer, so it does not count as waiting.
  const isWarning = (a: Attention) => a.kind === 'usage_limit' || a.kind === 'key_change'
  const warnings = hub.attention.filter(isWarning)
  const rest = hub.attention.filter((a) => !isWarning(a))
  const open = rest.filter((a) => !isAnswered(a))
  const answered = rest.filter(isAnswered)
  const items = (list: Attention[]) => (
    <ul className={`divide-y divide-zinc-200 dark:divide-zinc-800 ${card}`}>
      {list.map((a) => (
        <AttentionItem key={`${a.workspace}/${a.session}/${a.kind}/${a.key}/${a.id}`} hub={hub} item={a} />
      ))}
    </ul>
  )
  return (
    <section aria-labelledby="waiting">
      <h2 id="waiting" className="text-xl font-semibold tracking-tight">
        Waiting on you{open.length > 0 && <span className={`font-normal ${muted}`}> ({open.length})</span>}
      </h2>
      <div className="mt-3">
        {open.length > 0 ? (
          items(open)
        ) : (
          <p className={`flex items-center gap-2 px-4 py-5 text-sm ${card}`}>
            <IconCheck className="text-emerald-600 dark:text-emerald-400" />
            Nothing is waiting on you.
          </p>
        )}
      </div>
      {answered.length > 0 && (
        <>
          <h3 className="mt-5 mb-2 text-sm font-semibold">Answered, not picked up yet ({answered.length})</h3>
          {items(answered)}
        </>
      )}
      {warnings.length > 0 && (
        <>
          <h3 className="mt-5 mb-2 text-sm font-semibold">Warnings, nothing to answer ({warnings.length})</h3>
          {items(warnings)}
        </>
      )}
    </section>
  )
}

function headline(a: Attention): { status: StatusView; text: string } {
  const key = a.key ?? ''
  if (a.kind === 'gate') {
    return isAnswered(a)
      ? { status: { label: 'Answered', tone: 'info', icon: 'clock' }, text: `Gate ${key}` }
      : { status: { label: 'Gate open', tone: 'warning', icon: 'pause' }, text: `Gate ${key}` }
  }
  if (a.kind === 'failed') return { status: rollupStatus('failed'), text: key ? `Step ${key}` : 'The run failed' }
  if (a.kind === 'refused') return { status: sessionStatus({ status: 'refused', session_status: null }), text: key ? `Step ${key}` : 'The run was refused' }
  if (a.kind === 'usage_limit') {
    return { status: { label: 'Usage limit', tone: 'warning', icon: 'alert', hint: 'A warning only: nothing is stopped' }, text: 'The session is over a usage limit' }
  }
  if (a.kind === 'session') return { status: { label: 'Session needs you', tone: 'warning', icon: 'pause' }, text: `Step ${key}` }
  if (a.kind === 'key_change') {
    return { status: { label: 'Key changed', tone: 'warning', icon: 'alert', hint: 'A key that signs your answers was added or removed' }, text: upperFirst(a.asked.replace(/^a warning: /, '')) }
  }
  return { status: rollupStatus(a.kind), text: key }
}

function AttentionItem({ hub, item }: { hub: Hub; item: Attention }) {
  const workspace = findWorkspace(hub, item.workspace)
  const { status, text } = headline(item)
  return (
    <li className="grid gap-x-8 gap-y-2 px-4 py-3 lg:grid-cols-2">
      <div className="min-w-0">
        <p className="flex flex-wrap items-center gap-x-2 gap-y-1">
          <StatusPill status={status} />
          <span className={`text-[15px] font-medium ${wrap}`}>{text}</span>
          <span className={`text-sm ${muted}`}>
            since <Time at={item.since} unknown="a time that is not known" />
          </span>
        </p>
        {item.kind === 'key_change' ? <p className="mt-1 text-sm"><Link to={{ kind: 'key' }}>Your keys</Link></p> : <p className={`mt-1 text-sm ${muted} ${wrap}`}>
          {workspace ? <Link to={{ kind: 'workspace', workspace: workspace.id }}>{workspace.name}</Link> : item.workspace}
          {item.repo !== null && (
            <>
              {' / '}
              <Link to={{ kind: 'repo', workspace: item.workspace, repo: item.repo }}>{repoName(item.repo)}</Link>
            </>
          )}
          {' / '}
          <Link to={{ kind: 'session', workspace: item.workspace, session: item.session }}>{item.session}</Link>
        </p>}
        {(item.kind === 'gate' || item.kind === 'session') && item.asked && <p className={`mt-1 text-sm ${wrap}`}>{item.kind === 'session' ? upperFirst(item.asked) : item.asked}</p>}
        {item.later && (
          <p className={`mt-1 flex flex-wrap items-center gap-x-2 text-sm ${wrap}`}>
            <StatusPill status={{ label: 'Later', tone: 'neutral', icon: 'clock', hint: 'You put it off. It still waits' }} />
            {item.later.until !== null && <span>until <Time at={item.later.until} /></span>}
            {item.later.note && <span className="min-w-0">{item.later.note}</span>}
          </p>
        )}
        {item.detail && <p className={`mt-1 text-sm ${wrap}`}>{item.detail}</p>}
      </div>
      <div className="min-w-0">
        {item.kind === 'gate' && <GateHelp workspace={workspace} session={item.session} answered={item.answer_recorded} item={item} />}
        {item.kind === 'failed' && <FailedHelp workspace={workspace} session={item.session} step={item.key} />}
        {item.kind === 'session' && <p className={`text-sm ${wrap}`}>{upperFirst(item.how)}</p>}
        {item.kind === 'refused' && <RefusedHelp workspace={workspace} session={item.session} />}
        {item.kind === 'key_change' && (
          <div className="space-y-1.5 text-sm">
            <p>If it was you, there is nothing to do. If not, remove all keys in a terminal:</p>
            <Command command={commands.keyReset} />
          </div>
        )}
        {item.kind === 'usage_limit' && <UsageLimitHelp workspace={item.workspace} session={item.session} />}
        {!isAnswered(item) && item.id && <Later item={item} />}
      </div>
    </li>
  )
}

const spans = [['4h', '4 hours'], ['1d', '1 day'], ['3d', '3 days'], ['7d', '1 week'], ['', 'No time']] as const

/** Puts an item off (FR-011, FR-012): it stays in the list and its session goes on waiting. */
function Later({ item }: { item: Attention }) {
  const { live, refresh } = useContext(ServerContext)
  const [open, setOpen] = useState(false)
  const [until, setUntil] = useState<string>('4h')
  const [note, setNote] = useState('')
  const [why, setWhy] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  if (!live) {
    const command = commands.queueLater(item.id)
    return command && <div className="mt-2 text-sm"><p className="mb-1.5">To put it off:</p><Command command={command} /></div>
  }
  const save = async () => {
    setBusy(true)
    const why = await putOff(post, { item: item.id, until, note })
    setBusy(false)
    setWhy(why)
    if (why !== null) return
    setOpen(false)
    refresh()
  }
  return (
    <div className="mt-2 text-sm">
      <button type="button" aria-expanded={open} aria-label={`Later: ${item.asked}`} onClick={() => setOpen(!open)} className={`rounded-sm text-indigo-700 underline-offset-2 hover:underline dark:text-indigo-400 ${focusRing}`}>
        Later…
      </button>
      {open && (
        <div className="mt-2 space-y-2">
          <p className={muted}>It stays in the list, and its session goes on waiting.</p>
          <div className="flex flex-wrap items-center gap-2">
            <label className="flex items-center gap-2">
              For
              <select value={until} onChange={(e) => setUntil(e.target.value)} className={field}>
                {spans.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
              </select>
            </label>
            <input
              value={note} maxLength={200} aria-label="Why, for yourself" placeholder="Why, for yourself" className={`min-w-0 grow basis-40 ${field}`}
              onChange={(e) => setNote(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter' && !busy) void save() }}
            />
            <Button disabled={busy} onClick={() => void save()}>Put off</Button>
          </div>
        </div>
      )}
      <p role="status" className={why === null ? 'sr-only' : `mt-1 text-rose-700 dark:text-rose-300 ${wrap}`}>{why}</p>
    </div>
  )
}

// ---------------------------------------------------------------------------
// Workspaces
// ---------------------------------------------------------------------------

const filterLabel: Record<StatusFilter, string> = {
  all: 'All',
  waiting_on_gate: 'Waiting on a gate',
  failed: 'Failed',
  in_progress: 'In progress',
  idle: 'Idle',
  unavailable: 'Not readable',
}

const control =
  'h-9 rounded-md bg-white px-3 text-sm ring-1 ring-zinc-300 ring-inset dark:bg-zinc-900 dark:ring-zinc-700'

function Workspaces({ hub, view, onView }: { hub: Hub; view: HomeView; onView: (next: HomeView) => void }) {
  const list = homeList(hub, view)
  const filtered = view.query.trim() !== '' || view.status !== 'all'
  return (
    <Section id="workspaces" title="Workspaces">
      <Totals workspaces={hub.workspaces.filter((w) => view.temporary || !w.temporary)} />
      <Problems items={hub.problems} title="The registry has problems" />
      <div role="search" aria-label="Filter workspaces" className="mt-4 space-y-3">
        <div className="flex flex-wrap items-center gap-3">
          <label className="relative min-w-0 grow basis-64">
            <span className="sr-only">Search names, paths, repos and sessions</span>
            <IconSearch className="pointer-events-none absolute top-2.5 left-3 text-zinc-500" />
            <input
              type="search"
              value={view.query}
              onChange={(e) => onView({ ...view, query: e.target.value })}
              placeholder="Search names, paths, repos, sessions"
              className={`w-full pl-9! placeholder:text-zinc-500 ${control} ${focusRing}`}
            />
          </label>
          <label className="flex items-center gap-2 text-sm">
            <span className={muted}>Sort</span>
            <select value={view.sort} onChange={(e) => onView({ ...view, sort: e.target.value as SortOrder })} className={`${control} ${focusRing}`}>
              <option value="attention">Attention first</option>
              <option value="updated">Last updated</option>
              <option value="name">Name</option>
            </select>
          </label>
          {list.temporary > 0 && (
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={view.temporary}
                onChange={(e) => onView({ ...view, temporary: e.target.checked })}
                className={`size-4 accent-indigo-600 ${focusRing}`}
              />
              Show temporary ({list.temporary} {view.temporary ? 'shown' : 'hidden'})
            </label>
          )}
        </div>
        <div role="group" aria-label="Status" className="flex flex-wrap gap-1.5">
          {statusFilters.map((s) => (
            <PillButton key={s} on={view.status === s} onClick={() => onView({ ...view, status: s })}>
              {s !== 'all' && <StatusGlyph icon={rollupStatus(s).icon} size={12} />}
              {filterLabel[s]}
              <span className="tabular-nums opacity-75">{list.perStatus[s]}</span>
            </PillButton>
          ))}
        </div>
      </div>
      <p role="status" className={`mt-4 text-sm ${muted}`}>
        {filtered ? `${list.shown.length} of ${plural(list.total, 'workspace')}` : plural(list.total, 'workspace')}
      </p>
      <div className="mt-2 space-y-4">
        {list.shown.map((w) => (
          <WorkspaceCard key={w.id} hub={hub} workspace={w} />
        ))}
        {list.shown.length === 0 && (
          <Empty>
            {filtered
              ? 'No workspace matches the search and the status filter.'
              : list.temporary > 0
                ? 'Only temporary workspaces are registered. Turn on “Show temporary” to see them.'
                : 'No workspace is registered yet. Installing reins in a folder registers it.'}
          </Empty>
        )}
      </div>
    </Section>
  )
}

/** Session counts over all workspaces shown on this page. */
function Totals({ workspaces }: { workspaces: Workspace[] }) {
  const sum = (key: keyof Counts) => workspaces.reduce((n, w) => n + w.counts[key], 0)
  const tiles: [string, number, StatusIcon | 'key', Tone][] = [
    ['Sessions waiting on a gate', sum('waiting_on_gate'), 'pause', 'warning'],
    ['Sessions failed or refused', sum('failed'), 'alert', 'critical'],
    ['Sessions in progress', sum('in_progress'), 'play', 'info'],
    ['Sessions completed', sum('completed'), 'check', 'good'],
    ['Secret events', sum('secret_events'), 'key', 'neutral'],
  ]
  return (
    <dl className="grid grid-cols-2 gap-2 sm:grid-cols-3 lg:grid-cols-5">
      {tiles.map(([label, value, icon, tone]) => (
        <div key={label} className={`flex flex-col-reverse justify-end px-3 py-2.5 ${card}`}>
          <dt className={`text-xs ${muted}`}>{label}</dt>
          <dd className={`flex items-center gap-1.5 text-2xl font-semibold ${value === 0 ? muted : ''}`}>
            {icon === 'key' ? (
              <IconKey size={18} className={iconTone.neutral} />
            ) : (
              <StatusGlyph icon={icon} size={18} className={iconTone[value === 0 ? 'neutral' : tone]} />
            )}
            {value.toLocaleString()}
          </dd>
        </div>
      ))}
    </dl>
  )
}

function countText(c: Counts): string {
  const parts: [number, string][] = [
    [c.waiting_on_gate, 'waiting'],
    [c.failed, 'failed'],
    [c.in_progress, 'in progress'],
    [c.completed, 'completed'],
    [c.legacy, 'legacy'],
  ]
  const named = parts.filter(([n]) => n > 0).map(([n, word]) => `${n} ${word}`)
  return named.length > 0 ? `${plural(c.sessions, 'session')}: ${named.join(', ')}` : plural(c.sessions, 'session')
}

function WorkspaceCard({ hub, workspace: w }: { hub: Hub; workspace: Workspace }) {
  return (
    <article aria-label={w.name} className={card}>
      <header className="px-4 py-3">
        <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
          <h3 className="min-w-0 text-[15px] font-semibold">
            <Link to={{ kind: 'workspace', workspace: w.id }}>{w.name}</Link>
          </h3>
          <StatusPill status={workspaceStatus(w)} />
          {w.temporary && <Tag title="The folder is under a temporary directory">Temporary</Tag>}
          {w.sessions.length > 0 && <Updated at={w.updated_at} className="text-xs sm:ml-auto" />}
        </div>
        <p className={`mt-1 truncate font-mono text-xs ${muted}`} title={w.path}>
          {w.path}
        </p>
        <p className={`mt-1 text-sm ${muted}`}>
          {countText(w.counts)}
          {w.counts.secret_events > 0 && `, ${plural(w.counts.secret_events, 'secret event')}`}
        </p>
        {w.bypasses.some((b) => b.ended === null) && (
          <p className="mt-1 text-sm">
            <StatusPill status={{ label: 'Outside the pipeline', tone: 'warning', icon: 'alert' }} /> {plural(w.bypasses.filter((b) => b.ended === null).length, 'chat')} may change files without a lane
          </p>
        )}
        <Problems items={w.problems} />
      </header>
      <ul>
        {w.repos.map((r) => (
          <RepoRow key={r.id} hub={hub} workspace={w} repo={r} />
        ))}
      </ul>
      <Unrouted workspace={w} />
    </article>
  )
}
