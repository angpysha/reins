import { useMemo } from 'react'
import type { Session, Task, Workspace } from '../api/types'
import { compact } from '../lib/number'
import { taskState } from '../lib/status'
import { plural } from '../lib/time'
import { andList, boardColumns, taskWork } from '../lib/tasks'
import type { ColumnKey } from '../lib/tasks'
import { StatusGlyph } from './icons'
import { Empty, Link, Plain, StatusPill, card, focusRing, iconTone, muted, wrap } from './kit'
import { RepoLinks } from './shared'

/** Why there are no tasks to show, for the board and the graph. */
export const NoTasks = ({ tasks }: { tasks: Task[] | null }) =>
  tasks === null ? <Empty>No plan with tasks was accepted yet in this session, or it cannot be read. The tasks stand here once it is.</Empty> : <Empty>The accepted plan has no tasks.</Empty>

const title = (key: ColumnKey) => (key === 'other' ? { ...taskState('other'), label: 'Other states' } : taskState(key))

export function BoardTab({ workspace, session: s }: { workspace: Workspace; session: Session }) {
  const columns = useMemo(() => boardColumns(s.tasks ?? []), [s.tasks])
  if (s.tasks === null || s.tasks.length === 0) return <NoTasks tasks={s.tasks} />
  return (
    <>
      <p className={`mb-4 text-sm ${muted}`}>Cards move by themselves when an agent hands in its work. The board only shows; nothing is answered here.</p>
      <div
        role="region"
        aria-label="Board"
        tabIndex={0}
        className={`-m-1 grid gap-x-4 gap-y-6 rounded-xl p-1 sm:auto-cols-[minmax(13rem,1fr)] sm:grid-flow-col sm:overflow-x-auto ${focusRing}`}
      >
        {columns.map(({ key, tasks }) => {
          const look = title(key)
          return (
            <section key={key} aria-labelledby={`column-${key}`} className="min-w-0">
              <h3 id={`column-${key}`} title={look.hint} className="flex items-center gap-2 text-sm font-semibold">
                <StatusGlyph icon={look.icon} size={14} className={iconTone[look.tone]} />
                {look.label}
                <span className={`font-normal tabular-nums ${muted}`}>{tasks.length}</span>
              </h3>
              {tasks.length === 0 ? (
                <p className={`mt-3 text-sm ${muted}`}>None</p>
              ) : (
                <ul className="mt-3 space-y-3">
                  {tasks.map((t, i) => (
                    <li key={`${i}:${t.id}`}>
                      <TaskCard workspace={workspace} session={s} task={t} column={key} />
                    </li>
                  ))}
                </ul>
              )}
            </section>
          )
        })}
      </div>
    </>
  )
}

function TaskCard({ workspace: w, session: s, task: t, column }: { workspace: Workspace; session: Session; task: Task; column: ColumnKey }) {
  const { step, sum, lacking, started } = taskWork(s, t)
  const open = t.waits_for.filter((x) => x.open).map((x) => x.id)
  return (
    <article className={`space-y-2 p-3 text-sm ${card} ${wrap}`}>
      <div>
        <p className={`flex flex-wrap items-center justify-between gap-1 font-mono text-xs ${muted}`}>
          <Plain text={t.id} />
          {t.state !== column && <span className="font-sans"><StatusPill status={taskState(t.state)} /></span>}
        </p>
        {t.title && <h4 className="mt-0.5 font-semibold"><Plain text={t.title} /></h4>}
        {t.repo !== null && w.repos.length > 1 && <p className="mt-0.5 text-xs"><RepoLinks workspace={w} ids={[t.repo]} /></p>}
      </div>
      {open.length > 0 && <p>Waits for <Plain text={andList(open)} /></p>}
      {step === null ? (
        <p className={muted}>Not started</p>
      ) : (
        <>
          <div>
            <p>{step.agent || step.role}, attempt {step.attempt}</p>
            <p className={muted}>
              {sum.calls > 0 ? `${compact(sum.tokens)} tokens` : lacking > 0 ? 'Tokens not available' : 'No tokens known yet'}
              {sum.calls > 0 && lacking > 0 && `, ${plural(lacking, 'attempt')} without data`}
            </p>
            {started !== null && started > 0 && <p className={muted}>Started {plural(started, 'agent')}</p>}
            {step.refusals > 0 && <p className={muted}>{plural(step.refusals, 'handoff')} refused</p>}
          </div>
          <Link to={{ kind: 'agents', workspace: w.id, session: s.session, card: step.key }} className="inline-block" title={`Agents of ${t.id}`}>
            Show its agents
          </Link>
        </>
      )}
    </article>
  )
}
