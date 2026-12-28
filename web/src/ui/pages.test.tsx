import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, test } from 'vitest'
import { normalizeHub } from '../api/normalize'
import type { CardSession, Hub } from '../api/types'
import { hub, reports, workspaceNamed } from '../fixtures'
import { defaultView } from '../lib/hub'
import type { HomeView } from '../lib/hub'
import { parseRoute } from '../lib/route'
import { defaultUsageView } from '../lib/usage'
import type { UsageView } from '../lib/usage'
import { NowContext } from '../state/browser'
import { createHubSource } from '../state/hubSource'
import type { SourceState } from '../state/hubSource'
import { Screen, screen } from './App'
import { AskView, DeskState } from './KeyPage'
import { ReportView } from './SessionPage'
import { StepRow } from './StepTable'
import { AttemptList } from './usage'

const now = Date.parse('2026-12-22T14:00:00Z')
const live: SourceState = { mode: 'live', hub, receivedAt: now, error: null }

const source = createHubSource({
  block: JSON.stringify({ hub, reports }),
  fromDisk: true,
  fetch: () => Promise.reject(new Error('no requests in tests')),
  now: () => now,
  isVisible: () => true,
  onVisibility: () => () => {},
})

const markup = (hash: string, state: SourceState = live, view: Partial<HomeView> = {}, at = now, usage: Partial<UsageView> = {}) =>
  renderToStaticMarkup(
    <NowContext value={at}>
      <Screen route={parseRoute(hash)} state={state} source={source} view={{ ...defaultView, ...view }} onView={() => {}} usage={{ ...defaultUsageView, ...usage }} onUsage={() => {}} />
    </NowContext>,
  )

/** Visible text, tags removed. */
const text = (html: string) => html.replace(/<[^>]*>/g, ' ').replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&gt;/g, '>').replace(/&lt;/g, '<').replace(/&amp;/g, '&').replace(/\s+/g, ' ')
const page = (...args: Parameters<typeof markup>) => text(markup(...args))
const usagePage = (usage: Partial<UsageView> = {}, h: Hub = hub) => page('#/usage', { ...live, hub: h }, {}, now, usage)
const to = (name: string, rest = '') => `#/w/${workspaceNamed(name).id}${rest}`

describe('home', () => {
  const home = page('#/')

  test('the attention list comes before the workspaces', () => {
    expect(home.indexOf('Waiting on you (4)')).toBeGreaterThan(-1)
    expect(home.indexOf('Waiting on you (4)')).toBeLessThan(home.indexOf('Workspaces'))
  })

  test('a gate says where it is, since when and how it is answered', () => {
    expect(home).toContain('Gate review-tasks since 3 h ago Shop / 20261222-checkout-coupons')
    expect(home).toContain('Answer in the host chat (claude, cursor) with the gate word')
    expect(home).toContain('reins step next 20261222-checkout-coupons')
    expect(home).toContain('/Users/you/work/shop')
  })

  test('failed and refused runs say what to do', () => {
    expect(home).toContain('Step implement since 1 h ago billing / Workspace folder / 20261222-rounding-fix')
    expect(home).toContain('reins step next 20261222-rounding-fix --retry implement')
    expect(home).toContain('The tool will not continue this run')
  })

  test('a recorded answer is not asked for again', () => {
    expect(home).toContain('Answered, not picked up yet (1)')
    expect(home).toContain('Answered in the host chat (claude): approve . The tool has not picked it up yet.')
  })

  test('an empty list is calm', () => {
    expect(page('#/', { ...live, hub: { ...hub, attention: [] } })).toContain('Nothing is waiting on you.')
  })

  test('workspaces show their repos and what runs there', () => {
    expect(home).toMatch(/shop-api In progress Orders and catalogue API feature\/checkout-coupons 7 changed files Running fan__impl__1 in 20261222-checkout-coupons/)
    expect(home).toMatch(/shop-web Idle Storefront main No changes Nothing runs here/)
    expect(home).toContain('In the workspace, not in one repo')
  })

  test('workspaces that cannot be read say why', () => {
    for (const word of ['Folder not found', 'Manifest error', 'Not installed', 'Git state not known']) expect(home).toContain(word)
  })

  test('temporary workspaces are hidden with their number', () => {
    expect(home).toContain('Show temporary (1 hidden)')
    expect(home).not.toContain('reins-try')
    expect(page('#/', live, { temporary: true })).toContain('reins-try')
  })

  test('no match and no workspaces are different messages', () => {
    expect(page('#/', live, { query: 'zzz' })).toContain('No workspace matches')
    expect(page('#/', { ...live, hub: { ...hub, workspaces: [], attention: [] } })).toContain('No workspace is registered yet')
  })
})

