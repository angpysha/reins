import { Fragment, memo, useCallback, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import type { Session, Sum, Workspace } from '../api/types'
import { agentTree, attemptState, cardKey, cardTitle, flatten, happenings, historyOf, isNewest, isOut, layoutTree, nodeBox, nodeName, seconds, startedByName, unknownAgents } from '../lib/agents'
import type { CardNode, Happening, HistoryRow, MainNode, Node } from '../lib/agents'
import { usageCollect } from '../lib/command'
import { folderOf } from '../lib/hub'
import { compact, count, credits, dollars } from '../lib/number'
import { cardSessionState, sessionStatus, startedAgentState } from '../lib/status'
import type { StatusView } from '../lib/status'
import { formatDuration, manyDays, plural } from '../lib/time'
import { couldHaveUsage, hasNoData } from '../lib/usage'
import { useDataTime } from '../state/browser'
import { StatusGlyph } from './icons'
import { Clock, Command, Empty, PillButton, Plain, StatusPill, Table, Tag, TextButton, boxTone, card, cell, focusRing, iconTone, muted, row, wrap } from './kit'
import { CardSessionText, Duration } from './StepTable'
import { EstimateNote } from './usage'

const ownSession = (n: Node) => n.kind === 'card' && n.step?.way === 'session'

function stateOf(n: Node, s: Session): StatusView {
  if (n.kind === 'main') return sessionStatus(s)
  if (n.kind === 'agent') return startedAgentState(n.mayWork)
  // While the card is out, its own session tells more than "running".
  return n.step?.session && isOut(n.step) ? cardSessionState(n.step.session.state) : attemptState(n, null)
}

const subtitle = (n: Node, titles: boolean): string => {
  if (n.kind === 'main') return 'Orchestration'
  if (n.kind === 'agent') return titles ? (n.title ?? '') : ''
  return [cardTitle(n), n.attempts.length > 1 && plural(n.attempts.length, 'attempt')].filter(Boolean).join(', ')
}

/** `card`: the step to show first. */
export function AgentsTab({ workspace: w, session: s, card: first }: { workspace: Workspace; session: Session; card?: string | undefined }) {
  const root = useMemo(() => agentTree(s), [s])
  const nodes = useMemo(() => new Map(flatten(root).map((n) => [n.key, n])), [root])
  const [picked, setPicked] = useState<string | null>(first === undefined ? null : cardKey(first))
  const [titles, setTitles] = useState(true)
  const node = nodes.get(picked ?? '') ?? root.children.find((c) => c.step && isOut(c.step)) ?? root
  if (root.children.length === 0) return <Empty>No agent has worked in this session yet.</Empty>
  return (
    <>
      <CollectLine workspace={w} session={s} root={root} />
      <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
        <p className={`text-sm ${muted}`}>Pick an agent to see what it did.</p>
        <PillButton on={titles} onClick={() => setTitles(!titles)}>Show titles of agents</PillButton>
      </div>
      <div className="grid items-start gap-4 lg:grid-cols-[minmax(0,1fr)_22rem]">
        <Tree root={root} session={s} picked={node.key} titles={titles} onPick={setPicked} />
        <NodePanel key={node.key} node={node} session={s} titles={titles} />
      </div>
      <History root={root} titles={titles} />
    </>
  )
}

/** Without this an empty list of agents would look like "it started none". */
function CollectLine({ workspace, session: s, root }: { workspace: Workspace; session: Session; root: MainNode }) {
  const { attempts, of, collectable } = unknownAgents(root)
  const command = collectable > 0 ? usageCollect(s.session) : null
  if (attempts === 0 || !couldHaveUsage(s)) return null
  return (
    <div className="mb-4 space-y-1.5 text-sm">
      <p>
        Which agents worked is not known for {attempts === of ? (of === 1 ? 'the only attempt' : `all ${count(of)} attempts`) : `${count(attempts)} of ${plural(of, 'attempt')}`}.
        {collectable === 0 && ' The usage was collected, but the logs do not tell.'}
        {command && ' As long as the host keeps its logs, collect it in a terminal:'}
      </p>
      {command && <Command command={command} folder={folderOf(workspace, s.session)} />}
    </div>
  )
}

// ---------------------------------------------------------------------------
// Graph
// ---------------------------------------------------------------------------

const Tree = memo(function Tree({ root, session, picked, titles, onPick }: { root: MainNode; session: Session; picked: string; titles: boolean; onPick: (key: string) => void }) {
  const [open, setOpen] = useState<ReadonlySet<string>>(() => new Set())
  const layout = useMemo(() => layoutTree(root, open), [root, open])
  const toggle = useCallback((key: string) => setOpen((old) => {
    const next = new Set(old)
    if (!next.delete(key)) next.add(key)
    return next
  }), [])
  // The node that is shown first can stand far down; later the reader picks what is in view.
  const view = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const at = layout.items.find((x) => x.kind === 'node' && x.node.key === picked)
    if (at && view.current) view.current.scrollTo(at.x + nodeBox.width > view.current.clientWidth ? at.x - nodeBox.pad : 0, Math.max(0, at.y - view.current.clientHeight / 2))
  }, [])
  return (
    <div ref={view} role="region" aria-label="Agents" tabIndex={0} className={`max-h-[26rem] overflow-auto lg:max-h-[60rem] ${card} ${focusRing}`}>
      <div className="relative" style={{ width: layout.width, height: layout.height }}>
        <svg aria-hidden width={layout.width} height={layout.height} fill="none" strokeWidth={1.5} className="absolute inset-0 stroke-zinc-300 dark:stroke-zinc-600">
          <path d={layout.lines.join('')} />
        </svg>
        <ul>
          {layout.items.map((x) =>
            x.kind === 'node' ? (
              <li key={x.node.key} className="absolute" style={{ left: x.x, top: x.y }}>
                <NodeButton node={x.node} state={stateOf(x.node, session)} on={x.node.key === picked} titles={titles} onPick={onPick} />
              </li>
            ) : (
              <li key={`more ${x.of.key}`} className="absolute" style={{ left: x.x, top: x.y }}>
                <button
                  type="button"
                  aria-expanded={x.hidden === 0}
                  aria-label={`${x.hidden > 0 ? `Show ${x.hidden} more agents` : 'Show fewer agents'} of ${nodeName(x.of)}, ${subtitle(x.of, titles)}`}
                  onClick={() => toggle(x.of.key)}
                  className={`h-8 rounded-md px-2 text-xs font-medium text-indigo-700 underline-offset-2 hover:underline dark:text-indigo-400 ${focusRing}`}
                >
                  {x.hidden > 0 ? `Show ${x.hidden} more` : 'Show fewer'}
                </button>
              </li>
            ),
          )}
        </ul>
      </div>
    </div>
  )
})

