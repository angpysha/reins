import type { ReactNode } from 'react'
import type { AttemptUsage, Sum, UsageAmount, UsageLimits, Workspace } from '../api/types'
import type { Bar } from '../lib/agents'
import { compact, count, credits, dollars, share } from '../lib/number'
import { usageLinkState } from '../lib/status'
import { formatDay, plural } from '../lib/time'
import { amountOf, byAttempt, groupBy, hasNoData, hostName, laterWithoutData, measuresOf, orchestrationName, periods, spenders, uncollected } from '../lib/usage'
import type { Group, Measure, Period, SessionRef, Slice, Tally } from '../lib/usage'
import { Empty, Link, PillButton, Plain, Problems, StatusPill, Table, Tag, Time, card, cell, muted, row, wrap } from './kit'

// Pieces that show usage, for every page. What is not known is said in words, never as 0 or an empty cell.

export function EstimateNote({ className = 'mt-2' }: { className?: string }) {
  return (
    <p className={`text-sm ${muted} ${className}`}>
      Dollars are an estimate at API list price, not a bill. AI credits are what GitHub Copilot logged. The two are never added up.
    </p>
  )
}

// ---------------------------------------------------------------------------
// Choices
// ---------------------------------------------------------------------------

const periodLabel: Record<Period, string> = { '7d': '7 days', '30d': '30 days', all: 'All' }
export const measureLabel: Record<Measure, string> = { usd: 'Estimated dollars', credits: 'AI credits', tokens: 'Tokens' }
export const groupLabel: Record<Group, string> = { workspace: 'Workspace', repo: 'Repo', agent: 'Agent', model: 'Model' }

export function Choice<T extends string>({ label, options, names, value, onChange }: {
  label: string
  options: readonly T[]
  names: Record<T, string>
  value: T
  onChange: (next: T) => void
}) {
  return (
    <div role="group" aria-label={label} className="flex flex-wrap items-center gap-1.5">
      <span aria-hidden className={`mr-1 text-sm ${muted}`}>{label}</span>
      {options.map((o) => (
        <PillButton key={o} on={o === value} onClick={() => onChange(o)}>
          {names[o]}
        </PillButton>
      ))}
    </div>
  )
}

export const PeriodChoice = ({ value, onChange }: { value: Period; onChange: (next: Period) => void }) => (
  <Choice label="Period" options={periods} names={periodLabel} value={value} onChange={onChange} />
)

/** Nothing to choose when only tokens are known. */
export function RankChoice({ sum, value, onChange }: { sum: Sum; value: Measure; onChange: (next: Measure) => void }) {
  const options = measuresOf(sum)
  return options.length > 1 ? <Choice label="Rank by" options={options} names={measureLabel} value={value} onChange={onChange} /> : null
}

export function RangeText({ slice }: { slice: Slice }) {
  const { from, to } = slice.range
  return <>{from === null ? `Everything up to ${formatDay(to)}` : `${formatDay(from)} to ${formatDay(to)}`}, days in UTC</>
}

// ---------------------------------------------------------------------------
// Amounts
// ---------------------------------------------------------------------------

const small = `block text-xs font-normal ${muted}`
/** The words under a number wrap instead of widening its column. */
const under = `${small} ml-auto max-w-28`

function Dollars({ sum }: { sum: Sum }) {
  const lacking = sum.calls_without_usd
  if (sum.usd === null) return lacking > 0 ? <>Not available<span className={under}>{plural(lacking, 'call')} without a price</span></> : <span className={muted}>Does not apply</span>
  return <>{dollars(sum.usd)}{lacking > 0 && <span className={under}>and {plural(lacking, 'call')} without a price</span>}</>
}

function Credits({ sum }: { sum: Sum }) {
  const lacking = sum.calls_without_credits
  if (sum.credits === null) return lacking > 0 ? <>Not available<span className={under}>{plural(lacking, 'call')} without credits</span></> : <span className={muted}>Does not apply</span>
  return <>{credits(sum.credits)}{lacking > 0 && <span className={under}>and {plural(lacking, 'call')} without credits</span>}</>
}