describe('workspace', () => {
  test('repos, sessions, skills, decisions and setup', () => {
    const shop = page(to('Shop'))
    for (const part of [
      'Depends on: shop-api', '20261219-product-search', '4 secret events', 'Shared code-review-checklist', 'Agent developer', 'Your own shop-copy-style',
      'review-plan plan 9 approve 6, reject 3', '26 decisions in total, and 2 older ones that a later one replaced', 'Spec Kit Ready', 'Constitution Present', 'Vision: one checkout for every shop', 'Dispatch native-subagent',
    ]) expect(shop).toContain(part)
  })

  test('an install inside another workspace is shown there and links back', () => {
    const platform = page(to('platform'))
    expect(platform).toContain('Has its own install: auth-service In progress')
    expect(platform).toContain('20261222-passkeys')
    expect(platform).toContain('The folder gateway does not exist')
    expect(page(to('auth-service'))).toContain('This install is also a repo of platform')
  })

  test.each(['old-site', 'reporting', 'landing-page', 'inventory'])('%s has a sensible page', (name) => {
    const w = page(to(name))
    expect(w).toContain('Repos')
    expect(w).not.toContain('undefined')
  })
})

describe('repo', () => {
  test('state, dependencies both ways and routed steps', () => {
    const api = page(to('Shop', '/repo/shop-api'))
    for (const part of ['feature/checkout-coupons', '4f1c2ab', 'Used by shop-web', 'Depends on Nothing', 'fan__impl__1', '20261219-product-search']) expect(api).toContain(part)
    expect(api).not.toContain('review-tasks')
    expect(page(to('Shop', '/repo/shop-web'))).toContain('Depends on shop-api')
  })

  test('the only repo of a plain install, and a repo with its own install', () => {
    expect(page(to('billing', '/repo/.'))).toContain('this is the workspace folder itself')
    expect(page(to('platform', '/repo/auth-service'))).toContain('also registered as an install of its own')
  })
})

test('a repo with its own install keeps the note when that install is not in the document', () => {
  const alone: Hub = { ...hub, workspaces: hub.workspaces.filter((w) => w.name !== 'auth-service') }
  expect(page('#/', { ...live, hub: alone })).toContain('Has its own install')
  expect(page(to('platform', '/repo/auth-service'), { ...live, hub: alone })).toContain('also registered as an install of its own')
})

describe('session', () => {
  test('steps, gates, secret events and problems', () => {
    const s = page(to('Shop', '/session/20261219-product-search'))
    expect(s).toMatch(/fan__impl__1 Task task-25 Done shop-web developer implement, strong model 3 2 2 h 20 min/)
    expect(s).toContain('review-plan Rejected reject Not attested')
    expect(s).toContain('review-spec Approved approve Human, in chat')
    expect(s).toContain('Found in files generic-api-key shop-api/config/payments.example.json:14')
    expect(s).toContain('gitleaks timed out')
    expect(s).toContain('1 malformed line(s) skipped')
  })

  test('a running step says how long it has been out', () => {
    expect(page(to('Shop', '/session/20261222-checkout-coupons'))).toContain('19 min so far')
    // Looked at a day later, the snapshot still tells how long it was out when the data was made.
    expect(page(to('Shop', '/session/20261222-checkout-coupons'), source.getState(), {}, now + 86_400_000)).toContain('19 min so far')
  })

  test('a legacy session is legacy, never running', () => {
    const s = page(to('inventory', '/session/20260930-stock-import'))
    expect(s).toContain('Legacy: in progress')
    expect(s).toContain('nothing is running')
    expect(s).not.toContain('Running')
    expect(page(to('inventory', '/session/20260918-spike'))).toContain('No run data')
  })

  test('the report is plain text', () => {
    const html = renderToStaticMarkup(<ReportView result={{ ok: true, text: '<b>x</b><script>1</script>' }} />)
    expect(html).toContain('&lt;b&gt;x&lt;/b&gt;&lt;script&gt;')
    expect(text(renderToStaticMarkup(<ReportView result={{ ok: false, error: 'The report was not found.' }} />))).toContain('not found')
  })
})

