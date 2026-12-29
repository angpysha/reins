// Screen addresses live in the URL hash, so they also work for a page opened from disk.

export type Route =
  | { kind: 'home' }
  | { kind: 'usage' }
  | { kind: 'key' }
  | { kind: 'workspace'; workspace: string }
  | { kind: 'repo'; workspace: string; repo: string }
  | { kind: 'session'; workspace: string; session: string }
  | { kind: 'board'; workspace: string; session: string }
  | { kind: 'graph'; workspace: string; session: string }
  /** `card`: the step whose agent is picked at first. */
  | { kind: 'agents'; workspace: string; session: string; card?: string }
  | { kind: 'review'; workspace: string; session: string; round: number }
  | { kind: 'gate'; workspace: string; session: string; gate: string }
  | { kind: 'not_found' }

const notFound: Route = { kind: 'not_found' }

/** Parses `location.hash` (with or without `#`). Anything malformed is `not_found`. */
export function parseRoute(hash: string): Route {
  const path = hash.replace(/^#/, '').replace(/^\//, '')
  if (path === '') return { kind: 'home' }
  let parts: string[]
  try {
    parts = path.replace(/\/$/, '').split('/').map(decodeURIComponent)
  } catch {
    return notFound
  }
  const [root, workspace, section, item, asks, what] = parts
  if (root === 'usage' && parts.length === 1) return { kind: 'usage' }
  if (root === 'key' && parts.length === 1) return { kind: 'key' }
  if (root !== 'w' || !workspace || parts.length === 3 || parts.length > 6) return notFound
  if (section === undefined) return { kind: 'workspace', workspace }
  if (!item) return notFound
  if (parts.length === 5) return section === 'session' && (asks === 'board' || asks === 'graph' || asks === 'agents') ? { kind: asks, workspace, session: item } : notFound
  if (parts.length === 6) {
    if (section !== 'session' || !what) return notFound
    if (asks === 'agents') return { kind: 'agents', workspace, session: item, card: what }
    if (asks === 'gate') return { kind: 'gate', workspace, session: item, gate: what }
    return asks === 'review' && /^[1-9]\d{0,5}$/.test(what) ? { kind: 'review', workspace, session: item, round: Number(what) } : notFound
  }
  if (section === 'repo') return { kind: 'repo', workspace, repo: item }
  if (section === 'session') return { kind: 'session', workspace, session: item }
  return notFound
}

/** Inverse of `parseRoute`: the hash of a route, with every segment encoded. */
export function formatRoute(route: Route): string {
  const e = encodeURIComponent
  switch (route.kind) {
    case 'usage':
      return '#/usage'
    case 'key':
      return '#/key'
    case 'workspace':
      return `#/w/${e(route.workspace)}`
    case 'repo':
      return `#/w/${e(route.workspace)}/repo/${e(route.repo)}`
    case 'review':
      return `#/w/${e(route.workspace)}/session/${e(route.session)}/review/${route.round}`
    case 'gate':
      return `#/w/${e(route.workspace)}/session/${e(route.session)}/gate/${e(route.gate)}`
    case 'board':
    case 'graph':
      return `#/w/${e(route.workspace)}/session/${e(route.session)}/${route.kind}`
    case 'agents':
      return `#/w/${e(route.workspace)}/session/${e(route.session)}/agents${route.card === undefined ? '' : `/${e(route.card)}`}`
    case 'session':
      return `#/w/${e(route.workspace)}/session/${e(route.session)}`
    default:
      return '#/'
  }
}
