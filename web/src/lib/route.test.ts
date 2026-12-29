import { describe, expect, test } from 'vitest'
import { formatRoute, parseRoute } from './route'
import type { Route } from './route'

describe('routes', () => {
  test.each<[string, Route]>([
    ['', { kind: 'home' }],
    ['#', { kind: 'home' }],
    ['#/', { kind: 'home' }],
    ['#/usage', { kind: 'usage' }],
    ['#/usage/', { kind: 'usage' }],
    ['#/key', { kind: 'key' }],
    ['#/w/abc', { kind: 'workspace', workspace: 'abc' }],
    ['#/w/abc/', { kind: 'workspace', workspace: 'abc' }],
    ['#/w/abc/repo/.', { kind: 'repo', workspace: 'abc', repo: '.' }],
    ['#/w/abc/repo/shop-api', { kind: 'repo', workspace: 'abc', repo: 'shop-api' }],
    ['#/w/abc/session/a%2Fb%20c', { kind: 'session', workspace: 'abc', session: 'a/b c' }],
    ['#/w/abc/session/s/board', { kind: 'board', workspace: 'abc', session: 's' }],
    ['#/w/abc/session/s/board/', { kind: 'board', workspace: 'abc', session: 's' }],
    ['#/w/abc/session/s/graph', { kind: 'graph', workspace: 'abc', session: 's' }],
    ['#/w/abc/session/s/agents', { kind: 'agents', workspace: 'abc', session: 's' }],
    ['#/w/abc/session/s/agents/fan__impl__1', { kind: 'agents', workspace: 'abc', session: 's', card: 'fan__impl__1' }],
    // sessions with the names of tabs
    ['#/w/abc/session/board', { kind: 'session', workspace: 'abc', session: 'board' }],
    ['#/w/abc/session/board/graph', { kind: 'graph', workspace: 'abc', session: 'board' }],
    ['#/w/abc/session/a%2Fboard', { kind: 'session', workspace: 'abc', session: 'a/board' }],
    ['#/w/abc/session/s/review/2', { kind: 'review', workspace: 'abc', session: 's', round: 2 }],
    ['#/w/abc/session/s/gate/review-plan', { kind: 'gate', workspace: 'abc', session: 's', gate: 'review-plan' }],
  ])('%s', (hash, route) => expect(parseRoute(hash)).toEqual(route))

  test.each(['#/usage/x', '#/key/x', '#/w', '#/w/', '#/x/abc', '#/w/abc/repo', '#/w/abc/repo/', '#/w/abc/skill/x', '#/w/abc/repo/a/b', '#/w/%E0%A4%A', '#//w/a', '#/w/abc/session/s/review', '#/w/abc/session/s/review/0', '#/w/abc/session/s/review/x', '#/w/abc/session/s/gate/', '#/w/abc/repo/r/gate/g', '#/w/abc/session/s/gate/g/x', '#/w/abc/session/s/overview', '#/w/abc/session/s/board/x', '#/w/abc/session/s/agents/a/b', '#/w/abc/session//board', '#/w/abc/repo/r/board', '#/w/abc/repo/r/agents/x'])('%s is not found', (hash) =>
    expect(parseRoute(hash)).toEqual({ kind: 'not_found' }),
  )

  test.each<Route>([
    { kind: 'home' },
    { kind: 'usage' },
    { kind: 'key' },
    { kind: 'workspace', workspace: 'abc' },
    { kind: 'repo', workspace: 'abc', repo: '.' },
    { kind: 'repo', workspace: 'abc', repo: 'a/b#c?d%' },
    { kind: 'session', workspace: 'abc', session: '20261222-запит "x"' },
    { kind: 'board', workspace: 'abc', session: 'a/b' },
    { kind: 'graph', workspace: 'abc', session: 'graph' },
    { kind: 'agents', workspace: 'abc', session: 'a/b' },
    { kind: 'agents', workspace: 'abc', session: 'agents', card: 'fix/1 #a' },
    { kind: 'review', workspace: 'abc', session: 'a/b', round: 12 },
    { kind: 'gate', workspace: 'abc', session: 'a/b', gate: 'g/h' },
  ])('survives a round trip: %o', (route) => {
    // What the browser gives back from an address with this hash.
    expect(parseRoute(new URL(formatRoute(route), 'http://localhost/').hash)).toEqual(route)
  })
})