describe('usage page', () => {
  /** The text between two headings. */
  const part = (all: string, from: string, till: string) => all.slice(all.indexOf(from), all.indexOf(till, all.indexOf(from)))

  test('the numbers follow the period', () => {
    const tokens = (p: UsageView['period']) => /Tokens ([\d.]+M) Measured, ([\d,]+) calls/.exec(usagePage({ period: p }))?.slice(1)
    expect(tokens('7d')).toEqual(['116.4M', '1,077'])
    expect(tokens('30d')).toEqual(['130.6M', '1,268'])
    expect(tokens('all')).toEqual(['142.4M', '1,406'])
    const week = usagePage({ period: '7d', rank: 'tokens' })
    expect(week).toContain('16 Dec 2026 to 22 Dec 2026, days in UTC')
    expect(week).toContain('AI credits Does not apply No call of GitHub Copilot is known')
    // Every list, not only the figures: neither the Copilot session of 3 December nor the one of October is in the week.
    expect(week).not.toMatch(/platform|copilot-model|20261203|inventory|20261020/)
    expect(usagePage({ period: '30d', rank: 'tokens' })).toContain('20261203-rate-limits')
    expect(usagePage({ period: '30d', group: 'model' })).not.toContain('inventory')
    expect(usagePage({ period: 'all' })).toContain('20261020-barcode-labels')
    expect(usagePage({ period: 'all' })).toContain('Estimated dollars per week')
  })

  test('each split has its own names', () => {
    expect(part(usagePage({ group: 'agent' }), 'Who used it', 'What later attempts')).toMatch(/developer.*Orchestration \(the main chat\).*Total/)
    expect(part(usagePage({ group: 'repo' }), 'Who used it', 'What later attempts')).toMatch(/shop-api Shop .*In no single repo/)
    expect(part(usagePage({ group: 'model' }), 'Who used it', 'What later attempts')).toMatch(/claude-opus-5-6 Claude Code .*copilot-model-a GitHub Copilot/)
  })

  test('dollars and credits are apart and named, and what is missing is in words', () => {
    const all = usagePage()
    expect(all).toContain('Dollars are an estimate at API list price, not a bill')
    expect(all).toContain('Dollars estimate at API list price')
    expect(all).toContain('AI credits measured')
    expect(all).toContain('Missing from these numbers: the real use is higher')
    expect(all).toContain('5 of 20 cards have no data for at least one attempt')
    expect(all).toContain('40 calls of Claude Code have tokens but no known price')
    expect(all).toContain('14 calls of GitHub Copilot have tokens but no credits')
    expect(all).toContain('1 session not collected: 20261222-invoice-export')
    expect(all).toContain('1 session with a damaged usage file: 20261222-weekly-digest')
    // The workspace whose only card has no data is no zero.
    expect(all).toContain('notifications Not available: no data for its cards 1 of 1')
    // A Claude workspace has no credits at all, which is something else than missing ones.
    expect(part(all, 'Who used it', 'What later attempts')).toMatch(/billing \$9\.26 Does not apply 24,735,730/)
    expect(all).not.toMatch(/\$0\.00/)
  })

  test('the most expensive by one measure at a time, linked', () => {
    const usd = usagePage()
    expect(part(usd, 'Most expensive sessions', 'Most expensive steps')).toMatch(/20261219-product-search Shop.*20261222-checkout-coupons Shop/)
    expect(part(usd, 'Most expensive sessions', 'Most expensive steps')).toContain('Ranked by estimated dollars. 1 session has none and is left out')
    const byCredits = usagePage({ rank: 'credits' })
    expect(part(byCredits, 'Most expensive sessions', 'Most expensive steps')).not.toContain('20261219-product-search')
    expect(part(byCredits, 'Most expensive steps', 'zzz') || byCredits).toContain('fan__impl__0 developer, 1 attempt in 20261203-rate-limits , platform')
    expect(markup('#/usage')).toContain(`href="#/w/${workspaceNamed('Shop').id}/session/20261222-checkout-coupons"`)
    expect(usagePage({ period: '7d' })).not.toContain('Rank by AI credits')
  })

  test('later attempts', () => {
    expect(part(usagePage(), 'What later attempts cost', 'Most expensive sessions')).toMatch(/Trying steps again took [\d.]+% of the tokens, [\d.]+% of the estimated dollars, 24\.8% of the AI credits\. 1 later attempt has no data.*Later attempts and 1 attempt without data \$6\.26/)
  })

  test('cache read does not hide the rest', () => {
    const all = usagePage()
    expect(all).toMatch(/Enlarged: the [\d,]+ without cache read \([\d.]+% of all\)/)
    expect(all).toMatch(/Cache read is 9\d(\.\d)?% of all tokens and would hide the rest/)
  })

  test('temporary workspaces are left out, with their number', () => {
    expect(usagePage()).toContain('Show temporary workspaces (1 hidden)')
    expect(usagePage()).not.toContain('reins-try')
    expect(usagePage({ temporary: true })).toContain('reins-try')
  })

  test('a document without usage says "not collected" everywhere', () => {
    const old = normalizeHub(JSON.parse(JSON.stringify(hub, (key, value: unknown) => (key === 'usage' ? undefined : value))))!
    expect(usagePage({}, old)).toContain('Usage is not collected yet, so nothing is known')
    expect(page(to('Shop'), { ...live, hub: old })).toContain('Not collected. What the agents used here is not known; it is not zero')
    const s = page(to('Shop', '/session/20261222-checkout-coupons'), { ...live, hub: old })
    expect(s).toContain('What this session used is not known. It is not zero.')
    expect(s).toContain('reins usage collect 20261222-checkout-coupons')
  })

  test('a period without data is not zero', () => {
    const later = { ...hub, generated_at: '2027-03-01T10:00:00Z' }
    expect(usagePage({ period: '7d' }, later)).toContain('No usage is known for this period')
    expect(usagePage({ period: '7d' }, later)).toContain('Tokens No data')
  })

  test('the header links to it and marks it', () => {
    expect(markup('#/')).toMatch(/<a href="#\/usage"[^>]*>Usage<\/a>/)
    expect(markup('#/usage')).toMatch(/<a href="#\/usage" aria-current="page"/)
    expect(screen(parseRoute('#/usage'), live).title).toBe('Usage')
  })
})

