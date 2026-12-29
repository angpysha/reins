import type { ReactNode } from 'react'
import type { Attention, Session, Workspace } from '../api/types'
import { compact, dollars } from '../lib/number'
import { formatRoute } from '../lib/route'
import type { Route } from '../lib/route'
import { isLegacySession, sessionStatus } from '../lib/status'
import { IconCheck, IconPause } from './icons'
import { Empty, Link, PageTitle, Plain, StatusPill, focusRing, muted, wrap } from './kit'
import { Updated, upperFirst, useAnswerRoute } from './shared'

export type TabKind = 'session' | 'board' | 'graph' | 'agents'
export const tabName: Record<TabKind, string> = { session: 'Overview', board: 'Board', graph: 'Task graph', agents: 'Agents' }
const tabs: TabKind[] = ['session', 'board', 'graph', 'agents']

/** Nothing ran that a tab could show. */
export const hasTabs = (s: Session) => !(isLegacySession(s) && s.steps.length === 0)

/** The same on every tab of a session, so that nothing moves when the tab changes. */
export function SessionHead({ workspace: w, session: s, tab }: { workspace: Workspace; session: Session; tab: TabKind }) {
  const { total } = s.usage
  const to = (kind: TabKind): Route => ({ kind, workspace: w.id, session: s.session })
  return (
    <>
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
        <PageTitle>{s.session}</PageTitle>
        <StatusPill status={sessionStatus(s)} />
        {total.calls > 0 && (
          <span className={`text-sm sm:ml-auto ${muted}`}>
            {compact(total.tokens)} tokens{total.usd !== null && `, about ${dollars(total.usd)}`}
          </span>
        )}
      </div>
      <p className="mt-1 text-sm"><Updated at={s.updated_at} /></p>
      {s.copy !== null && (
        <p className={`mt-1 text-sm ${wrap}`}>
          Works in its own copy of the workspace: <span className="font-mono text-xs">{s.copy}</span>
        </p>
      )}
      {hasTabs(s) && (
        <nav aria-label="Parts of the session" data-tabs className="mt-4 flex overflow-x-auto border-b border-zinc-200 text-sm dark:border-zinc-800">
          {tabs.map((kind) => (
            <a
              key={kind}
              href={formatRoute(to(kind))}
              aria-current={kind === tab ? 'page' : undefined}
              className={`shrink-0 rounded-sm border-b-2 px-3 py-2 font-medium whitespace-nowrap ${focusRing} focus-visible:-outline-offset-2 ${
                kind === tab ? 'border-indigo-600 dark:border-indigo-400' : `border-transparent hover:border-zinc-300 dark:hover:border-zinc-600 ${muted}`
              }`}
            >
              {tabName[kind]}
            </a>
          ))}
        </nav>
      )}
    </>
  )
}

/** A tab beside the overview: it only shows, so a gate that waits is a line with the way to its answer. */
export function SessionTab({ workspace, session: s, attention, tab, children }: { workspace: Workspace; session: Session; attention: Attention[]; tab: Exclude<TabKind, 'session'>; children: ReactNode }) {
  return (
    <>
      <SessionHead workspace={workspace} session={s} tab={tab} />
      <WaitingLine workspace={workspace} session={s} attention={attention} />
      <h2 className="sr-only">{tabName[tab]}</h2>
      <div className="mt-5 min-w-0">
        {hasTabs(s) ? children : <Empty>This session is from before run tracking, so there is nothing to show here. What is known stands in <Link to={{ kind: 'session', workspace: workspace.id, session: s.session }}>its overview</Link>.</Empty>}
      </div>
    </>
  )
}

export function WaitingLine({ workspace: w, session: s, attention }: { workspace: Workspace; session: Session; attention: Attention[] }) {
  const routeOf = useAnswerRoute(w)
  const gates = isLegacySession(s) ? [] : s.gates.filter((g) => g.state === 'pending')
  if (gates.length === 0) return null
  return (
    <ul className="mt-4 space-y-2">
      {gates.map((g) => {
        const item = attention.find((a) => a.kind === 'gate' && a.workspace === w.id && a.session === s.session && a.key === g.gate)
        const answered = g.answer_recorded !== null
        const route = answered ? null : routeOf(item)
        return (
          <li
            key={g.gate}
            className={`flex flex-wrap items-center gap-x-3 gap-y-1 rounded-md px-3 py-2 text-sm ring-1 ring-inset ${
              answered ? 'bg-zinc-100 ring-zinc-500/20 dark:bg-zinc-900 dark:ring-zinc-700' : 'bg-amber-50 text-amber-950 ring-amber-600/25 dark:bg-amber-400/10 dark:text-amber-200 dark:ring-amber-400/30'
            }`}
          >
            {answered ? <IconCheck /> : <IconPause />}
            <span className={`min-w-0 flex-1 ${wrap}`}>
              <strong className="font-semibold">{answered ? 'Answered, not picked up yet:' : 'Waiting for you:'}</strong> {item?.asked ? <Plain text={upperFirst(item.asked)} /> : <>gate <Plain text={g.gate} /></>}
              {!answered && !route && item?.how && <>. {/* The overview of a failed session tells how to retry, not how to answer. */}<Plain text={upperFirst(item.how)} /></>}
            </span>
            <Link to={route ?? { kind: 'session', workspace: w.id, session: s.session }} className="font-medium">
              {route ? 'Read and answer' : 'See the overview'}
            </Link>
          </li>
        )
      })}
    </ul>
  )
}
