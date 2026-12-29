import { useCallback, useEffect, useMemo, useState, useSyncExternalStore } from 'react'
import type { ReactNode } from 'react'
import { findRepo, findSession, findWorkspace, readView, repoName } from '../lib/hub'
import type { HomeView } from '../lib/hub'
import { formatRoute, parseRoute } from '../lib/route'
import type { Route } from '../lib/route'
import { load, save } from '../lib/storage'
import { readUsageView } from '../lib/usage'
import type { UsageView } from '../lib/usage'
import { DataTimeContext, NowContext, ServerContext, useClock, useHash, useScrollMemory } from '../state/browser'
import type { HubSource, SourceState } from '../state/hubSource'
import { AgentsTab } from './AgentsTab'
import { GateAnswer, ReviewAnswer } from './AnswerPage'
import { BoardTab } from './BoardTab'
import { GraphTab } from './GraphTab'
import { HomePage } from './HomePage'
import { KeyPage } from './KeyPage'
import { Layout } from './Layout'
import type { Crumb } from './Layout'
import { RepoPage } from './RepoPage'
import { SessionPage } from './SessionPage'
import { SessionTab, tabName } from './SessionTabs'
import { UsagePage } from './UsagePage'
import { WorkspacePage } from './WorkspacePage'
import { Link, PageTitle, card, muted, wrap } from './kit'

export function App({ source }: { source: HubSource }) {
  const state = useSyncExternalStore(source.subscribe, source.getState, source.getState)
  useEffect(() => source.start(), [source])
  const hash = useHash()
  const now = useClock()
  // The filters live here, so they survive a visit to another page; the tab storage keeps them over a reload.
  const [view, setView] = useState<HomeView>(() => readView(load('home')))
  const onView = useCallback((next: HomeView) => {
    setView(next)
    save('home', next)
  }, [])
  const [usage, setUsage] = useState<UsageView>(() => readUsageView(load('usage')))
  const onUsage = useCallback((next: UsageView) => {
    setUsage(next)
    save('usage', next)
  }, [])
  const route = parseRoute(hash)
  // The tabs of one session are one place.
  const place = 'session' in route && route.kind !== 'review' && route.kind !== 'gate' ? formatRoute({ kind: 'session', workspace: route.workspace, session: route.session }) : hash
  useScrollMemory(hash, state.hub !== null, place)

  const title = screen(route, state).title
  useEffect(() => {
    document.title = title ? `${title} · reins` : 'reins dashboard'
  }, [title])

  return (
    // Data can be newer than the last tick of the clock.
    <NowContext value={Math.max(now, state.receivedAt ?? 0)}>
      <Screen route={route} state={state} source={source} view={view} onView={onView} usage={usage} onUsage={onUsage} />
    </NowContext>
  )
}

interface ScreenProps {
  route: Route
  state: SourceState
  source: HubSource
  view: HomeView
  onView: (next: HomeView) => void
  /** Period and order of the usage numbers, the same on every page that shows them. */
  usage: UsageView
  onUsage: (next: UsageView) => void
}

/** Everything on screen for one route and one state of the data. */
export function Screen(props: ScreenProps) {
  const { source, state } = props
  const server = useMemo(() => ({ live: state.mode === 'live', refresh: source.refresh }), [source, state.mode])
  return (
    <ServerContext value={server}>
      <Page {...props} />
    </ServerContext>
  )
}

