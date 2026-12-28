import type { ReactNode } from 'react'
import type { Route } from '../lib/route'
import type { SourceState } from '../state/hubSource'
import { IconAlert, IconCamera, IconCheck, IconClock, IconLogo } from './icons'
import { Link, Time, muted, wrap } from './kit'

export interface Crumb {
  label: string
  to?: Route
}

/** Top bar (logo, breadcrumbs, state of the data), notices about the data, and the page. */
export function Layout({ crumbs = [], page, state, children }: { crumbs?: Crumb[]; page?: Route['kind']; state: SourceState; children: ReactNode }) {
  return (
    <div className="min-h-screen font-sans">
      <header className="sticky top-0 z-30 border-b border-zinc-200 bg-white/90 backdrop-blur dark:border-zinc-800 dark:bg-zinc-950/90">
        <div className="mx-auto flex h-12 max-w-[1400px] items-center gap-3 px-4">
          <Link to={{ kind: 'home' }} className="flex shrink-0 items-center gap-1.5 font-semibold tracking-tight text-zinc-900! hover:no-underline dark:text-zinc-100!">
            <span className="grid size-6 place-items-center rounded-md bg-indigo-600 text-white">
              <IconLogo size={14} />
            </span>
            reins
          </Link>
          <nav aria-label="Breadcrumb" className="min-w-0 flex-1">
            <ol className={`flex min-w-0 items-center gap-1.5 text-sm ${muted}`}>
              {crumbs.map((c, i) => (
                <li key={i} className={`flex items-center gap-1.5 ${i < crumbs.length - 1 ? 'max-w-[45%] shrink-0' : 'min-w-0'}`}>
                  <span aria-hidden className="text-zinc-400 dark:text-zinc-600">/</span>
                  {c.to ? (
                    <Link to={c.to} title={c.label} className="truncate">
                      {c.label}
                    </Link>
                  ) : (
                    <span aria-current="page" title={c.label} className="truncate text-zinc-900 dark:text-zinc-100">
                      {c.label}
                    </span>
                  )}
                </li>
              ))}
            </ol>
          </nav>
          <nav aria-label="Pages" className="flex shrink-0 gap-4 text-sm">
            <Link to={{ kind: 'usage' }} current={page === 'usage'}>
              Usage
            </Link>
            <Link to={{ kind: 'key' }} current={page === 'key'}>
              Keys
            </Link>
          </nav>
          <DataState state={state} />
        </div>
      </header>
      <DataNotice state={state} />
      <main className="mx-auto max-w-[1400px] px-4 pt-6 pb-16">{children}</main>
    </div>
  )
}

function DataState({ state }: { state: SourceState }) {
  const [icon, text, title] =
    state.mode === 'snapshot'
      ? [<IconCamera size={13} />, 'Snapshot', 'This page holds its own data and does not refresh']
      : state.error
        ? [<IconAlert size={13} className="text-amber-600 dark:text-amber-400" />, state.hub ? 'Old data' : 'No answer', state.error]
        : state.hub
          ? [<IconCheck size={13} className="text-emerald-600 dark:text-emerald-400" />, 'Live', 'Refreshes every 5 seconds while the page is visible']
          : [<IconClock size={13} />, 'Loading', 'Waiting for the first answer']
  return (
    <span title={title} className={`flex shrink-0 items-center gap-1 text-xs ${muted}`}>
      {icon}
      {text}
    </span>
  )
}

const notice = 'border-b text-sm'
const warn = 'border-amber-200 bg-amber-50 text-amber-950 dark:border-amber-500/30 dark:bg-amber-500/10 dark:text-amber-200'

function DataNotice({ state }: { state: SourceState }) {
  const { hub } = state
  return (
    <>
      {/* The live region holds only words that change with the state, not the ticking time. */}
      {state.mode === 'live' && state.error && hub && (
        <Notice className={warn} icon={<IconAlert className="mt-0.5" />}>
          <span role="status">{state.error}. The data below is old.</span> It was read{' '}
          <Time at={state.receivedAt === null ? null : new Date(state.receivedAt).toISOString()} />
          {state.receivedAt !== null && <> at {new Date(state.receivedAt).toLocaleTimeString()}</>}. The page keeps trying.
        </Notice>
      )}
      {state.mode === 'snapshot' && hub && (
        <Notice className="border-zinc-200 bg-zinc-100 text-zinc-700 dark:border-zinc-800 dark:bg-zinc-900 dark:text-zinc-300" icon={<IconCamera className="mt-0.5" />}>
          Snapshot from {new Date(hub.generated_at).toLocaleString()} (<Time at={hub.generated_at} />
          ). It does not refresh.
        </Notice>
      )}
      {hub && hub.version > 1 && (
        <Notice className={warn} icon={<IconAlert className="mt-0.5" />}>
          The data comes from a newer tool (version {hub.version} of the document). Some of it may be missing here.
        </Notice>
      )}
    </>
  )
}

function Notice({ className, icon, children }: { className: string; icon: ReactNode; children: ReactNode }) {
  return (
    <div className={`${notice} ${className}`}>
      <div className="mx-auto flex max-w-[1400px] items-start gap-2 px-4 py-2">
        {icon}
        <p className={`min-w-0 ${wrap}`}>{children}</p>
      </div>
    </div>
  )
}
