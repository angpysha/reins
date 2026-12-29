import { useEffect, useMemo, useState } from 'react'
import type { Attention, Gate, Review, SecretEvent, Session, Workspace } from '../api/types'
import { gateSource, gateState, humanize, isLegacySession, markState, partState, reviewState, secretEventType, usageState } from '../lib/status'
import { agentTree, tokensByAgent, tokensByTask } from '../lib/agents'
import { usageCollect } from '../lib/command'
import { folderOf } from '../lib/hub'
import { plural } from '../lib/time'
import { couldHaveUsage, hostName, laterWithoutData, orchestrationName, sessionModels, sessionParts, sumOf } from '../lib/usage'
import { mayBeCut } from '../state/hubSource'
import type { HubSource, ReportResult } from '../state/hubSource'
import { Command, Empty, Facts, Problems, Section, StatusPill, Table, Time, card, cell, focusRing, muted, row, wrap } from './kit'
import { CommentList, CurrentList, FailedHelp, GateHelp, RefusedHelp, RepoLinks, VerdictProblem, cardItem } from './shared'
import { SessionHead } from './SessionTabs'
import { StepTable } from './StepTable'
import { AttemptList, CardUsage, EstimateNote, LimitsLine, TokenBars, TokenSplit, UsageTable } from './usage'

const NotKnown = () => <span className={muted}>Not known</span>
const mono = (text: string | null) => (text === null ? <NotKnown /> : <span className="font-mono text-xs">{text}</span>)

export function SessionPage({ workspace: w, session: s, source, attention }: { workspace: Workspace; session: Session; source: HubSource; attention: Attention[] }) {
  const legacy = isLegacySession(s)
  // No run data at all: from before run tracking, or a session folder that is empty or unreadable.
  const bare = s.status === 'none' && s.steps.length === 0 && s.gates.length === 0
  return (
    <>
      <SessionHead workspace={w} session={s} tab="session" />
      {legacy && (
        <p className="mt-3 text-sm">
          This session is from before run tracking. Its last written status is “{s.session_status}”; it has no steps or gates, and nothing is running.
        </p>
      )}
      <Problems items={s.problems} />
      {s.engine_error && <Problems items={[s.engine_error]} title="The run stopped with an error" />}

      {!legacy && <Now workspace={w} session={s} items={attention.filter((a) => a.workspace === w.id && a.session === s.session)} />}

      {!bare && (
        <>
          <Section id="steps" title="Steps">
            <StepTable workspace={w} steps={s.steps} label="Steps" showRepo />
          </Section>
          <Section id="gates" title="Gates">
            {s.gates.length === 0 ? <Empty>This run has no gates.</Empty> : <GateTable gates={s.gates} />}
          </Section>
        </>
      )}

      {s.review && (
        <Section id="review" title={`Review, round ${s.review.round}`}>
          <ReviewParts review={s.review} folder={folderOf(w, s.session)} />
        </Section>
      )}

      <Section id="usage" title="Usage">
        <Usage workspace={w} session={s} />
      </Section>

      <Section id="secrets" title="Secret events" note="Only the rule and the place are shown, never the value.">
        {s.secret_events.length === 0 ? <Empty>No secret events.</Empty> : <SecretTable events={s.secret_events} />}
      </Section>

      <Section id="report" title="Report">
        {s.report ? <Report key={`${w.id}/${s.session}`} workspace={w.id} session={s.session} version={s.updated_at} source={source} /> : <Empty>There is no report for this session.</Empty>}
      </Section>

      <Section id="run" title="Run">
        <Facts
          items={[
            ['Workflow', s.workflow_id ?? <NotKnown />],
            ['Repos', s.repos.length > 0 ? <RepoLinks workspace={w} ids={s.repos} /> : <span className={muted}>None named</span>],
            ['Runs recorded', String(s.runs_total)],
            ['Engine run', mono(s.engine_run_id)],
            ['Engine status', s.engine_status ?? <NotKnown />],
            ['Session status', s.session_status ?? <NotKnown />],
            ['Workflow status', s.twin_status ?? <NotKnown />],
            ['Run lock', humanize(s.lock)],
            ['Gate answers', s.attest === 'hook' ? 'Checked against the chat' : s.attest === 'none' ? 'Not checked against the chat' : (s.attest ?? <NotKnown />)],
            ['Ended', s.ended ? <>{humanize(s.ended.how)}, <Time at={s.ended.at} /></> : <span className={muted}>No</span>],
            ...(s.legacy ? ([['Lane format', 'Before agent steps']] as [string, string][]) : []),
          ]}
        />
      </Section>
    </>
  )
}