describe('keys', () => {
  const request = { id: 'r1', kind: 'add' as const, name: 'mac', text: '', challenge: 'AQ', known: [] }
  const ask = (over: Partial<Parameters<typeof AskView>[0]> = {}) => text(renderToStaticMarkup(<AskView request={request} waits progress={{ state: 'ready' }} onGo={() => {}} {...over} />))

  test('a changed key is a warning with the command that removes all keys', () => {
    const home = page('#/')
    expect(home).toContain('Key changed The passkey mac (0A1B-2C3D-4E5F-6071) was added (signed with laptop); it can sign your answers since')
    expect(home).toContain('If not, remove all keys in a terminal: reins key reset')
  })

  test('every key is shown with its name, its date and where it is kept', () => {
    const keys = page('#/key')
    expect(keys).toMatch(/laptop SSH key .* ago a file with a passphrase SHA256:example/)
    expect(keys).toMatch(/mac Passkey 5 min ago Apple Passwords; also on your other devices with the same account 0A1B-2C3D-4E5F-6071/)
    expect(page('#/key', { ...live, hub: { ...hub, keys: [] } })).toContain('There is no key yet.')
    expect(screen(parseRoute('#/key'), live).title).toBe('Keys')
  })

  test('the page is there before the workspaces are read, since a terminal waits for it', () => {
    expect(page('#/key', { mode: 'live', hub: null, receivedAt: null, error: null })).toContain('Your keys')
  })

  test('the desk says what to do', () => {
    const desk = (state: 'none' | 'open', hostname = 'localhost') =>
      text(renderToStaticMarkup(<DeskState desk={state === 'open' ? { state, request: null } : { state }} here={{ hostname, port: '8765' }} />))
    expect(desk('none')).toContain('reins key add passkey')
    expect(desk('none')).toContain('This page can stay open')
    expect(desk('open')).toContain('Go on in the terminal')
    expect(desk('none', '127.0.0.1')).toContain('Open http://localhost:8765/#/key instead')
  })

  test('the human compares the fingerprint, and sees the text before signing', () => {
    expect(ask()).toContain('Make the passkey mac')
    expect(ask({ progress: { state: 'sent', print: '0A1B-2C3D-4E5F-6071' }, waits: false })).toContain('answer yes only when it is 0A1B-2C3D-4E5F-6071')
    expect(ask({ progress: { state: 'failed', why: 'It failed' } })).toContain('It failed')
    expect(ask({ waits: false })).toContain('does not wait for this any more')
    expect(ask({ request: { ...request, kind: 'sign', text: 'reins answer <b>' } })).toContain('reins answer <b>')
  })
})