/** The cost of a sum in one short text, for a sentence or a small cell. */
export function costText(sum: Sum): string[] {
  const out: string[] = []
  if (sum.usd !== null) out.push(`${dollars(sum.usd)} estimated`)
  if (sum.calls_without_usd > 0) out.push(`${plural(sum.calls_without_usd, 'call')} without a price`)
  if (sum.credits !== null) out.push(`${credits(sum.credits)} AI credits`)
  if (sum.calls_without_credits > 0) out.push(`${plural(sum.calls_without_credits, 'call')} without credits`)
  return out
}

export interface UsageItem {
  key: string
  name: ReactNode
  sum: Sum
  /** Cards behind the sum; left out where a card does not belong to one row. */
  tally?: Pick<Tally, 'cards' | 'lacking'>
  /** Attempts without data that the sum lacks, where cards are not counted. The row says so. */
  lacking?: number
  strong?: boolean
}

const numberCell = `${cell} text-right tabular-nums`
/** The names stay in view while the numbers scroll below 640 px. */
const sticky = 'sticky left-0 z-10 bg-white dark:bg-zinc-900'

/** One row per item. Dollars and credits always have a column each. */
export function UsageTable({ label, first, items, total }: { label: string; first: string; items: UsageItem[]; total?: Omit<UsageItem, 'key' | 'name'> }) {
  const all: UsageItem[] = total ? [...items, { ...total, key: '\0total', name: 'Total', strong: true }] : items
  const cards = all.some((x) => x.tally)
  const head = [
    first,
    <span title="Not a bill">Dollars<span className="block font-normal">estimate at API list price</span></span>,
    <span title="As GitHub Copilot logged them">AI credits<span className="block font-normal">measured</span></span>,
    'Tokens', 'Input', 'Cache read', 'Cache write', 'Output', 'Calls',
    ...(cards ? [<>Cards with<br />missing data</>] : []),
  ]
  return (
    <Table label={label} head={head} minWidth={cards ? '66rem' : '60rem'} numbersFrom={1}>
      {all.map(({ key, name, sum, tally, lacking = 0, strong }) => (
        <tr key={key} className={`${row} ${strong ? 'font-semibold' : ''}`}>
          <th scope="row" className={`${cell} ${sticky} w-32 min-w-32 sm:w-1/4 sm:min-w-44 ${strong ? 'font-semibold' : 'font-normal'} ${wrap}`}>{name}{lacking > 0 && <Sub>and {missingAttempts(lacking)}</Sub>}</th>
          {sum.calls === 0 ? (
            <td colSpan={8} className={`${cell} ${muted}`}>
              {tally && tally.lacking > 0 ? 'Not available: no data for its cards' : lacking > 0 ? 'Not available' : 'No calls'}
            </td>
          ) : (
            <>
              <td className={numberCell}><Dollars sum={sum} /></td>
              <td className={numberCell}><Credits sum={sum} /></td>
              <td className={numberCell}>{count(sum.tokens)}</td>
              <td className={numberCell}>{count(sum.input)}</td>
              <td className={numberCell}>{count(sum.cache_read)}</td>
              <td className={numberCell}>{count(sum.cache_write)}</td>
              <td className={numberCell}>{count(sum.output)}</td>
              <td className={numberCell}>{count(sum.calls)}</td>
            </>
          )}
          {cards && <td className={numberCell}>{!tally ? <span className={muted}>Does not apply</span> : tally.cards === 0 ? <span className={muted}>No cards</span> : `${count(tally.lacking)} of ${count(tally.cards)}`}</td>}
        </tr>
      ))}
    </Table>
  )
}

// ---------------------------------------------------------------------------
// Figures of a period
// ---------------------------------------------------------------------------