function Page({ route, state, source, view, onView, usage, onUsage }: ScreenProps) {
  const { hub } = state
  if (route.kind === 'key' && (!hub || state.mode === 'live')) {
    // It must work while the workspaces are still being read: a terminal waits for it.
    return (
      <Layout state={state} crumbs={[{ label: 'Keys' }]} page="key">
        <KeyPage hub={hub} live={state.mode === 'live'} />
      </Layout>
    )
  }
  if (!hub) {
    return (
      <Layout state={state}>
        {state.error ? (
          <Message title={state.mode === 'live' ? 'The server does not answer' : 'No data'}>
            {state.error}
            {state.mode === 'live' && '. Is reins dashboard --serve still running? The page keeps trying.'}
          </Message>
        ) : (
          <Message title="Loading">Reading the workspaces…</Message>
        )}
      </Layout>
    )
  }
  const found = screen(route, state)
  let page: ReactNode
  if (route.kind === 'home') {
    page = <HomePage hub={hub} view={view} onView={onView} />
  } else if (route.kind === 'usage') {
    page = <UsagePage hub={hub} view={usage} onView={onUsage} />
  } else if (route.kind === 'key') {
    page = <KeyPage hub={hub} live={false} />
  } else {
    const workspace = route.kind === 'not_found' ? undefined : findWorkspace(hub, route.workspace)
    const repo = workspace && route.kind === 'repo' ? findRepo(workspace, route.repo) : undefined
    const session = workspace && 'session' in route ? findSession(workspace, route.session) : undefined
    if (workspace && route.kind === 'workspace') page = <WorkspacePage hub={hub} workspace={workspace} usage={usage} onUsage={onUsage} />
    else if (workspace && repo) page = <RepoPage hub={hub} workspace={workspace} repo={repo} />
    else if (workspace && session && route.kind === 'review') page = <ReviewAnswer key={formatRoute(route)} hub={hub} workspace={workspace} session={session.session} round={route.round} />
    else if (workspace && session && route.kind === 'gate') page = <GateAnswer key={formatRoute(route)} hub={hub} workspace={workspace} session={session.session} gate={route.gate} />
    else if (workspace && session && (route.kind === 'board' || route.kind === 'graph' || route.kind === 'agents'))
      page = (
        <SessionTab key={formatRoute(route)} workspace={workspace} session={session} attention={hub.attention} tab={route.kind}>
          {route.kind === 'board' ? <BoardTab workspace={workspace} session={session} /> : route.kind === 'graph' ? <GraphTab session={session} /> : <AgentsTab workspace={workspace} session={session} card={route.card} />}
        </SessionTab>
      )
    else if (workspace && session) page = <SessionPage workspace={workspace} session={session} source={source} attention={hub.attention} />
    else
      page = (
        <Message title="Not found">
          {route.kind === 'not_found'
            ? 'There is no page at this address.'
            : !workspace
              ? 'This workspace is not in the registry.'
              : `The workspace ${workspace.name} has no ${route.kind === 'repo' ? 'repo' : 'session'} with this name.`}
          <span className="mt-4 flex flex-wrap justify-center gap-x-4 gap-y-2">
            {workspace && <Link to={{ kind: 'workspace', workspace: workspace.id }}>Back to {workspace.name}</Link>}
            <Link to={{ kind: 'home' }}>Back to all workspaces</Link>
          </span>
        </Message>
      )
  }
  const madeAt = Date.parse(hub.generated_at)
  return (
    <DataTimeContext value={Number.isNaN(madeAt) ? null : madeAt}>
      <Layout state={state} crumbs={found.crumbs} page={route.kind}>
        {page}
      </Layout>
    </DataTimeContext>
  )
}

/** Breadcrumbs and window title of a route. */
export function screen(route: Route, state: SourceState): { title: string; crumbs: Crumb[] } {
  if (route.kind === 'key') return { title: 'Keys', crumbs: [{ label: 'Keys' }] }
  if (route.kind === 'home' || !state.hub) return { title: '', crumbs: [] }
  if (route.kind === 'usage') return { title: 'Usage', crumbs: [{ label: 'Usage' }] }
  const workspace = route.kind === 'not_found' ? undefined : findWorkspace(state.hub, route.workspace)
  const missing = { title: 'Not found', crumbs: [{ label: 'Not found' }] }
  if (!workspace) return missing
  if (route.kind === 'workspace') return { title: workspace.name, crumbs: [{ label: workspace.name }] }
  const parent: Crumb = { label: workspace.name, to: { kind: 'workspace', workspace: workspace.id } }
  if (route.kind === 'repo' && findRepo(workspace, route.repo)) {
    const name = repoName(route.repo)
    return { title: `${name}, ${workspace.name}`, crumbs: [parent, { label: name }] }
  }
  if ('session' in route && route.kind !== 'session' && findSession(workspace, route.session)) {
    const label = route.kind === 'review' ? `Review ${route.round}` : route.kind === 'gate' ? route.gate : tabName[route.kind]
    const above: Crumb = { label: route.session, to: { kind: 'session', workspace: workspace.id, session: route.session } }
    return { title: `${label}, ${route.session}`, crumbs: [parent, above, { label }] }
  }
  if (route.kind === 'session' && findSession(workspace, route.session)) {
    return { title: `${route.session}, ${workspace.name}`, crumbs: [parent, { label: route.session }] }
  }
  return { ...missing, crumbs: [parent, ...missing.crumbs] }
}

function Message({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div className={`mx-auto mt-12 max-w-lg p-8 text-center ${card}`}>
      <PageTitle>{title}</PageTitle>
      <p className={`mt-2 text-sm ${muted} ${wrap}`}>{children}</p>
    </div>
  )
}