describe('usage elsewhere', () => {
  test('a warning is not something that waits for an answer', () => {
    const home = page('#/')
    expect(home).toContain('Waiting on you (4)')
    expect(home).toContain('Warnings, nothing to answer (3)')
    expect(home).toContain('Usage limit The session is over a usage limit since')
    expect(home).toContain('24,735,730 tokens, over usage.limits.session_tokens 20,000,000')
    expect(home).toContain('A warning only: nothing is stopped and there is nothing to answer.')
    expect(page('#/', { ...live, hub: { ...hub, attention: hub.attention.filter((a) => a.kind === 'usage_limit' || a.kind === 'key_change') } })).toContain('Nothing is waiting on you.')
  })

  test('a workspace shows its own part, in the chosen period', () => {
    const at = (usage: Partial<UsageView>) => page(to('platform'), live, {}, now, usage)
    expect(at({ period: '30d' })).toContain('AI credits 45.89')
    expect(at({ period: '30d' })).toContain('Warning limit for one session: 40.00 AI credits. Nothing is stopped.')
    expect(at({ period: '7d' })).toContain('Tokens No data')
    expect(page(to('notifications'))).toContain('Not collected. What the agents used here is not known')
    expect(page(to('landing-page'))).toContain('No session here has work of an agent yet.')
  })

  test('a session shows its parts, what is over a limit and what is missing', () => {
    const s = page(to('billing', '/session/20261222-rounding-fix'))
    expect(s).toContain('Over a usage limit 24,735,730 tokens')
    expect(s).toMatch(/Steps, all attempts .*Steps of earlier runs .*Orchestration \(the main chat\) .*Total \$9\.26 Does not apply 24,735,730 .*Later attempts, part of the total/)
    expect(s).toContain('The session was started again.')
    const search = page(to('Shop', '/session/20261219-product-search'))
    expect(search).toContain('2 of 5 cards have no data for at least one attempt, so the real use is higher')
    expect(search).toContain('Steps of earlier runs Not available: no data for its cards 1 of 1')
    expect(search).toContain('Later attempts, part of the total and 1 attempt without data $2.37')
    expect(search).toContain('1 log file(s) are gone')
    expect(search).toContain('What this attempt used is not known, not zero: the log of the chat is not there')
    expect(search).toMatch(/review-final Done Answer: approve None named human 1 0 2 h 39 min No agent/)
    expect(page(to('notifications', '/session/20261222-weekly-digest'))).toContain('Usage file damaged')
    expect(page(to('billing', '/session/20261221-vat-report'))).toContain('there is nothing to collect')
  })

  test('the session of a card stands below its step, with its state, its age, how to open and to stop it', () => {
    const shop = page(to('Shop', '/session/20261222-checkout-coupons'))
    expect(shop).toContain('Session reins 20261222-checkout-coupons fan__impl__1 Asked for a permission in Claude Code, 7 min ago')
    expect(shop).toContain('Older session, still at work reins-fan__impl__1 Working in GitHub Copilot, 2 min ago')
    expect(shop).toContain('Open: the session "reins 20261222-checkout-coupons fan__impl__1" in the list of the desktop app; or in a terminal: claude agents Copy')
    expect(shop).toContain('Stop: in a terminal: kill 4711 Copy')
    expect(shop).toContain('Stop: in that session of the desktop app')
    const w = workspaceNamed('Shop')
    const step = w.sessions[0]!.steps[4]!
    const row = (over: Partial<CardSession>) => text(renderToStaticMarkup(<table><tbody><StepRow workspace={w} step={{ ...step, older_sessions: [], session: { ...step.session!, ...over } }} repoColumn columns={9} /></tbody></table>))
    const copilot = row({ host: 'copilot', state: 'unknown', since: null, why: 'its folder is not there', title: 'reins-fan__impl__1', open: 'in a terminal: copilot --resume=1', open_command: 'copilot --resume=1', stop: null, stop_command: null })
    expect(copilot).toContain('Session reins-fan__impl__1 State not known in GitHub Copilot its folder is not there Open: in a terminal: copilot --resume=1 Copy')
    expect(row({ state: 'did_not_start', why: 'Error: x', open: null, open_command: null })).toMatch(/Did not start in Claude Code, .* ago Error: x Stop:/)
    expect(row({ state: 'did_not_start', why: 'Error: x', open: null, open_command: null })).toContain('Error: x Stop:')
    expect(row({ open: null, open_command: null })).not.toContain('Open:')
    expect(copilot).not.toContain('Stop:')
    expect(row({ state: 'some_new_state' })).toContain('Some new state')
    // a step that runs in none says nothing of it
    expect(text(renderToStaticMarkup(<table><tbody><StepRow workspace={w} step={{ ...step, session: null }} repoColumn columns={9} /></tbody></table>))).not.toContain('Session ')
  })

  test('a session of a card that needs the human stands in the list of what waits', () => {
    const home = page('#/')
    expect(home).toContain('Session needs you Step fan__impl__1')
    expect(home).toContain('The session of card fan__impl__1 asked for a permission; whether it still waits is not known')
    expect(home).toContain('Answer there: the session "reins 20261222-checkout-coupons fan__impl__1"')
  })

  test('the attempts of a step open below it', () => {
    const w = workspaceNamed('Shop')
    const step = w.sessions[1]!.steps[2]!
    const row = (startOpen: boolean) => text(renderToStaticMarkup(<table><tbody><StepRow workspace={w} step={step} repoColumn columns={9} startOpen={startOpen} /></tbody></table>))
    expect(row(false)).toContain('14.4M tokens $5.80 estimated 1 attempt without data Show attempts (3)')
    expect(row(false)).not.toContain('Attempt 1')
    const open = row(true)
    expect(open).toContain('Attempt 1 Measured developer')
    expect(open).toContain('Attempt 2 Not available')
    expect(open).toContain('not known, not zero: several cards or agents fit, and no mark tells which')
    expect(open).toContain('Attempt 3 Measured, matched by time')
    const copilot = text(renderToStaticMarkup(<AttemptList attempts={workspaceNamed('platform').sessions[0]!.steps[1]!.usage!} />))
    expect(copilot).toContain('copilot-model-a GitHub Copilot 3 Dec 2026 Does not apply 17.42 184,300')
    expect(copilot).toContain('21,400 reasoning')
  })
})

