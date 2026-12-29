import { useId, useMemo, useState } from 'react'
import type { ReactNode } from 'react'
import type { Session, Task } from '../api/types'
import { taskState } from '../lib/status'
import { plural } from '../lib/time'
import { andList, box, byId, edgesOf, layoutTasks, relatedTo, taskWork } from '../lib/tasks'
import { NoTasks } from './BoardTab'
import { StatusGlyph } from './icons'
import { Plain, StatusPill, boxTone, card, focusRing, iconTone, muted, wrap } from './kit'

const states = ['done', 'in_progress', 'failed', 'in_review', 'ready', 'waiting']

export function GraphTab({ session: s }: { session: Session }) {
  const tasks = useMemo(() => s.tasks ?? [], [s.tasks])
  const graph = useMemo(() => layoutTasks(tasks), [tasks])
  const edges = useMemo(() => edgesOf(tasks), [tasks])
  const [picked, setPicked] = useState<string | null>(null)
  const [over, setOver] = useState<string | null>(null)
  const active = over ?? picked
  const related = useMemo(() => (active === null ? null : relatedTo(edges, active)), [edges, active])
  const arrow = useId()
  if (s.tasks === null || tasks.length === 0) return <NoTasks tasks={s.tasks} />

  const used = states.filter((x) => tasks.some((t) => t.state === x))
  const taskBox = (task: Task, key: number | string, className: string, style?: { left: number; top: number }) => (
    <TaskBox
      key={key}
      session={s}
      task={task}
      className={className}
      style={style}
      pressed={picked === task.id}
      dim={related !== null && !related.has(task.id)}
      strong={active === task.id}
      onPick={() => setPicked(picked === task.id ? null : task.id)}
      onOver={setOver}
    />
  )
  const grid = (items: Task[]) => <div className="grid grid-cols-[repeat(auto-fill,minmax(min(100%,13rem),1fr))] gap-3">{items.map((t, i) => taskBox(t, `${i}:${t.id}`, 'min-h-[72px] w-full'))}</div>

  return (
    <>
      <div className="mb-3 flex flex-wrap items-center gap-2 text-sm">
        {used.map((x) => <StatusPill key={x} status={taskState(x)} />)}
        <span className={`sm:ml-auto ${muted}`}>{tasks.filter((t) => t.state === 'done').length} of {plural(tasks.length, 'task')} done</span>
      </div>

      {graph.placed.length === 0 ? (
        <>
          <p className="mb-3 text-sm">No order between the tasks is written down.</p>
          {grid(tasks)}
        </>
      ) : (
        <>
          {/* `Holds` below says the same in words. */}
          <div role="region" aria-label="Task graph" tabIndex={0} className={`max-h-[80vh] overflow-auto ${card} ${focusRing}`}>
            <div className="relative mx-auto" style={{ width: graph.width, height: graph.height }}>
              <svg aria-hidden width={graph.width} height={graph.height} className="absolute inset-0" fill="none">
                <Arrowhead id={`${arrow}a`} className="fill-zinc-400 dark:fill-zinc-500" />
                <Arrowhead id={`${arrow}b`} className="fill-indigo-600 dark:fill-indigo-400" />
                {graph.arrows.map((a) => {
                  const on = active !== null && (a.from === active || a.to === active)
                  return (
                    <path
                      key={JSON.stringify([a.from, a.to])}
                      d={a.path}
                      strokeWidth={on ? 2 : 1.5}
                      strokeDasharray={a.open ? '5 4' : undefined}
                      markerEnd={`url(#${arrow}${on ? 'b' : 'a'})`}
                      className={on ? 'stroke-indigo-600 dark:stroke-indigo-400' : `stroke-zinc-400 dark:stroke-zinc-500 ${active === null ? '' : 'opacity-30'}`}
                    />
                  )
                })}
              </svg>
              {graph.placed.map(({ task, x, y }) => taskBox(task, task.id, 'absolute h-[72px] w-[208px]', { left: x, top: y }))}
            </div>
          </div>
          <p className={`mt-2 text-sm ${muted}`}>
            An arrow goes from a task to the one that waits for it; dashed while it still waits.
            {graph.implied > 0 && ` ${plural(graph.implied, 'order')} that ${graph.implied === 1 ? 'follows' : 'follow'} from others ${graph.implied === 1 ? 'has' : 'have'} no arrow.`}
          </p>
          {graph.circles.map((c) => (
            <p key={c.join('\0')} className={`mt-2 text-sm ${wrap}`}>
              <strong className="font-semibold"><Plain text={andList(c)} /> wait for each other,</strong> so none of them can come first. There is no arrow between them.
            </p>
          ))}
          {graph.loose.length > 0 && (
            <>
              <h3 className="mt-6 mb-2 text-sm font-semibold">Without a written order</h3>
              {grid(graph.loose)}
            </>
          )}
          <Holds tasks={tasks} chain={graph.chain} />
        </>
      )}
    </>
  )
}

