import type { Attention, CurrentCard, Hub, Repo, Session, Workspace } from '../api/types'

// Reading the document: lookups, and which workspaces the home page shows in which order.

export const findWorkspace = (hub: Hub, id: string) => hub.workspaces.find((w) => w.id === id)
export const findRepo = (w: Workspace, id: string) => w.repos.find((r) => r.id === id)
export const findSession = (w: Workspace, name: string) => w.sessions.find((s) => s.session === name)

/** The folder a session works in, where its commands are run: its copy of the workspace, or the workspace. */
export const folderOf = (w: Workspace, name: string) => findSession(w, name)?.copy ?? w.path

/** An install without a repo table has one repo, itself. */
export const isSelfRepo = (r: Pick<Repo, 'id'>) => r.id === '.'
export const repoName = (id: string) => (id === '.' ? 'Workspace folder' : id)

/** The registered install a repo is itself (FR-005). */
export const ownInstall = (hub: Hub, w: Workspace, r: Repo): Workspace | undefined =>
  r.own_install === null || r.own_install === w.id ? undefined : findWorkspace(hub, r.own_install)

/** The workspaces that are a repo of `w` and shown inside it. */
export const nestedInstalls = (hub: Hub, w: Workspace): Workspace[] =>
  w.repos.map((r) => ownInstall(hub, w, r)).filter((x): x is Workspace => x !== undefined)

/** The workspace that lists `w` as one of its repos. */
export const parentOf = (hub: Hub, w: Workspace): Workspace | undefined =>
  hub.workspaces.find((p) => p.id !== w.id && p.repos.some((r) => r.own_install === w.id))

/** FR-005: an install that is a repo of another workspace is shown once, inside that workspace. */
export function topLevel(hub: Hub): Workspace[] {
  const inside = new Set(hub.workspaces.flatMap((w) => nestedInstalls(hub, w).map((n) => n.id)))
  return hub.workspaces.filter((w) => !inside.has(w.id))
}

/** What runs in the workspace but in no repo (FR-003): steps on specs or docs, and gates. */
export function unroutedCards(w: Workspace): { session: Session; card: CurrentCard }[] {
  return w.sessions.flatMap((session) => session.current.filter((c) => c.repo === null).map((card) => ({ session, card })))
}

export const stepsIn = (s: Session, repo: string) => s.steps.filter((x) => x.repo === repo)
export const sessionsIn = (w: Workspace, repo: string) => w.sessions.filter((s) => s.repos.includes(repo) || stepsIn(s, repo).length > 0)
export const usedBy = (w: Workspace, repo: string) => w.repos.filter((r) => r.depends_on.includes(repo))

export const isAnswered = (a: Attention) => a.answer_recorded !== null

// ---------------------------------------------------------------------------
// Home: filter and sort
// ---------------------------------------------------------------------------

export const statusFilters = ['all', 'waiting_on_gate', 'failed', 'in_progress', 'idle', 'unavailable'] as const
export type StatusFilter = (typeof statusFilters)[number]
export const sortOrders = ['attention', 'updated', 'name'] as const
export type SortOrder = (typeof sortOrders)[number]

export interface HomeView {
  query: string
  status: StatusFilter
  sort: SortOrder
  temporary: boolean
}

export const defaultView: HomeView = { query: '', status: 'all', sort: 'attention', temporary: false }

/** A stored view with every bad value replaced by its default. */
export function readView(raw: unknown): HomeView {
  const o = typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>) : {}
  return {
    query: typeof o.query === 'string' ? o.query : defaultView.query,
    status: statusFilters.find((s) => s === o.status) ?? defaultView.status,
    sort: sortOrders.find((s) => s === o.sort) ?? defaultView.sort,
    temporary: o.temporary === true,
  }
}

const withNested = (hub: Hub, w: Workspace) => [w, ...nestedInstalls(hub, w)]

/** Every word of the query must appear somewhere: name, path, repo, or session. */
export function matchesQuery(hub: Hub, w: Workspace, query: string): boolean {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean)
  if (words.length === 0) return true
  const text = withNested(hub, w)
    .flatMap((x) => [x.name, x.path, ...x.repos.flatMap((r) => [r.id, r.path, r.role ?? '', r.git?.branch ?? '']), ...x.sessions.map((s) => s.session), ...x.copies.map((c) => c.path)])
    .join('\n')
    .toLowerCase()
  return words.every((word) => text.includes(word))
}

/**
 * A workspace matches when it, one of its repos or an install inside it has the status: with a gate open and a step
 * running in one repo it is found under both. `idle` means nothing at all is going on.
 */
export function matchesStatus(hub: Hub, w: Workspace, status: StatusFilter): boolean {
  if (status === 'all') return true
  const all = withNested(hub, w)
  if (status === 'idle') return all.every((x) => x.status === 'idle' && x.availability === 'ok')
  if (status === 'unavailable' && all.some((x) => x.availability !== 'ok')) return true
  return all.some((x) => x.status === status || x.repos.some((r) => r.status === status))
}

const rank = (w: Workspace): number => {
  if (w.status === 'failed') return 0
  if (w.status === 'waiting_on_gate') return 1
  if (w.status === 'in_progress') return 2
  return w.availability !== 'ok' || w.status === 'unavailable' ? 3 : 4
}

export function sortWorkspaces(hub: Hub, list: Workspace[], order: SortOrder): Workspace[] {
  const name = (a: Workspace, b: Workspace) => a.name.localeCompare(b.name) || a.path.localeCompare(b.path)
  const updated = (w: Workspace) => Math.max(...withNested(hub, w).map((x) => Date.parse(x.updated_at ?? '') || 0))
  const byRank = (w: Workspace) => Math.min(...withNested(hub, w).map(rank))
  return [...list].sort((a, b) => {
    if (order === 'name') return name(a, b)
    if (order === 'attention' && byRank(a) !== byRank(b)) return byRank(a) - byRank(b)
    return updated(b) - updated(a) || name(a, b)
  })
}

export interface HomeList {
  shown: Workspace[]
  /** Workspaces the filters apply to: all, or all but the temporary ones. */
  total: number
  temporary: number
  /** Matches per status with the same search, for the filter labels. */
  perStatus: Record<StatusFilter, number>
}

export function homeList(hub: Hub, view: HomeView): HomeList {
  const top = topLevel(hub)
  const temporary = top.filter((w) => w.temporary).length
  const pool = view.temporary ? top : top.filter((w) => !w.temporary)
  const found = pool.filter((w) => matchesQuery(hub, w, view.query))
  const perStatus = Object.fromEntries(
    statusFilters.map((s) => [s, found.filter((w) => matchesStatus(hub, w, s)).length]),
  ) as Record<StatusFilter, number>
  const shown = sortWorkspaces(hub, found.filter((w) => matchesStatus(hub, w, view.status)), view.sort)
  return { shown, total: pool.length, temporary, perStatus }
}