describe('data states', () => {
  test('unknown addresses show a way back', () => {
    for (const hash of ['#/nope', '#/w/000000000000', to('Shop', '/repo/none'), to('Shop', '/session/none')]) {
      const html = markup(hash)
      expect(text(html)).toContain('Not found')
      expect(html).toContain('href="#/"')
    }
    expect(screen(parseRoute('#/nope'), live).title).toBe('Not found')
  })

  test('old data is marked with its time', () => {
    const old = page('#/', { ...live, receivedAt: now - 180_000, error: 'The server does not answer' })
    expect(old).toContain('The server does not answer. The data below is old. It was read 3 min ago')
    expect(old).toContain('Old data')
    expect(old).toContain('Waiting on you (4)')
  })

  test('a snapshot says so with its time', () => {
    expect(page('#/', source.getState())).toMatch(/Snapshot from .*2026.* \( just now \)/)
  })

  test('no data yet, and no data at all', () => {
    expect(page('#/', { ...live, hub: null })).toContain('Loading')
    expect(page('#/', { ...live, hub: null, error: 'The server does not answer' })).toContain('Is reins dashboard --serve still running?')
  })

  test('a newer document is announced', () => {
    expect(page('#/', { ...live, hub: { ...hub, version: 2 } })).toContain('comes from a newer tool')
  })
})

/** Every address of a document. */
const addresses = (h: Hub) => [
  '#/',
  '#/usage',
  ...h.workspaces.flatMap((w) => [
    `#/w/${encodeURIComponent(w.id)}`,
    ...w.repos.map((r) => `#/w/${w.id}/repo/${encodeURIComponent(r.id)}`),
    ...w.sessions.map((s) => `#/w/${w.id}/session/${encodeURIComponent(s.session)}`),
  ]),
]

