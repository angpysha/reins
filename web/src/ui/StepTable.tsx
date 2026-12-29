import { useId, useState } from 'react'
import type { CardSession, Step, Workspace } from '../api/types'
import { cardSessionState, stepState } from '../lib/status'
import { formatDuration, relativeTime } from '../lib/time'
import { hostName, isHumanStep, sumOf } from '../lib/usage'
import { useDataTime } from '../state/browser'
import { Command, Empty, StatusPill, Table, Time, cell, focusRing, muted, row, wrap } from './kit'
import { RepoLinks } from './shared'
import { AttemptList, CardUsage, EstimateNote } from './usage'

export function StepTable({ workspace, steps, label, showRepo = false }: { workspace: Workspace; steps: Step[]; label: string; showRepo?: boolean }) {
  if (steps.length === 0) return <Empty>No steps are recorded.</Empty>
  // Without a repo table there is one place only, so a column for it says nothing.
  const repoColumn = showRepo && workspace.repos.some((r) => r.id !== '.')
  const head = ['Step', 'State', ...(repoColumn ? ['Repo'] : []), 'Agent', 'Attempts', 'Refusals', 'Duration', 'Usage', 'Opened']
  return (
    <>
      <Table label={label} head={head} minWidth="64rem">
        {steps.map((s) => (
          <StepRow key={s.key} workspace={workspace} step={s} repoColumn={repoColumn} columns={head.length} />
        ))}
      </Table>
      {steps.some((s) => s.usage?.some((a) => a.amounts.some((x) => x.usd !== null))) && <EstimateNote />}
    </>
  )
}

/** One step. What each attempt used opens below it, so the table keeps one column for it; closed rows cost nothing. */
export function StepRow({ workspace, step: s, repoColumn, columns, startOpen = false }: { workspace: Workspace; step: Step; repoColumn: boolean; columns: number; startOpen?: boolean }) {
  const [open, setOpen] = useState(startOpen)
  const id = useId()
  const human = isHumanStep(s)
  return (
    <>
      <tr className={row}>
        <th scope="row" className={`${cell} w-44 min-w-44 font-normal sm:w-1/4`}>
          <span className={`font-mono text-xs font-medium ${wrap}`} title={s.step_id}>
            {s.key}
          </span>
          {s.task && <span className={`block text-xs ${muted} ${wrap}`}>Task {s.task}</span>}
          {s.error && <span className={`mt-1 block text-sm ${wrap}`}>{s.error}</span>}
        </th>
        <td className={cell}>
          <StatusPill status={stepState(s.state)} />
          {s.gate_outcome && <span className={`mt-0.5 block text-xs ${muted}`}>Answer: {s.gate_outcome}</span>}
          {s.result && s.result !== 'done' && <span className={`mt-0.5 block text-xs ${muted}`}>Result: {s.result}</span>}
        </td>
        {repoColumn && <td className={`${cell} min-w-24`}>{s.repo === null ? <span className={muted}>None named</span> : <RepoLinks workspace={workspace} ids={[s.repo]} />}</td>}
        <td className={`${cell} break-words`}>
          {s.agent || s.role}
          <span className={`block text-xs ${muted}`}>{[s.agent ? s.role : '', !human && s.tier && `${s.tier} model`].filter(Boolean).join(', ')}</span>
        </td>
        <td className={`${cell} tabular-nums`}>{s.attempt}</td>
        <td className={`${cell} tabular-nums`}>{s.refusals}</td>
        <td className={`${cell} whitespace-nowrap tabular-nums`}>
          <Duration step={s} />
        </td>
        <td className={cell}>
          {s.usage === null ? (
            <span className={muted}>{human ? 'No agent' : 'Not collected'}</span>
          ) : (
            <>
              <CardUsage sum={sumOf(s.usage.flatMap((a) => a.amounts))} attempts={s.usage} />
              {s.usage.length > 0 && (
                <button
                  type="button"
                  aria-expanded={open}
                  aria-controls={open ? id : undefined}
                  aria-label={`${open ? 'Hide' : 'Show'} attempts of ${s.key}`}
                  onClick={() => setOpen(!open)}
                  className={`mt-0.5 block rounded-sm py-0.5 text-xs text-indigo-700 underline-offset-2 hover:underline dark:text-indigo-400 ${focusRing}`}
                >
                  {open ? 'Hide' : 'Show'} attempts ({s.usage.length})
                </button>
              )}
            </>
          )}
        </td>
        <td className={cell}>
          <Time at={s.opened_at} unknown="Not known" />
        </td>
      </tr>
      {s.session && (
        <tr>
          <td colSpan={columns} className="p-0">
            <CardSessionLine session={s.session} />
          </td>
        </tr>
      )}
      {s.older_sessions.map((c, i) => (
        <tr key={i}>
          <td colSpan={columns} className="p-0">
            <CardSessionLine session={c} older />
          </td>
        </tr>
      ))}
      {open && s.usage && (
        <tr id={id}>
          <td colSpan={columns} className="p-0">
            <div className={below}>
              <AttemptList attempts={s.usage} />
            </div>
          </td>
        </tr>
      )}
    </>
  )
}

/** A row below a step stays in view while the table scrolls sideways on a narrow screen. */
const below = 'sticky left-0 w-[min(100%,calc(100vw-2.125rem))] bg-zinc-50 px-4 py-3 dark:bg-zinc-950/60'

/** How to do it in words; the command at their end can be copied. */
function How({ what, text, command }: { what: string; text: string | null; command: string | null }) {
  if (text === null) return null
  const atEnd = command !== null && text.endsWith(command)
  return (
    <div className={`flex flex-wrap items-center gap-x-1.5 gap-y-1 ${wrap}`}>
      <span className={muted}>{what}:</span> <span className={wrap}>{atEnd ? text.slice(0, -command.length).trimEnd() : text}</span>
      {command !== null && <> <Command command={command} /></>}
    </div>
  )
}

const CardSessionLine = (props: { session: CardSession; older?: boolean }) => <div className={below}><CardSessionText {...props} /></div>

/** The host session a card runs in (023): the texts say how, and no link is made up. */
export function CardSessionText({ session: c, older = false }: { session: CardSession; older?: boolean }) {
  return (
    <div className="space-y-1 text-sm">
      <p className="flex flex-wrap items-center gap-x-2 gap-y-1">
        <span className={muted}>{older ? 'Older session, still at work' : 'Session'}</span>
        <span className={`font-mono text-xs ${wrap}`}>{c.title}</span>
        <StatusPill status={cardSessionState(c.state)} />
        <span className={muted}>
          in {hostName(c.host)}{c.since !== null && <>, <Time at={c.since} /></>}
        </span>
      </p>
      {c.why && <p className={wrap}>{c.why}</p>}
      <How what="Open" text={c.open} command={c.open_command} />
      <How what="Stop" text={c.stop} command={c.stop_command} />
    </div>
  )
}

/** The recorded duration, or how long a step has been out. */
export function Duration({ step }: { step: Step }) {
  const now = useDataTime()
  const done = formatDuration(step.duration_s)
  if (done) return done
  const since = step.dispatched_at ?? step.opened_at
  if (step.state === 'dispatched' && relativeTime(since, now) !== null) {
    return <>{formatDuration(Math.max(0, (now - Date.parse(since)) / 1000))} so far</>
  }
  return <span className={muted}>Not known</span>
}