/** What is out now, and what the human can do about it. */
function Now({ workspace, session: s, items }: { workspace: Workspace; session: Session; items: Attention[] }) {
  const gates = s.gates.filter((g) => g.state === 'pending')
  const failed = s.steps.find((x) => x.state === 'failed')
  if (s.current.length === 0 && s.status !== 'failed' && s.status !== 'refused') return null
  return (
    <Section id="now" title="Now">
      <div className={`space-y-4 p-4 ${card}`}>
        {s.current.length > 0 && <CurrentList workspace={workspace} items={s.current.map((c) => cardItem(s, c))} showSession={false} />}
        {s.status === 'refused' ? (
          <RefusedHelp workspace={workspace} session={s.session} />
        ) : s.status === 'failed' ? (
          <FailedHelp workspace={workspace} session={s.session} step={failed?.key ?? null} />
        ) : (
          gates.map((g) => (
            <div key={g.gate}>
              <h3 className={`mb-1 text-sm font-medium ${wrap}`}>Gate {g.gate}</h3>
              <GateHelp workspace={workspace} session={s.session} answered={g.answer_recorded} item={items.find((a) => a.kind === 'gate' && a.key === g.gate)} />
            </div>
          ))
        )}
      </div>
    </Section>
  )
}

function Usage({ workspace: w, session: s }: { workspace: Workspace; session: Session }) {
  const u = s.usage
  const collect = usageCollect(s.session)
  if (!couldHaveUsage(s) && u.state !== 'collected') return <Empty>No agent worked in this session as far as reins knows, so there is nothing to collect.</Empty>
  if (u.state !== 'collected') {
    return (
      <div className="space-y-3">
        <div className="flex flex-wrap items-center gap-2 text-sm">
          <StatusPill status={usageState(u.state)} />
          <span>What this session used is not known. It is not zero.{u.cards > 0 && ` It has ${plural(u.cards, 'card')}.`}</span>
        </div>
        <Problems items={u.problems} title="Problems of the collection" />
        {collect && (
          <div className="space-y-1.5 text-sm">
            <p>Collect it from the logs of the host in a terminal, as long as the host keeps them:</p>
            <Command command={collect} folder={folderOf(w, s.session)} />
          </div>
        )}
      </div>
    )
  }
  const parts = sessionParts(s)
  const models = sessionModels(s)
  return (
    <>
      {u.over_limits.length > 0 && (
        <>
          <Problems items={u.over_limits} title="Over a usage limit" />
          <p className={`mt-2 text-sm ${muted}`}>A warning only: nothing is stopped and there is nothing to answer.</p>
        </>
      )}
      <Problems items={u.problems} title="Problems of the collection" />
      <p className="mt-3 mb-3 text-sm">
        Collected <Time at={u.collected_at} unknown="at a time that is not known" />.{' '}
        {u.cards_without_data > 0
          ? `${u.cards_without_data} of ${plural(u.cards, 'card')} ${u.cards_without_data === 1 ? 'has' : 'have'} no data for at least one attempt, so the real use is higher.`
          : `${plural(u.cards, 'card')}, all with data.`}
      </p>
      <UsageTable
        label="Usage of the session"
        first="Part"
        items={[
          { key: 'steps', name: 'Steps, all attempts', sum: parts.steps.sum, tally: parts.steps },
          ...(u.earlier_cards.length > 0 ? [{ key: 'earlier', name: 'Steps of earlier runs', sum: parts.earlier.sum, tally: parts.earlier }] : []),
          { key: 'main', name: orchestrationName, sum: parts.orchestration },
          { key: 'total', name: 'Total', sum: u.total, tally: { cards: u.cards, lacking: u.cards_without_data }, strong: true },
          { key: 'later', name: <span className={muted}>Later attempts, part of the total</span>, sum: u.later_attempts, lacking: laterWithoutData([s], { from: null, to: '' }) },
        ]}
      />
      <EstimateNote />
      <LimitsLine workspace={w} />
      <Bars session={s} />
      {u.total.calls > 0 && (
        <>
          <h3 className="mt-5 mb-2 text-sm font-semibold">Kinds of tokens</h3>
          <TokenSplit sum={u.total} />
          <h3 className="mt-5 mb-2 text-sm font-semibold">By model</h3>
          <UsageTable
            label="Usage by model"
            first="Model"
            items={models.map((m) => ({ key: `${m.host} ${m.model}`, sum: m.sum, name: <>{m.model || 'Model not named'}<span className={`block text-xs ${muted}`}>{hostName(m.host)}</span></> }))}
          />
        </>
      )}
      {u.earlier_cards.length > 0 && (
        <>
          <h3 className="mt-5 text-sm font-semibold">Steps of earlier runs</h3>
          <p className={`mb-2 text-sm ${muted}`}>The session was started again. These steps are not in the table above, but what they used is in the total.</p>
          <ul className={`divide-y divide-zinc-200 dark:divide-zinc-800 ${card}`}>
            {u.earlier_cards.map((c, i) => (
              <li key={i} className="space-y-3 px-4 py-3">
                <div className="flex flex-wrap items-start gap-x-6 gap-y-1 text-sm">
                  <span className={`font-mono text-xs leading-5 font-medium ${wrap}`}>{c.key}</span>
                  {c.repo !== null && <span><RepoLinks workspace={w} ids={[c.repo]} /></span>}
                  <span><CardUsage sum={sumOf(c.attempts.flatMap((a) => a.amounts))} attempts={c.attempts} /></span>
                </div>
                <AttemptList attempts={c.attempts} />
              </li>
            ))}
          </ul>
        </>
      )}
    </>
  )
}