describe('whatever the data holds', () => {
  test('every page of the fixture renders, read-only', () => {
    for (const hash of addresses(hub)) {
      const html = markup(hash)
      expect(text(html)).not.toMatch(/undefined|NaN|\[object/)
      expect(html).not.toMatch(/<form|type="submit"|href="(?!#\/)/)
      expect(html.match(/<h1/g)).toHaveLength(1)
      // The only buttons copy a command, set a filter or show more.
      for (const [tag] of html.matchAll(/<button[^>]*>/g)) expect(tag).toMatch(/aria-label="Copy command: |aria-pressed=|aria-expanded=/)
    }
  })

  test('unknown words and missing fields never break a page', () => {
    const odd = JSON.parse(JSON.stringify(hub).replace(/"(status|state|kind|availability|source|spec_kit|lock|attest|tier|type|host|link|day)": ?"[^"]*"/g, '"$1":"brand_new_word"')) as Hub
    for (const hash of addresses(odd)) expect(page(hash, { ...live, hub: odd })).not.toMatch(/undefined|NaN|\[object/)
    expect(page('#/', { ...live, hub: odd })).toContain('Brand new word')

    // What RunView.fs writes for a session it could not read.
    const bare = normalizeHub({ workspaces: [{ id: 'a', sessions: [{ session: 's', status: 'none', problems: ['Access denied'] }], repos: [{ id: '.' }] }, {}, null] })!
    for (const hash of addresses(bare)) expect(page(hash, { ...live, hub: bare })).not.toMatch(/undefined|NaN|\[object/)
    expect(page('#/w/a/session/s', { ...live, hub: bare })).toContain('Access denied')
  })

  test('text from the data is never markup', () => {
    const evil = '<img src=x onerror=alert(1)>'
    const w = workspaceNamed('Shop')
    const bad: Hub = {
      ...hub,
      workspaces: [{ ...w, name: evil, path: evil, problems: [evil], sessions: w.sessions.map((s) => ({ ...s, session: evil, problems: [evil] })) }],
      attention: [{ ...hub.attention[1]!, session: evil, detail: evil }],
    }
    const u = w.sessions[1]!.usage
    const deep = JSON.parse(JSON.stringify(bad.workspaces[0]!.usage).replace(/"(agent|model|repo)": ?"[^"]*"/g, `"$1":${JSON.stringify(evil)}`)) as typeof w.usage
    bad.workspaces[0] = { ...bad.workspaces[0]!, usage: deep, sessions: bad.workspaces[0]!.sessions.map((s) => ({ ...s, usage: { ...u, over_limits: [evil], problems: [evil] } })) }
    for (const hash of ['#/', ...addresses(bad)]) expect(markup(hash, { ...live, hub: bad })).not.toContain('<img')
    // And no command is offered that would run something else.
    expect(page('#/', { ...live, hub: bad })).not.toContain('reins step next')
  })
})

describe('session copies', () => {
  const copy = '/Users/you/work/notifications.sessions/20261222-weekly-digest'

  test('a session in a copy says so, and its commands are for that folder', () => {
    const session = page(to('notifications', '/session/20261222-weekly-digest'))
    expect(session).toContain(`Works in its own copy of the workspace: ${copy}`)
    expect(session.split(copy).length).toBeGreaterThan(2)
    const home = page('#/')
    expect(home).toContain(copy)
    // the other sessions stay with their workspace
    expect(page(to('billing', '/session/20261222-rounding-fix'))).not.toContain('copy of the workspace')
  })

  test('the workspace lists its copies, one that is gone too', () => {
    const workspace = page(to('notifications'))
    expect(workspace).toContain('In its own copy')
    expect(workspace).toContain('Workspace folder: 20261222-weekly-digest, 3 changed files')
    expect(workspace).toContain('the folder is gone or cannot be reached')
    expect(page(to('billing'))).not.toContain('Session copies')
  })

  test('a document of an older tool has no copies', () => {
    const old = JSON.parse(JSON.stringify(hub)) as { workspaces: { copies?: unknown; sessions: { copy?: unknown }[] }[] }
    for (const w of old.workspaces) {
      delete w.copies
      for (const s of w.sessions) delete s.copy
    }
    const read = normalizeHub(old)!
    expect(read.workspaces.every((w) => w.copies.length === 0 && w.sessions.every((s) => s.copy === null))).toBe(true)
  })
})

describe('a review answered file by file', () => {
  const shop = workspaceNamed('Shop')
  const name = '20261222-checkout-coupons'
  const withItem = (over: Partial<Hub['attention'][number]>): SourceState => ({
    ...live, hub: { ...hub, attention: hub.attention.map((a) => (a.session === name && a.kind === 'gate' ? { ...a, ...over } : a)) },
  })
  const how = `in the chat of the session: ask for reins review parts ${name}, then answer in one message that starts with the line review`

  test('the session shows its files, the comments and what the fix says', () => {
    const s = page(to('auth-service', '/session/20261222-passkeys'))
    expect(s).toContain('Review, round 1 Changes asked')
    expect(s).toMatch(/1\. src\/Passkeys\/Challenge\.cs Changes asked None/)
    expect(s).toMatch(/3\. tests\/Passkeys\/ChallengeTests\.cs Approved Round 1/)
    expect(s).toContain('C1, change src/Passkeys/Challenge.cs:31-34 The challenge must expire after five minutes The fix says done: src/Passkeys/Challenge.cs:33')
    expect(s).toContain('Do not log the credential id The fix has not answered it yet.')
    // a remark is not something the fix has to answer
    expect(page(to('Shop', '/session/20261219-product-search'))).not.toContain('The fix')
    expect(page(to('billing'))).not.toContain('Review, round')
  })

  test('a signature that is not valid is told with the reason, and so is one that could not be checked', () => {
    const changed = (from: string, back: string | null = null, newRound: string | null = null): SourceState => ({
      ...live,
      hub: {
        ...hub,
        workspaces: hub.workspaces.map((w) => ({
          ...w,
          sessions: w.sessions.map((s) => (s.review === null ? s : { ...s, review: { ...s.review, verdict_from: from, verdict_problem: 'the key is unknown', verdict_back: back, verdict_new_round: newRound } })),
        })),
      },
    })
    const at = to('auth-service', '/session/20261222-passkeys')
    expect(page(at, changed('signature_not_valid'))).toMatch(/signature is not valid.*it does not count.*must be given again: the key is unknown/)
    expect(page(at, changed('signature_not_checked'))).toContain('The signature of the verdict could not be checked: the key is unknown')
    // a file and a record that do not agree: nobody is said to have changed anything
    const differs = page(at, changed('not_as_recorded'))
    expect(differs).toContain('The verdict file and its decision record do not agree, so the verdict does not count. That can be a write that failed or an edit.')
    expect(differs).toContain('The approvals and remarks of this round must be given again: the key is unknown')
    expect(differs).not.toMatch(/signature|was changed after|somebody/)
    expect(differs).not.toContain('Nothing has to be given again')
    // where a signed record holds the answer, the file is made again from it
    const back = markup(at, changed('not_as_recorded', 'reins review answer 20261222-passkeys --from-record'))
    expect(back).toContain('aria-label="Copy command: reins review answer 20261222-passkeys --from-record"')
    expect(text(back)).toContain('Nothing has to be given again')
    expect(text(back)).not.toContain('must be given again')
    expect(page(at, changed('signature_not_valid', 'reins review answer 20261222-passkeys --from-record'))).toContain('Nothing has to be given again')
    // the record is there and the file is not
    const lost = page(at, changed('verdict_lost', 'reins review answer 20261222-passkeys --from-record'))
    expect(lost).toContain('You answered this round, but the verdict file is not there, so the answer does not count.')
    expect(lost).toContain('Nothing has to be given again')
    expect(page(at, changed('verdict_not_readable'))).toMatch(/cannot be read, so the answer does not count.*must be given again: the key is unknown/)
    // a round that takes no other answer sends the human to a new one
    const over = markup(at, changed('verdict_lost', null, 'reins review open 20261222-passkeys'))
    expect(over).toContain('aria-label="Copy command: reins review open 20261222-passkeys"')
    expect(text(over)).not.toContain('must be given again')
    expect(page(at)).not.toContain('signature')
  })

  test('the list and the session offer the command of the question, only to copy', () => {
    const state = withItem({ asked: 'review round 1 (3 files)', how })
    for (const hash of ['#/', to('Shop', `/session/${name}`)]) {
      const html = markup(hash, state)
      expect(html).toContain(`aria-label="Copy command: reins review parts ${name}"`)
      expect(text(html)).toContain('In the chat of the session: ask for reins review parts')
    }
    expect(page('#/', state)).toContain('review round 1 (3 files)')
    expect(markup('#/', withItem({ how: `for one more round, in a terminal: reins review more ${name}; to end the run, reject` }))).toContain(`Copy command: reins review more ${name}`)
    // no round yet: approve is refused, so the page does not ask for it
    const first = withItem({ how: `in the chat of the session: let the agent run reins review open ${name}, then answer the review; approve is refused before that` })
    for (const hash of ['#/', to('Shop', `/session/${name}`)]) {
      const html = markup(hash, first)
      expect(html).toContain(`Copy command: reins review open ${name}`)
      expect(text(html)).toContain('In the chat of the session: let the agent run reins review open')
    }
    // no command for a name that is not safe to paste
    expect(markup('#/', withItem({ session: 'a; b', how: 'reins review parts a; b' }))).not.toContain('Copy command: reins review')
  })

  test('an item that was put off stays in the list and is counted', () => {
    const home = page('#/')
    expect(home).toContain('Waiting on you (4)')
    expect(home).toMatch(/20261222-rounding-fix Later until .* after the release/)
  })

  test('a document of an older tool has no reviews and no marks', () => {
    const old = normalizeHub({ workspaces: [{ id: 'a', sessions: [{ session: 's' }] }], attention: [{ kind: 'gate', workspace: 'a', session: 's', key: 'g' }] })!
    expect(old.workspaces[0]!.sessions[0]!.review).toBeNull()
    expect(old.attention[0]!.later).toBeNull()
    expect(page('#/', { ...live, hub: old })).toContain('Answer in the host chat')
    expect(shop.sessions.some((s) => s.review)).toBe(true)
  })

  test('files that are not listed, or too many, are said in words', () => {
    const s = shop.sessions.find((x) => x.review)!
    const show = (review: Partial<NonNullable<typeof s.review>>) =>
      page(to('Shop', `/session/${s.session}`), { ...live, hub: { ...hub, workspaces: [{ ...shop, sessions: [{ ...s, review: { ...s.review!, ...review } }] }] } })
    expect(show({ parts: null, parts_total: null, comments: [], verdict: null })).toContain('The files are not listed yet')
    expect(show({ parts_total: 903 })).toContain('And 900 more files, not shown here.')
  })
})