function Figure({ label, value, children }: { label: string; value: string; children: ReactNode }) {
  return (
    <div className={`flex flex-col px-3 py-2.5 ${card}`}>
      <dt className={`text-xs ${muted}`}>{label}</dt>
      <dd className="text-2xl font-semibold">{value}</dd>
      <dd className={`text-xs ${muted}`}>{children}</dd>
    </div>
  )
}

export function Figures({ slice }: { slice: Slice }) {
  const { sum, cards, lacking } = slice.total
  const { later } = byAttempt(slice)
  const lackingLater = laterWithoutData(slice.workspaces.flatMap((w) => w.sessions), slice.range)
  const none = sum.calls === 0
  return (
    <dl className="grid grid-cols-1 gap-2 min-[360px]:grid-cols-2 lg:grid-cols-5">
      <Figure label="Tokens" value={none ? 'No data' : compact(sum.tokens)}>
        {none ? 'No call is known' : `Measured, ${plural(sum.calls, 'call')}`}
      </Figure>
      <Figure label="Dollars, estimated" value={sum.usd !== null ? dollars(sum.usd) : sum.calls_without_usd > 0 ? 'Not available' : none ? 'No data' : 'Does not apply'}>
        {sum.usd === null && sum.calls_without_usd === 0 ? 'No call of Claude Code is known' : 'At API list price, not a bill'}
        {sum.calls_without_usd > 0 && `. ${plural(sum.calls_without_usd, 'call')} without a price`}
      </Figure>
      <Figure label="AI credits" value={sum.credits !== null ? credits(sum.credits) : sum.calls_without_credits > 0 ? 'Not available' : none ? 'No data' : 'Does not apply'}>
        {sum.credits === null && sum.calls_without_credits === 0 ? 'No call of GitHub Copilot is known' : 'Measured, as GitHub Copilot logged them'}
        {sum.calls_without_credits > 0 && `. ${plural(sum.calls_without_credits, 'call')} without credits`}
      </Figure>
      <Figure label="Later attempts, in tokens" value={later.calls > 0 ? compact(later.tokens) : lackingLater > 0 ? 'Not available' : none ? 'No data' : 'None'}>
        {later.calls > 0
          ? [...costText(later), 'part of the total', lackingLater > 0 && missingAttempts(lackingLater)].filter(Boolean).join(', ')
          : lackingLater > 0
            ? missingAttempts(lackingLater)
            : none ? 'No call is known' : 'No step was tried again'}
      </Figure>
      <Figure label="Cards with missing data" value={cards === 0 ? 'No cards' : `${count(lacking)} of ${count(cards)}`}>
        {slice.range.from === null ? 'Of all cards' : 'Of the cards first handed out in this period'}
      </Figure>
    </dl>
  )
}

function SessionRefs({ items }: { items: SessionRef[] }) {
  const most = 5
  return (
    <>
      {items.slice(0, most).map(({ workspace, session }, i) => (
        <span key={`${workspace.id}/${session.session}`}>
          {i > 0 && ', '}
          <Link to={{ kind: 'session', workspace: workspace.id, session: session.session }}>{session.session}</Link>
        </span>
      ))}
      {items.length > most && ` and ${items.length - most} more`}
    </>
  )
}

/** FR-035: what the numbers of the period lack. */
export function Gaps({ slice }: { slice: Slice }) {
  const { sum, cards, lacking } = slice.total
  const { missing, damaged } = uncollected(slice.workspaces, slice.range)
  const lines: ReactNode[] = []
  if (lacking > 0) lines.push(`${count(lacking)} of ${plural(cards, 'card')} ${lacking === 1 ? 'has' : 'have'} no data for at least one attempt.`)
  if (sum.calls_without_usd > 0) lines.push(`${plural(sum.calls_without_usd, 'call')} of Claude Code ${sum.calls_without_usd === 1 ? 'has' : 'have'} tokens but no known price.`)
  if (sum.calls_without_credits > 0) lines.push(`${plural(sum.calls_without_credits, 'call')} of GitHub Copilot ${sum.calls_without_credits === 1 ? 'has' : 'have'} tokens but no credits.`)
  if (missing.length > 0) lines.push(<>{plural(missing.length, 'session')} not collected: <SessionRefs items={missing} />.</>)
  if (damaged.length > 0) lines.push(<>{plural(damaged.length, 'session')} with a damaged usage file: <SessionRefs items={damaged} />.</>)
  if (slice.undated > 0 && slice.range.from !== null) lines.push(`${plural(slice.undated, 'card')} without a start time: counted under All only.`)
  return <Problems items={lines} title="Missing from these numbers: the real use is higher" />
}