function NodeButton({ node: n, state, on, titles, onPick }: { node: Node; state: StatusView; on: boolean; titles: boolean; onPick: (key: string) => void }) {
  const name = nodeName(n)
  const text = [ownSession(n) && 'own session', subtitle(n, titles)].filter(Boolean).join(', ')
  const by = startedByName(n)
  return (
    <button
      type="button"
      aria-pressed={on}
      aria-label={[name, text, state.label, by !== null && `started by ${by}`].filter(Boolean).join(', ')}
      title={[name, text].filter(Boolean).join(': ')}
      onClick={() => onPick(n.key)}
      style={{ width: nodeBox.width, height: nodeBox.height }}
      className={`flex flex-col justify-center rounded-lg border px-2.5 text-left text-xs ${boxTone[state.tone]} ${on ? 'ring-2 ring-indigo-600 dark:ring-indigo-400' : ''} ${focusRing}`}
    >
      <span className="flex w-full items-center gap-1.5">
        <StatusGlyph icon={state.icon} size={12} className={iconTone[state.tone]} />
        <span className="min-w-0 flex-1 truncate text-[13px] font-semibold"><Plain text={name} /></span>
        <span className={`max-w-[55%] shrink-0 truncate text-[11px] ${muted}`}>{state.label}</span>
      </span>
      {text && <span className="mt-0.5 w-full truncate"><Plain text={upper(text)} /></span>}
    </button>
  )
}

const upper = (s: string) => s.replace(/^own session/, 'Own session')

// ---------------------------------------------------------------------------
// The node that is picked
// ---------------------------------------------------------------------------

/** What a sum cost, each kind by itself. What is not known is said in words. */
function costs(sum: Sum): [string, string][] {
  const out: [string, string][] = []
  const and = (n: number, what: string) => (n > 0 ? `, and ${plural(n, 'call')} without ${what}` : '')
  if (sum.usd !== null || sum.calls_without_usd > 0) out.push(['Dollars, estimated', sum.usd === null ? 'Not available' : dollars(sum.usd) + and(sum.calls_without_usd, 'a price')])
  if (sum.credits !== null || sum.calls_without_credits > 0) out.push(['AI credits', sum.credits === null ? 'Not available' : credits(sum.credits) + and(sum.calls_without_credits, 'credits')])
  return out
}