function Bars({ session }: { session: Session }) {
  const root = useMemo(() => agentTree(session), [session])
  const agents = tokensByAgent(root)
  const tasks = tokensByTask(root)
  if (agents.length === 0) return null
  return (
    <div className="mt-5 grid items-start gap-4 lg:grid-cols-2">
      <TokenBars title="Tokens by agent" bars={agents} note="An agent that a card started is counted by its own type, where the host tells it." />
      <TokenBars title="Tokens by task" bars={tasks} note="With everything the cards of the task started. Work for no single task, and what is not known, is not in it." />
    </div>
  )
}

/** The files of the newest round and what the human wrote about them. It only shows; an answer is given in the chat or on the page of the review. */
function ReviewParts({ review: r, folder }: { review: Review; folder: string | undefined }) {
  const more = r.parts && r.parts_total !== null ? r.parts_total - r.parts.length : 0
  return (
    <>
      <p className="mb-3 flex flex-wrap items-center gap-2 text-sm">
        <StatusPill status={reviewState(r)} />
        <span>
          {r.verdict === null ? <>opened <Time at={r.opened_at} /></> : <Time at={r.verdict_at} />}
          {r.verdict !== null && r.comments.length === 0 && r.parts === null && ', for the whole round'}
        </span>
      </p>
      <VerdictProblem of={r} folder={folder} />
      {r.parts === null ? (
        r.verdict === null && <Empty>The files are not listed yet. That happens when the review is shown with reins review parts.</Empty>
      ) : (
        <Table label="Files of the review" head={['File', 'State', 'Approved in']}>
          {r.parts.map((p) => (
            <tr key={p.number} className={row}>
              <th scope="row" className={`${cell} font-mono text-xs font-medium ${wrap}`}>
                {p.number}. {p.path}
                {p.marks.length > 0 && <span className="mt-1 flex flex-wrap gap-1 font-sans">{[...new Set(p.marks.map((m) => m.kind))].map((k) => <StatusPill key={k} status={markState(k)} />)}</span>}
              </th>
              <td className={cell}>
                <StatusPill status={partState(p.state)} />
                {p.note && <span className={`mt-1 block text-xs ${muted} ${wrap}`}>{p.note}</span>}
              </td>
              <td className={cell}>{p.approved_in === null ? <span className={muted}>None</span> : `Round ${p.approved_in}`}</td>
            </tr>
          ))}
        </Table>
      )}
      {more > 0 && <p className={`mt-2 text-sm ${muted}`}>And {plural(more, 'more file', 'more files')}, not shown here.</p>}
      {r.comments.length > 0 && (
        <>
          <h3 className="mt-5 mb-2 text-sm font-semibold">Comments</h3>
          <CommentList comments={r.comments} />
        </>
      )}
    </>
  )
}