// ---------------------------------------------------------------------------
// Kinds of tokens
// ---------------------------------------------------------------------------

type Kind = 'input' | 'cache_write' | 'output' | 'cache_read'
/** Validated for color blindness in both modes. Cache read is the background of the story, so it is gray. */
export const kindColor: Record<Kind, string> = {
  input: 'bg-[#257de0] dark:bg-[#338ced]',
  cache_write: 'bg-[#f47230] dark:bg-[#e76624]',
  output: 'bg-[#00b894] dark:bg-[#00a888]',
  cache_read: 'bg-zinc-400 dark:bg-zinc-500',
}
export const kindName: Record<Kind, string> = { input: 'Input', cache_write: 'Cache write', output: 'Output', cache_read: 'Cache read' }
export const Swatch = ({ kind }: { kind: Kind }) => <span aria-hidden className={`inline-block size-2.5 shrink-0 rounded-xs forced-color-adjust-none ${kindColor[kind]}`} />

const small3: Kind[] = ['input', 'cache_write', 'output']

function SplitBar({ sum, kinds, label }: { sum: Sum; kinds: Kind[]; label: string }) {
  const all = kinds.reduce((n, k) => n + sum[k], 0)
  return (
    <div role="img" aria-label={`${label}: ${kinds.map((k) => `${kindName[k]} ${share(sum[k], all) ?? 'none'}`).join(', ')}`} className="flex h-3 gap-0.5 overflow-hidden rounded-full">
      {kinds.filter((k) => sum[k] > 0).map((k) => (
        <span key={k} title={`${kindName[k]}: ${count(sum[k])}, ${share(sum[k], all)}`} className={`h-full forced-color-adjust-none ${kindColor[k]}`} style={{ flex: `${sum[k]} 0 0` }} />
      ))}
    </div>
  )
}

/** Cache read is often over 90 % of all tokens, so the other three get a bar of their own next to the true proportions. */
export function TokenSplit({ sum }: { sum: Sum }) {
  if (sum.calls === 0) return null
  const rest = sum.input + sum.cache_write + sum.output
  return (
    <div className={`grid gap-x-8 gap-y-4 p-4 text-sm lg:grid-cols-2 ${card}`}>
      <div className="min-w-0 space-y-4">
        <div>
          <p className="mb-1.5">All {count(sum.tokens)} tokens</p>
          <SplitBar sum={sum} kinds={['cache_read', ...small3]} label="All tokens" />
        </div>
        {sum.cache_read > 0 && rest > 0 && (
          <div>
            <p className="mb-1.5">
              Enlarged: the {count(rest)} without cache read <span className={muted}>({share(rest, sum.tokens)} of all)</span>
            </p>
            <SplitBar sum={sum} kinds={small3} label="Tokens without cache read" />
          </div>
        )}
      </div>
      <dl className="space-y-1.5">
        {([...small3, 'cache_read'] as Kind[]).map((k) => (
          <div key={k} className="flex items-center gap-2">
            <Swatch kind={k} />
            <dt className="min-w-0 flex-1">{kindName[k]}</dt>
            <dd className="tabular-nums">{count(sum[k])}</dd>
            <dd className={`w-24 text-right tabular-nums ${muted}`}>{share(sum[k], sum.tokens) ?? 'No tokens'}</dd>
          </div>
        ))}
        <p className={`text-xs ${muted}`}>Input is what was not cached. Output includes reasoning. The kinds have very different prices; cache read is the cheapest.</p>
      </dl>
    </div>
  )
}