/** Tokens of a node or an attempt without calls: nothing yet, or nothing known. */
const noTokens = (n: Node) => (n.kind === 'card' && (n.attempts.length === 0 || n.attempts.some((a) => a.usage.link === 'none')) ? 'Not available' : n.kind === 'main' ? 'Not available' : 'No calls known')

function NodePanel({ node: n, session: s, titles }: { node: Node; session: Session; titles: boolean }) {
  const by = startedByName(n)
  const task = n.kind === 'card' ? n : n.kind === 'agent' ? n.card : null
  const all = n.kind === 'card' ? n.all : n.own
  const lacking = n.kind === 'card' ? n.attempts.filter((a) => hasNoData(a.usage)).length : 0
  const facts: [string, ReactNode][] = [
    ['State', <StatusPill status={stateOf(n, s)} />],
    ...(task ? ([[task.task ? 'Task' : 'Step', <Plain text={cardTitle(task)} />]] as [string, ReactNode][]) : []),
    ...(n.kind === 'main' ? [] : ([['Started by', by === null ? 'Not known' : <Plain text={by} />]] as [string, ReactNode][])),
    [n.models.length > 1 ? 'Models' : 'Model', n.models.length > 0 ? <Plain text={n.models.join(', ')} /> : 'Not known'],
    ...(n.kind === 'main' ? [] : ([['Time', n.kind === 'card' && n.step ? <Duration step={n.step} /> : (formatDuration(seconds(n.from, n.to)) ?? 'Not known')]] as [string, ReactNode][])),
    ['Tokens', all.calls > 0 ? <span title={`${count(all.tokens)} tokens`}>{compact(all.tokens)}{n.kind === 'card' && n.children.length > 0 && <span className={`block text-xs ${muted}`}>{compact(n.own.tokens)} of them its own</span>}{lacking > 0 && <span className={`block text-xs ${muted}`}>{plural(lacking, 'attempt')} without data</span>}</span> : noTokens(n)],
    ...costs(all),
  ]
  return (
    <section aria-labelledby="picked" className={`min-w-0 p-4 text-sm ${card}`}>
      <h3 id="picked" className={`text-base font-semibold tracking-tight ${wrap}`}><Plain text={nodeName(n)} /></h3>
      {subtitle(n, titles) && <p className={`${muted} ${wrap}`}><Plain text={subtitle(n, titles)} /></p>}
      {ownSession(n) && <p className="mt-1.5"><Tag title="The card works in a session of the host, not in an agent of the main chat">Own session</Tag></p>}
      <dl className="mt-4 grid grid-cols-2 gap-x-4 gap-y-3">
        {facts.map(([name, value]) => (
          <div key={name} className="min-w-0">
            <dt className={`text-xs ${muted}`}>{name}</dt>
            <dd className={`mt-0.5 ${wrap}`}>{value}</dd>
          </div>
        ))}
      </dl>
      {all.usd !== null && <EstimateNote />}
      {n.kind === 'card' && n.step?.session && (
        <div className="mt-4 border-t border-zinc-200 pt-3 dark:border-zinc-800">
          <CardSessionText session={n.step.session} />
        </div>
      )}
      <h4 className="mt-5 mb-1 font-semibold">What it did</h4>
      <Happenings items={happenings(n, titles)} />
    </section>
  )
}

const firstOf = 5

/** The first ones and the last one: how it stands now is never behind the button. */
function Happenings({ items }: { items: Happening[] }) {
  const [all, setAll] = useState(false)
  const day = manyDays(items.map((x) => x.at))
  if (items.length === 0) return <p className={muted}>Nothing is written down.</p>
  const folds = items.length > firstOf + 1
  const hidden = items.length - firstOf
  const shown = folds && !all ? [...items.slice(0, firstOf - 1), items.at(-1)!] : items
  const button = folds && <TextButton expanded={all} onClick={() => setAll(!all)}>{all ? 'Show fewer' : `Show ${hidden} more`}</TextButton>
  return (
    <>
      <ol className="divide-y divide-zinc-200 border-t border-zinc-200 dark:divide-zinc-800 dark:border-zinc-800">
        {shown.map((x, i) => (
          <Fragment key={i}>
            {folds && !all && i === firstOf - 1 && <li className="py-2">{button}</li>}
            <li className="flex gap-3 py-2">
              <span className={`shrink-0 ${day ? 'w-24' : 'w-11'} ${muted}`}>{x.at === null ? <span title="When is not written down"><span aria-hidden>–</span><span className="sr-only">Time not known</span></span> : <Clock at={x.at} day={day} />}</span>
              <span className={`min-w-0 ${wrap}`}>
                <Plain text={x.text} />
                {x.note && <span className={`block ${muted}`}><Plain text={x.note} /></span>}
              </span>
            </li>
          </Fragment>
        ))}
      </ol>
      {all && button}
    </>
  )
}

