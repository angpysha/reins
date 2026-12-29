import { describe, expect, test } from 'vitest'
import type { Hub } from '../api/types'
import { hub, workspaceNamed } from '../fixtures'
import { defaultView, homeList, matchesStatus, ownInstall, parentOf, readView, sessionsIn, topLevel, unroutedCards, usedBy } from './hub'
import type { HomeView } from './hub'

const names = (view: Partial<HomeView>, from: Hub = hub) => homeList(from, { ...defaultView, ...view }).shown.map((w) => w.name)

describe('home list', () => {
  test('hides temporary workspaces and counts them', () => {
    const list = homeList(hub, defaultView)
    expect(list.temporary).toBe(1)
    expect(list.shown.some((w) => w.temporary)).toBe(false)
    expect(list.total).toBe(topLevel(hub).length - 1)
    expect(names({ temporary: true })).toContain('reins-try')
  })

  test('shows an install inside another workspace only there', () => {
    const platform = workspaceNamed('platform')
    const auth = workspaceNamed('auth-service')
    expect(names({})).not.toContain('auth-service')
    expect(ownInstall(hub, platform, platform.repos[0]!)?.id).toBe(auth.id)
    expect(parentOf(hub, auth)?.id).toBe(platform.id)
  })

  test('an install that names itself is not lost', () => {
    const w = workspaceNamed('billing')
    const odd: Hub = { ...hub, workspaces: [{ ...w, repos: w.repos.map((r) => ({ ...r, own_install: w.id })) }] }
    expect(topLevel(odd)).toHaveLength(1)
  })

  test('attention first, then what runs, then what cannot be read, then idle', () => {
    expect(names({})).toEqual(['media', 'billing', 'notifications', 'Shop', 'platform', 'landing-page', 'old-site', 'reporting', 'inventory'])
  })

  test('sorts by name and by last update', () => {
    expect(names({ sort: 'name' })).toEqual(['billing', 'inventory', 'landing-page', 'media', 'notifications', 'old-site', 'platform', 'reporting', 'Shop'])
    expect(names({ sort: 'updated' }).slice(0, 5)).toEqual(['notifications', 'Shop', 'media', 'platform', 'billing'])
  })

  test.each([
    ['shop-api', ['Shop']],
    ['SHOP storefront', ['Shop']],
    ['work/billing', ['billing']],
    ['weekly-digest', ['notifications']],
    ['passkeys', ['platform']],
    ['nothing like this', []],
    ['  ', names({})],
  ])('search %j', (query, found) => expect(names({ query })).toEqual(found))

  test('status filter looks at the workspace, its repos and installs inside it', () => {
    expect(names({ status: 'waiting_on_gate' })).toEqual(['notifications', 'Shop'])
    expect(names({ status: 'in_progress' })).toEqual(['media', 'Shop', 'platform'])
    expect(names({ status: 'failed' })).toEqual(['media', 'billing'])
    expect(names({ status: 'unavailable' })).toEqual(['platform', 'landing-page', 'old-site', 'reporting'])
    expect(names({ status: 'idle' })).toEqual(['inventory'])
    expect(matchesStatus(hub, workspaceNamed('Shop'), 'idle')).toBe(false)
  })

  test('the counts on the filters follow the search', () => {
    expect(homeList(hub, { ...defaultView, query: 'shop' }).perStatus).toEqual({ all: 1, waiting_on_gate: 1, failed: 0, in_progress: 1, idle: 0, unavailable: 0 })
  })

  test('a stored view with bad values falls back to the defaults', () => {
    expect(readView(null)).toEqual(defaultView)
    expect(readView({ query: 3, status: 'gone', sort: 'constructor', temporary: 'yes' })).toEqual(defaultView)
    expect(readView({ query: 'a', status: 'failed', sort: 'name', temporary: true })).toEqual({ query: 'a', status: 'failed', sort: 'name', temporary: true })
  })
})

describe('a two-repo workspace with a gate open (SC-001)', () => {
  const shop = workspaceNamed('Shop')

  test('the workspace waits, one repo is in progress, the other idle', () => {
    expect(shop.status).toBe('waiting_on_gate')
    expect(shop.repos.map((r) => [r.id, r.status])).toEqual([['shop-api', 'in_progress'], ['shop-web', 'idle']])
  })

  test('the gate stays with the workspace', () => {
    expect(unroutedCards(shop).map((x) => x.card.key)).toEqual(['review-tasks'])
  })

  test('dependencies and sessions of a repo', () => {
    expect(usedBy(shop, 'shop-api').map((r) => r.id)).toEqual(['shop-web'])
    expect(usedBy(shop, 'shop-web')).toEqual([])
    expect(sessionsIn(shop, 'shop-web').map((s) => s.session)).toEqual(['20261219-product-search'])
  })
})