// ---------------------------------------------------------------------------
// Lists of a period
// ---------------------------------------------------------------------------

const Sub = ({ children }: { children: ReactNode }) => <span className={`block text-xs font-normal ${muted}`}>{children}</span>

export function Breakdown({ slice, group, measure }: { slice: Slice; group: Group; measure: Measure }) {
  const items = groupBy(slice, group, measure)
  if (items.length === 0) return <Empty>Nothing is known for this period.</Empty>
  const cards = group !== 'model'
  // Within one workspace its name on every row says nothing.
  const notes = group === 'model' || slice.workspaces.length > 1
  return (
    <UsageTable
      label={`Usage by ${groupLabel[group].toLowerCase()}`}
      first={groupLabel[group]}
      items={items.map((g) => ({ key: g.key, sum: g.sum, tally: cards ? g : undefined, name: <>{g.to ? <Link to={g.to}>{g.name}</Link> : g.name}{notes && g.note && <Sub>{g.note}</Sub>}</> }))}
      total={{ sum: slice.total.sum, tally: cards ? slice.total : undefined }}
    />
  )
}

export function Attempts({ slice }: { slice: Slice }) {
  const { first, later, orchestration } = byAttempt(slice)
  const { sum } = slice.total
  const lacking = laterWithoutData(slice.workspaces.flatMap((w) => w.sessions), slice.range)
  if (sum.calls === 0) return <Empty>Nothing is known for this period.</Empty>
  const parts = [
    `${share(later.tokens, sum.tokens)} of the tokens`,
    ...(later.usd !== null && sum.usd !== null ? [`${share(later.usd, sum.usd)} of the estimated dollars`] : []),
    ...(later.credits !== null && sum.credits !== null ? [`${share(later.credits, sum.credits)} of the AI credits`] : []),
  ]
  return (
    <>
      <p className="mb-3 text-sm">
        {later.calls > 0 ? `Trying steps again took ${parts.join(', ')}.` : lacking === 0 && 'No step was tried again.'}
        {lacking > 0 && ` ${plural(lacking, 'later attempt')} ${lacking === 1 ? 'has' : 'have'} no data, so it took more than is known.`}
      </p>
      <UsageTable
        label="First and later attempts"
        first="Part"
        items={[
          { key: 'first', name: 'First attempts', sum: first },
          { key: 'later', name: 'Later attempts', sum: later, lacking },
          { key: 'main', name: orchestrationName, sum: orchestration },
        ]}
        total={{ sum }}
      />
    </>
  )
}

/** What a ranking leaves out: a session of the other host has no such number, which is not the same as little. */
function Ranked({ shown, items, measure, what }: { shown: number; items: { sum: Sum }[]; measure: Measure; what: string }) {
  const without = items.filter((x) => amountOf(x.sum, measure) === null).length
  const parts = [`Ranked by ${measureLabel[measure].toLowerCase().replace('ai ', 'AI ')}.`]
  if (items.length - without > shown) parts.push(`The first ${shown} of ${items.length - without}.`)
  if (without > 0) parts.push(`${plural(without, what)} ${without === 1 ? 'has' : 'have'} none and ${without === 1 ? 'is' : 'are'} left out: rank by another number to see ${without === 1 ? 'it' : 'them'}.`)
  return <p className={`mt-2 text-sm ${muted}`}>{parts.join(' ')}</p>
}

const missingAttempts = (n: number) => `${plural(n, 'attempt')} without data`

