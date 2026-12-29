import { useMemo } from 'react'
import type { Hub, Sum } from '../api/types'
import { compact, count, credits, dollars, share } from '../lib/number'
import { plural } from '../lib/time'
import { groups, isCollected, isPartial, rangeOf, rankBy, sliceOf, timeline } from '../lib/usage'
import type { Bucket, Measure, Slice, UsageView } from '../lib/usage'
import { useDataTime } from '../state/browser'
import { DayChart, bucketName } from './DayChart'
import type { Series } from './DayChart'
import { Empty, PageTitle, Section, focusRing, muted } from './kit'
import { Attempts, Breakdown, Choice, EstimateNote, Figures, Gaps, PeriodChoice, RangeText, RankChoice, Swatch, TokenSplit, TopSessions, TopSteps, UsageTable, groupLabel, kindColor, kindName } from './usage'

export function UsagePage({ hub, view, onView }: { hub: Hub; view: UsageView; onView: (next: UsageView) => void }) {
  const range = rangeOf(view.period, useDataTime())
  const { from, to } = range
  const slice = useMemo(
    () => sliceOf(hub.workspaces.filter((w) => view.temporary || !w.temporary), { from, to }),
    [hub, view.temporary, from, to],
  )
  const temporary = hub.workspaces.filter((w) => w.temporary).length
  const { sum } = slice.total
  const measure = rankBy(view.rank, sum)
  return (
    <>
      <PageTitle>Usage</PageTitle>
      <p className={`mt-1 text-sm ${muted}`}>What the agents of reins used. Work outside reins is not shown.</p>
      <EstimateNote className="mt-1" />

      <div role="search" aria-label="Filter usage" className="mt-4 flex flex-wrap items-center gap-x-6 gap-y-3">
        <PeriodChoice value={view.period} onChange={(period) => onView({ ...view, period })} />
        <RankChoice sum={sum} value={measure} onChange={(rank) => onView({ ...view, rank })} />
        {temporary > 0 && (
          <label className="flex items-center gap-2 text-sm">
            <input
              type="checkbox"
              checked={view.temporary}
              onChange={(e) => onView({ ...view, temporary: e.target.checked })}
              className={`size-4 accent-indigo-600 ${focusRing}`}
            />
            Show temporary workspaces ({temporary} {view.temporary ? 'shown' : 'hidden'})
          </label>
        )}
      </div>
      <p role="status" className={`mt-3 mb-2 text-sm ${muted}`}>
        <RangeText slice={slice} />
      </p>

      {!slice.workspaces.some(isCollected) ? (
        <>
          <Empty>Usage is not collected yet, so nothing is known. It is collected when a step is done, or with reins usage collect in the folder of a workspace.</Empty>
          <Gaps slice={slice} />
        </>
      ) : (
        <>
          <Figures slice={slice} />
          <Gaps slice={slice} />
          {sum.calls === 0 ? (
            <div className="mt-4"><Empty>No usage is known for this period.</Empty></div>
          ) : (
            <Details slice={slice} measure={measure} view={view} onView={onView} />
          )}
        </>
      )}
    </>
  )
}

function Details({ slice, measure, view, onView }: { slice: Slice; measure: Measure; view: UsageView; onView: (next: UsageView) => void }) {
  return (
    <>
      <Section id="days" title="Over time">
        <OverTime slice={slice} />
      </Section>

      <Section id="kinds" title="Kinds of tokens">
        <TokenSplit sum={slice.total.sum} />
      </Section>

      <Section id="breakdown" title="Who used it">
        <div className="mb-3">
          <Choice label="By" options={groups} names={groupLabel} value={view.group} onChange={(group) => onView({ ...view, group })} />
        </div>
        <Breakdown slice={slice} group={view.group} measure={measure} />
      </Section>

      <Section id="attempts" title="What later attempts cost">
        <Attempts slice={slice} />
      </Section>

      <Section id="sessions" title="Most expensive sessions">
        <TopSessions slice={slice} measure={measure} />
      </Section>

      <Section id="steps" title="Most expensive steps">
        <TopSteps slice={slice} measure={measure} />
      </Section>
    </>
  )
}