// ---------------------------------------------------------------------------
// History
// ---------------------------------------------------------------------------

const firstRows = 40

const History = memo(function History({ root, titles }: { root: MainNode; titles: boolean }) {
  const rows = useMemo(() => historyOf(root), [root])
  const [all, setAll] = useState(false)
  const id = useId()
  const day = manyDays(rows.map((r) => r.at))
  return (
    <section aria-labelledby={id} className="mt-8 min-w-0">
      <h3 id={id} className="text-base font-semibold tracking-tight">History of subtasks</h3>
      <p className={`mt-1 mb-3 text-sm ${muted}`}>Everything handed out in this session, by start. The tokens of a row are its own; those of the agents it started stand in their rows.</p>
      <Table label="History of subtasks" head={['Started', 'Agent', 'Subtask', 'Started by', 'State', 'Time', 'Tokens']} minWidth="56rem" numbersFrom={6}>
        {(all ? rows : rows.slice(0, firstRows)).map((r) => (
          <tr key={r.key} className={row}>
            <td className={cell}><Clock at={r.at} day={day} /></td>
            <th scope="row" className={`${cell} font-medium ${wrap}`}><Plain text={nodeName(r.node)} /></th>
            <td className={`${cell} ${wrap}`}><Subtask row={r} titles={titles} /></td>
            <td className={`${cell} ${wrap}`}>{startedByName(r.node) === null ? <span className={muted}>Not known</span> : <Plain text={startedByName(r.node)!} />}</td>
            <td className={cell}><StatusPill status={r.node.kind === 'agent' ? startedAgentState(r.node.mayWork) : attemptState(r.node, r.attempt)} /></td>
            <td className={`${cell} whitespace-nowrap tabular-nums`}><RowTime row={r} /></td>
            <td className={`${cell} text-right whitespace-nowrap tabular-nums`} title={r.sum.calls > 0 ? `${count(r.sum.tokens)} tokens` : undefined}>
              {r.sum.calls > 0 ? compact(r.sum.tokens) : <span className={muted}>{r.node.kind === 'card' && (r.attempt === null || r.attempt.usage.link === 'none') ? 'Not available' : 'No calls known'}</span>}
            </td>
          </tr>
        ))}
      </Table>
      {rows.length > firstRows && <p className="mt-2 text-sm"><TextButton expanded={all} onClick={() => setAll(!all)}>{all ? 'Show fewer' : `Show ${rows.length - firstRows} more`}</TextButton></p>}
    </section>
  )
})

function Subtask({ row: r, titles }: { row: HistoryRow; titles: boolean }) {
  if (r.node.kind === 'agent' && !titles) return <span className={muted}>Title not shown</span>
  if (r.node.kind === 'agent') return r.node.title === null ? <span className={muted}>No title known</span> : <Plain text={r.node.title} />
  const many = r.node.attempts.length > 1 && r.attempt !== null
  return <><Plain text={cardTitle(r.node)} />{many && <span className={muted}>, attempt {r.attempt!.usage.attempt}</span>}{ownSession(r.node) && r.attempt?.last && <span className={`block text-xs ${muted}`}>Own session</span>}</>
}

/** From the start to the handoff, or to the last model call that is known. */
function RowTime({ row: r }: { row: HistoryRow }) {
  const now = useDataTime()
  const c: CardNode | null = r.node.kind === 'card' ? r.node : null
  const newest = c?.step && (r.attempt === null || isNewest(c, r.attempt)) ? c.step : null
  if (newest?.state === 'dispatched' && r.at !== null) return <>{formatDuration(Math.max(0, (now - Date.parse(r.at)) / 1000)) ?? 'Not known'} so far</>
  const text = formatDuration(seconds(r.at, newest?.closed_at ?? r.to))
  return text === null ? <span className={muted}>Not known</span> : text
}