export function TopSessions({ slice, measure, most = 10 }: { slice: Slice; measure: Measure; most?: number }) {
  const { sessions } = spenders(slice.workspaces, slice.range, measure)
  const top = sessions.filter((s) => amountOf(s.sum, measure) !== null).slice(0, most)
  if (top.length === 0) return <Empty>No session has usage data in this period.</Empty>
  return (
    <>
      <UsageTable
        label="Most expensive sessions"
        first="Session"
        items={top.map((s) => ({
          key: `${s.workspace.id}/${s.session.session}`,
          sum: s.sum,
          tally: s,
          name: (
            <>
              <Link to={{ kind: 'session', workspace: s.workspace.id, session: s.session.session }}>{s.session.session}</Link>
              {slice.workspaces.length > 1 && <Sub>{s.workspace.name}</Sub>}
              {s.session.usage.over_limits.length > 0 && <span className="mt-0.5 block"><Tag title={s.session.usage.over_limits.join('; ')}>Over a usage limit</Tag></span>}
            </>
          ),
        }))}
      />
      <Ranked shown={top.length} items={sessions} measure={measure} what="session" />
    </>
  )
}

export function TopSteps({ slice, measure, most = 10 }: { slice: Slice; measure: Measure; most?: number }) {
  const { steps } = spenders(slice.workspaces, slice.range, measure)
  const top = steps.filter((s) => amountOf(s.sum, measure) !== null).slice(0, most)
  if (top.length === 0) return <Empty>No step has usage data in this period.</Empty>
  return (
    <>
      <UsageTable
        label="Most expensive steps"
        first="Step"
        items={top.map((s, i) => ({
          key: `${i}`,
          sum: s.sum,
          name: (
            <>
              <span className="font-mono text-xs">{s.card.key}</span>
              <Sub>
                {[s.card.agent, plural(s.card.attempts.length, 'attempt'), s.card.earlier && 'earlier run', s.lacking > 0 && missingAttempts(s.lacking)].filter(Boolean).join(', ')}
              </Sub>
              <Sub>
                in <Link to={{ kind: 'session', workspace: s.workspace.id, session: s.session.session }}>{s.session.session}</Link>, {s.workspace.name}
              </Sub>
            </>
          ),
        }))}
      />
      <Ranked shown={top.length} items={steps} measure={measure} what="step" />
    </>
  )
}

/** Tokens per name, largest first. One colour: only the length and the number tell something. */
export function TokenBars({ title, bars, note }: { title: string; bars: Bar[]; note?: string }) {
  if (bars.length === 0) return null
  const most = bars[0]!.tokens
  return (
    <div className={`min-w-0 p-4 text-sm ${card}`}>
      <h3 className="font-semibold">{title}</h3>
      <ul className="mt-3 space-y-2.5">
        {bars.map((b) => (
          <li key={b.key}>
            <span className={`block ${wrap}`}><Plain text={b.name} /></span>
            <span className="mt-1 flex items-center gap-2">
              <span aria-hidden className={`h-2 min-w-0.5 rounded-r-full forced-color-adjust-none ${kindColor.input}`} style={{ width: `${(80 * b.tokens) / most}%` }} />
              <span className={`shrink-0 text-xs tabular-nums ${muted}`} title={`${count(b.tokens)} tokens`}>{compact(b.tokens)}</span>
            </span>
          </li>
        ))}
      </ul>
      {note && <p className={`mt-3 text-xs ${muted}`}>{note}</p>}
    </div>
  )
}

// ---------------------------------------------------------------------------
// One card and its attempts
// ---------------------------------------------------------------------------

/** What a card used, in a table cell. Dollars say "estimated" here; the table has the full note. */
export function CardUsage({ sum, attempts }: { sum: Sum; attempts: AttemptUsage[] }) {
  const lacking = attempts.filter(hasNoData).length
  if (attempts.length === 0) return <span className={muted}>Not collected</span>
  if (sum.calls === 0) return <span className={muted}>{lacking > 0 ? 'Not available' : 'No calls yet'}</span>
  return (
    <>
      <span className="whitespace-nowrap tabular-nums" title={`${count(sum.tokens)} tokens`}>{compact(sum.tokens)} tokens</span>
      {costText(sum).map((t) => (
        <span key={t} className={small}>{t}</span>
      ))}
      {lacking > 0 && <span className={small}>{missingAttempts(lacking)}</span>}
    </>
  )
}