export const Arrowhead = ({ id, className }: { id: string; className: string }) => (
  <marker id={id} viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse" orient="auto">
    <path d="M0 0L8 4L0 8Z" className={className} />
  </marker>
)

function TaskBox({ session, task: t, className, style, pressed, dim, strong, onPick, onOver }: {
  session: Session
  task: Task
  className: string
  style?: { left: number; top: number } | undefined
  pressed: boolean
  dim: boolean
  strong: boolean
  onPick: () => void
  onOver: (id: string | null) => void
}) {
  const look = taskState(t.state)
  const { step } = taskWork(session, t)
  const name = [t.id, t.title].filter(Boolean).join(' ')
  const waits = t.waits_for.map((w) => w.id)
  return (
    <button
      type="button"
      aria-pressed={pressed}
      aria-label={`${name}: ${look.label}${waits.length > 0 ? `, waits for ${andList(waits)}` : ''}`}
      title={name}
      onClick={onPick}
      onMouseEnter={() => onOver(t.id)}
      onMouseLeave={() => onOver(null)}
      onFocus={() => onOver(t.id)}
      onBlur={() => onOver(null)}
      style={{ ...style, width: style ? box.width : undefined }}
      className={`flex flex-col justify-center rounded-lg border px-3 py-1.5 text-left text-xs transition-opacity motion-reduce:transition-none ${boxTone[look.tone]} ${t.state === 'waiting' ? 'border-dashed' : ''} ${strong ? 'ring-2 ring-indigo-600 dark:ring-indigo-400' : ''} ${dim ? 'opacity-40' : ''} ${focusRing} ${className}`}
    >
      <span className={`line-clamp-2 text-[13px] leading-tight font-semibold ${wrap}`}><Plain text={name} /></span>
      <span className="mt-1 flex w-full items-center gap-1">
        <StatusGlyph icon={look.icon} size={12} className={iconTone[look.tone]} />
        <span className="truncate">{look.label}{step?.agent && `, ${step.agent}`}</span>
      </span>
    </button>
  )
}

/** The orders in words: what is open first, then all of them. */
function Holds({ tasks, chain }: { tasks: Task[]; chain: string[] }) {
  const known = byId(tasks)
  const name = (t: Task) => <Plain text={[t.id, t.title].filter(Boolean).join(' ')} />
  const stateOf = (id: string) => {
    const t = known.get(id)
    return t ? `${id}: ${taskState(t.state).label.toLowerCase()}` : `${id} is not in the plan`
  }
  const held = tasks.filter((t) => t.waits_for.some((w) => w.open))
  const item = (key: string, first: ReactNode, second: ReactNode) => (
    <li key={key} className={`py-2.5 text-sm ${wrap}`}>
      <p className="font-medium">{first}</p>
      <p className={`mt-0.5 ${muted}`}>{second}</p>
    </li>
  )
  const done = chain.filter((id) => known.get(id)?.state === 'done').length
  return (
    <section aria-labelledby="holds" className="mt-8 max-w-3xl">
      <h3 id="holds" className="text-base font-semibold tracking-tight">What holds the work</h3>
      <ul className="mt-2 divide-y divide-zinc-200 border-y border-zinc-200 dark:divide-zinc-800 dark:border-zinc-800">
        {held.length === 0 && <li className={`py-2.5 text-sm ${muted}`}>No task waits for another one now.</li>}
        {held.map((t, i) => {
          const open = t.waits_for.filter((w) => w.open)
          const files = open.filter((w) => w.why === 'files').map((w) => w.id)
          return item(
            `${i}:${t.id}`,
            <>{name(t)} waits for <Plain text={andList(open.map((w) => w.id))} /></>,
            <><Plain text={open.map((w) => stateOf(w.id)).join(', ')} />{files.length > 0 && <>. Its card was held back because of the files of <Plain text={andList(files)} /></>}</>,
          )
        })}
        {chain.length > 2 && item('chain', <>Longest chain: <Plain text={chain.join(', ')} /></>, `${done} of its ${chain.length} tasks ${done === 1 ? 'is' : 'are'} done`)}
      </ul>
      <details className="mt-3 text-sm">
        <summary className={`w-fit cursor-pointer rounded-sm text-indigo-700 dark:text-indigo-400 ${focusRing}`}>Every written order</summary>
        <ul className={`mt-2 space-y-1 ${wrap}`}>
          {tasks.filter((t) => t.waits_for.length > 0).map((t, i) => (
            <li key={`${i}:${t.id}`}>{name(t)} comes after <Plain text={andList(t.waits_for.map((w) => w.id))} /></li>
          ))}
        </ul>
      </details>
    </section>
  )
}