const accent = 'bg-indigo-600 dark:bg-indigo-400'
const one = (key: 'usd' | 'credits'): Series[] => [{ key, name: key, color: accent, value: (s) => s[key] ?? 0 }]
const kinds: Series[] = (['input', 'cache_write', 'output'] as const).map((k) => ({ key: k, name: kindName[k], color: kindColor[k], value: (s) => s[k] }))

const lackingText = (b: Bucket) => (b.lacking > 0 ? `; ${plural(b.lacking, 'card')} with missing data` : '')
const nothing = (b: Bucket) => (b.sum.calls === 0 ? (b.lacking > 0 ? `Not available${lackingText(b)}` : 'No calls') : null)

function money(b: Bucket, value: number | null, lacking: number, show: (n: number) => string, without: string, other: string): string {
  const none = nothing(b)
  if (none) return none
  const calls = lacking > 0 ? `${plural(lacking, 'call')} ${without}` : ''
  if (value === null) return `${calls ? `Not available: ${calls}` : `No calls of ${other}`}${lackingText(b)}`
  return `${show(value)}${calls ? ` and ${calls}` : ''}${lackingText(b)}`
}

const describeUsd = (b: Bucket) => money(b, b.sum.usd, b.sum.calls_without_usd, (n) => `${dollars(n)} estimated`, 'without a price', 'Claude Code')
const describeCredits = (b: Bucket) => money(b, b.sum.credits, b.sum.calls_without_credits, (n) => `${credits(n)} AI credits`, 'without credits', 'GitHub Copilot')
const describeTokens = (b: Bucket) => {
  const s = b.sum
  return nothing(b) ?? `Input ${count(s.input)}, cache write ${count(s.cache_write)}, output ${count(s.output)}, cache read ${count(s.cache_read)}${lackingText(b)}`
}

function OverTime({ slice }: { slice: Slice }) {
  const time = useMemo(() => timeline(slice), [slice])
  const { sum } = slice.total
  const per = `per ${time.unit}`
  const known = (s: Sum, m: 'usd' | 'credits') => s[m] !== null
  const columns = ['', 'lg:grid-cols-2', 'lg:grid-cols-3'][Number(known(sum, 'usd')) + Number(known(sum, 'credits'))]
  return (
    <>
      <div className={`grid grid-cols-1 gap-4 ${columns}`}>
        {known(sum, 'usd') && (
          <DayChart title={`Estimated dollars ${per}`} note="At API list price, not a bill" time={time} series={one('usd')} format={(n) => `$${axis(n)}`} describe={describeUsd} partial={(b) => isPartial(b, 'usd')} />
        )}
        {known(sum, 'credits') && (
          <DayChart title={`AI credits ${per}`} note="Measured, as GitHub Copilot logged them" time={time} series={one('credits')} format={axis} describe={describeCredits} partial={(b) => isPartial(b, 'credits')} />
        )}
        <DayChart
          title={`Tokens ${per}, without cache read`}
          note={sum.cache_read > 0 ? `Cache read is ${share(sum.cache_read, sum.tokens)} of all tokens and would hide the rest` : 'There was no cache read'}
          time={time}
          series={kinds}
          format={compact}
          describe={describeTokens}
          partial={(b) => isPartial(b, 'tokens')}
          legend={(['output', 'cache_write', 'input'] as const).map((k) => (
            <span key={k} className="flex items-center gap-1.5"><Swatch kind={k} />{kindName[k]}</span>
          ))}
        />
      </div>
      <details className="mt-3">
        <summary className={`w-fit cursor-pointer rounded-sm text-sm ${focusRing}`}>The same numbers as a table</summary>
        <div className="mt-2">
          <UsageTable
            label={`Usage ${per}`}
            first={time.unit === 'day' ? 'Day (UTC)' : time.unit === 'week' ? 'Week (UTC)' : 'Month (UTC)'}
            items={time.buckets.filter((b) => b.sum.calls > 0 || b.cards > 0).map((b) => ({ key: b.from, name: bucketName(b), sum: b.sum, tally: b }))}
          />
          <p className={`mt-2 text-sm ${muted}`}>A {time.unit} that is not listed has no calls. Cards count on the day they were first handed out.</p>
        </div>
      </details>
    </>
  )
}

/** An axis label: whole numbers without decimals. */
const axis = (n: number) => (n >= 10_000 ? compact(n) : String(Number(n.toPrecision(3))))