export function AttemptList({ attempts }: { attempts: AttemptUsage[] }) {
  return (
    <ul className="space-y-4">
      {attempts.map((a, i) => (
        <li key={i} className="text-sm">
          <p className="flex flex-wrap items-center gap-x-2 gap-y-1">
            <strong className="font-semibold">Attempt {a.attempt}</strong>
            <StatusPill status={usageLinkState(a.link)} />
            <span className={wrap}>{a.agent || 'Agent not named'}</span>
            <span className={muted}>
              handed out <Time at={a.dispatched_at} unknown="at a time that is not known" />
              {a.from !== null && <>, first call <Time at={a.from} /></>}
              {a.to !== null && <>, last call <Time at={a.to} /></>}
            </span>
          </p>
          {hasNoData(a) ? (
            <p className={`mt-1 ${wrap}`}>What this attempt used is not known, not zero{a.why ? `: ${a.why}` : ''}.</p>
          ) : a.amounts.length === 0 ? (
            <p className={`mt-1 ${muted}`}>No calls yet.</p>
          ) : (
            <div className="mt-2">
              <AmountTable label={`Usage of attempt ${a.attempt}`} amounts={a.amounts} />
            </div>
          )}
        </li>
      ))}
    </ul>
  )
}

function AmountTable({ label, amounts }: { label: string; amounts: UsageAmount[] }) {
  const none = <span className={muted}>Not available</span>
  const other = <span className={muted}>Does not apply</span>
  return (
    <Table label={label} minWidth="52rem" numbersFrom={2} head={['Model', 'Day (UTC)', 'Dollars, estimated', 'AI credits', 'Input', 'Cache read', 'Cache write', 'Output', 'Calls']}>
      {amounts.map((x, i) => (
        <tr key={i} className={row}>
          <th scope="row" className={`${cell} font-normal ${wrap}`}>{x.model || 'Model not named'}<Sub>{hostName(x.host)}</Sub></th>
          <td className={`${cell} whitespace-nowrap`}>{formatDay(x.day)}</td>
          <td className={numberCell}>{x.usd !== null ? dollars(x.usd) : x.host === 'claude' ? none : other}</td>
          <td className={numberCell}>{x.credits !== null ? credits(x.credits) : x.host === 'copilot' ? none : other}</td>
          <td className={numberCell}>{count(x.input)}</td>
          <td className={numberCell}>{count(x.cache_read)}</td>
          <td className={numberCell}>{count(x.cache_write)}</td>
          <td className={numberCell}>{count(x.output)}{x.reasoning !== null && <Sub>{count(x.reasoning)} reasoning</Sub>}</td>
          <td className={numberCell}>{count(x.calls)}</td>
        </tr>
      ))}
    </Table>
  )
}

// ---------------------------------------------------------------------------
// Limits
// ---------------------------------------------------------------------------

/** The limits a session of this workspace is warned about. */
export function limitsText(limits: UsageLimits): string | null {
  const parts = [
    limits.session_tokens !== null && `${count(limits.session_tokens)} tokens`,
    limits.session_usd !== null && `${dollars(limits.session_usd)} at API list price`,
    limits.session_credits !== null && `${credits(limits.session_credits)} AI credits`,
  ].filter((x) => x !== false)
  return parts.length === 0 ? null : parts.join(', ')
}

export function LimitsLine({ workspace }: { workspace: Workspace }) {
  const text = limitsText(workspace.usage.limits)
  return <p className={`mt-2 text-sm ${muted}`}>{text === null ? 'No usage limit is set.' : `Warning limit for one session: ${text}. Nothing is stopped.`}</p>
}