function GateTable({ gates }: { gates: Gate[] }) {
  return (
    <Table label="Gates" head={['Gate', 'State', 'Verdict', 'Source', 'When']}>
      {gates.map((g) => (
        <tr key={g.gate} className={row}>
          <th scope="row" className={`${cell} font-mono text-xs font-medium ${wrap}`}>{g.gate}</th>
          <td className={cell}>
            <StatusPill status={gateState(g)} />
          </td>
          <td className={`${cell} ${wrap}`}>
            {g.verdict ?? (g.answer_recorded === null ? <span className={muted}>None</span> : `${g.answer_recorded} (in chat)`)}
          </td>
          <td className={cell} title={g.source ?? undefined}>
            {g.source === null ? <span className={muted}>None</span> : gateSource(g.source)}
          </td>
          <td className={cell}>
            <Time at={g.at ?? g.answer_at} unknown="Not yet" />
          </td>
        </tr>
      ))}
    </Table>
  )
}

function SecretTable({ events }: { events: SecretEvent[] }) {
  const none = <span className={muted}>Not given</span>
  return (
    <Table label="Secret events" head={['Event', 'Rule', 'Where', 'Step or tool', 'When']}>
      {events.map((e, i) => (
        <tr key={i} className={row}>
          <th scope="row" className={`${cell} font-normal`}>
            {secretEventType(e.type)}
            {e.reason && <span className={`block text-xs ${muted} ${wrap}`}>{e.reason}</span>}
          </th>
          <td className={`${cell} ${wrap}`}>{e.rule ?? none}</td>
          <td className={`${cell} font-mono text-xs ${wrap}`}>
            {e.file === undefined ? <span className="font-sans text-sm">{none}</span> : `${e.file}${e.line === undefined ? '' : `:${e.line}`}`}
            {e.commit && <span className={`block ${muted}`}>commit {e.commit}</span>}
          </td>
          <td className={`${cell} ${wrap}`}>{e.key ?? e.tool ?? none}</td>
          <td className={cell}>
            <Time at={e.at} />
          </td>
        </tr>
      ))}
    </Table>
  )
}

/** The report as plain text. It is read again when the session changes; the old text stays until then. */
function Report({ workspace, session, version, source }: { workspace: string; session: string; version: string | null; source: HubSource }) {
  const [result, setResult] = useState<ReportResult | null>(null)
  useEffect(() => {
    const stop = new AbortController()
    void source.report(workspace, session, stop.signal).then((r) => {
      if (stop.signal.aborted) return
      setResult((old) => (r.ok || !old?.ok ? r : old))
    })
    return () => stop.abort()
  }, [workspace, session, version, source])
  return <ReportView result={result} />
}

export function ReportView({ result }: { result: ReportResult | null }) {
  if (result === null) return <Empty>Loading the report…</Empty>
  if (!result.ok) return <Empty>{result.error}</Empty>
  return (
    <>
      <pre tabIndex={0} role="region" aria-label="Report text" className={`max-h-[40rem] overflow-auto p-4 font-mono text-xs leading-relaxed whitespace-pre-wrap ${wrap} ${card} ${focusRing}`}>
        {result.text}
      </pre>
      {mayBeCut(result.text) && <p className={`mt-2 text-sm ${muted}`}>Only the first 64 KB are shown.</p>}
    </>
  )
}
