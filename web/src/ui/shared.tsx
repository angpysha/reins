import { useContext } from 'react'
import type { Attention, CurrentCard, Hub, Repo, Review, ReviewComment, Session, Workspace } from '../api/types'
import * as commands from '../lib/command'
import { findSession, folderOf, isAnswered, isSelfRepo, ownInstall, repoName, unroutedCards } from '../lib/hub'
import { nameOf } from '../lib/lines'
import type { Route } from '../lib/route'
import { gateState, humanize, rollupStatus, sessionStatus, stepState, workspaceStatus } from '../lib/status'
import { plural } from '../lib/time'
import { ServerContext } from '../state/browser'
import { IconBranch, IconFolder } from './icons'
import { Command, Link, Plain, Problems, StatusPill, Tag, Time, card, cell, muted, row, Table, wrap } from './kit'

// Pieces used by more than one page.

export function GitLine({ repo }: { repo: Repo }) {
  const { git } = repo
  if (!git) return <span className={muted}>Git state not known</span>
  return (
    <span className="inline-flex max-w-full flex-wrap items-center gap-x-2">
      <span className="inline-flex max-w-full items-center gap-1" title={git.branch ?? undefined}>
        <IconBranch size={13} className="text-zinc-500" />
        <span className={wrap}>{git.branch ?? `No branch${git.head ? `, at ${git.head}` : ''}`}</span>
      </span>
      <span className={git.changed_files > 0 ? '' : muted}>{git.changed_files > 0 ? plural(git.changed_files, 'changed file') : 'No changes'}</span>
    </span>
  )
}

/** What is out now in one repo, or in the workspace itself. */
export function CurrentList({ workspace, items, showSession = true }: {
  workspace: Workspace
  items: { session: string; key: string; state: string; answered?: string | null }[]
  showSession?: boolean
}) {
  return (
    <ul className="space-y-1">
      {items.map((c) => (
        <li key={`${c.session}/${c.key}`} className="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-sm">
          <StatusPill status={c.answered ? gateState({ state: 'pending', answer_recorded: c.answered }) : stepState(c.state)} />
          <span className={`font-mono text-xs ${wrap}`}>{c.key}</span>
          {showSession && (
            <span className={`text-xs ${muted}`}>
              in <Link to={{ kind: 'session', workspace: workspace.id, session: c.session }}>{c.session}</Link>
            </span>
          )}
        </li>
      ))}
    </ul>
  )
}

export const cardItem = (session: Session, c: CurrentCard) => ({
  session: session.session,
  key: c.key,
  state: c.state,
  answered: c.kind === 'gate' ? (session.gates.find((g) => g.gate === c.key)?.answer_recorded ?? null) : null,
})

/** Steps on specs or docs and open gates: FR-003 shows them under the workspace, never under a guessed repo. */
export function Unrouted({ workspace }: { workspace: Workspace }) {
  const items = unroutedCards(workspace)
  if (items.length === 0) return null
  return (
    <div className="border-t border-zinc-200 px-4 py-3 dark:border-zinc-800">
      <p className={`mb-1.5 text-xs ${muted}`}>In the workspace, not in one repo</p>
      <CurrentList workspace={workspace} items={items.map((x) => cardItem(x.session, x.card))} />
    </div>
  )
}

/** One repo of a workspace, as a row of the workspace card and of the workspace page. */
export function RepoRow({ hub, workspace, repo, details = false }: { hub: Hub; workspace: Workspace; repo: Repo; details?: boolean }) {
  const install = ownInstall(hub, workspace, repo)
  return (
    <li className="grid gap-x-6 gap-y-2 border-t border-zinc-200 px-4 py-3 md:grid-cols-[minmax(0,5fr)_minmax(0,4fr)_minmax(0,6fr)] dark:border-zinc-800">
      <div className="min-w-0">
        <p className="flex flex-wrap items-center gap-x-2 gap-y-1">
          <IconFolder size={14} className="text-zinc-500" />
          <Link to={{ kind: 'repo', workspace: workspace.id, repo: repo.id }} title={repo.path} className="text-sm font-medium">
            {repoName(repo.id)}
          </Link>
          <StatusPill status={rollupStatus(repo.status)} />
        </p>
        {repo.role && <p className={`mt-0.5 text-sm ${muted} ${wrap}`}>{repo.role}</p>}
        {details && !isSelfRepo(repo) && <p className={`mt-0.5 font-mono text-xs ${muted} ${wrap}`}>{repo.path}</p>}
      </div>
      <div className="min-w-0 text-sm">
        <GitLine repo={repo} />
        {details && (
          <p className={`mt-1 ${wrap}`}>
            <span className={muted}>Depends on: </span>
            {repo.depends_on.length === 0 ? <span className={muted}>nothing</span> : <RepoLinks workspace={workspace} ids={repo.depends_on} />}
          </p>
        )}
      </div>
      <div className="min-w-0 space-y-2">
        {repo.current.length > 0 && <CurrentList workspace={workspace} items={repo.current} />}
        {repo.current.length === 0 && repo.own_install === null && repo.status !== 'unavailable' && <p className={`text-sm ${muted}`}>Nothing runs here</p>}
        {install && <OwnInstall install={install} />}
        {!install && repo.own_install !== null && <p className={`text-sm ${muted}`}>Has its own install, which is not in this document.</p>}
        <Problems items={repo.problems} />
      </div>
    </li>
  )
}

/** FR-005: the repo is registered as an install itself; its sessions are shown here, inside this workspace. */
export function OwnInstall({ install }: { install: Workspace }) {
  return (
    <div className="space-y-1 text-sm">
      <p className="flex flex-wrap items-center gap-x-2 gap-y-1">
        <span className={muted}>Has its own install:</span>
        <Link to={{ kind: 'workspace', workspace: install.id }}>{install.name}</Link>
        <StatusPill status={workspaceStatus(install)} />
      </p>
      {install.sessions.some((s) => s.current.length > 0) && (
        <CurrentList workspace={install} items={install.sessions.flatMap((s) => s.current.map((c) => cardItem(s, c)))} />
      )}
    </div>
  )
}

/** Repo ids as links; an id that is not in the repo table stays text. */
export function RepoLinks({ workspace, ids }: { workspace: Workspace; ids: string[] }) {
  return (
    <>
      {ids.map((id, i) => (
        <span key={`${i}:${id}`}>
          {i > 0 && ', '}
          {workspace.repos.some((r) => r.id === id) ? (
            <Link to={{ kind: 'repo', workspace: workspace.id, repo: id }}>{repoName(id)}</Link>
          ) : (
            <span title="Not in the repo table of this workspace">{id}</span>
          )}
        </span>
      ))}
    </>
  )
}

/** When the newest session changed; nothing to say for a workspace without sessions. */
export function Updated({ at, className = '' }: { at: string | null; className?: string }) {
  return (
    <span className={`${muted} ${className}`}>
      {at === null ? 'Update time not known' : <>Updated <Time at={at} /></>}
    </span>
  )
}

export function SessionTable({ workspace, sessions, label }: { workspace: Workspace; sessions: Session[]; label: string }) {
  return (
    <Table label={label} head={['Session', 'Status', 'Repos', 'Steps', 'Updated']}>
      {sessions.map((s) => (
        <tr key={s.session} className={row}>
          <th scope="row" className={`${cell} w-44 min-w-44 font-normal sm:w-2/5`}>
            <Link to={{ kind: 'session', workspace: workspace.id, session: s.session }} className="font-medium">
              {s.session}
            </Link>
            {s.copy !== null && <span className="mt-1 block"><Tag title={s.copy}>In its own copy</Tag></span>}
          </th>
          <td className={cell}>
            <StatusPill status={sessionStatus(s)} />
            {s.usage.over_limits.length > 0 && <span className="mt-1 block"><Tag title={s.usage.over_limits.join('; ')}>Over a usage limit</Tag></span>}
          </td>
          <td className={cell}>{s.repos.length > 0 ? <RepoLinks workspace={workspace} ids={s.repos} /> : <span className={muted}>None named</span>}</td>
          <td className={`${cell} tabular-nums`}>
            {s.steps.length}
            {s.secret_events.length > 0 && (
              <>
                {' '}
                <Tag>{plural(s.secret_events.length, 'secret event')}</Tag>
              </>
            )}
          </td>
          <td className={cell}>
            <Time at={s.updated_at} unknown="Not known" />
          </td>
        </tr>
      ))}
    </Table>
  )
}

export const upperFirst = (s: string) => s.charAt(0).toUpperCase() + s.slice(1)

const FixSays = ({ reply }: { reply: ReviewComment['reply'] }) =>
  reply === null ? 'The fix has not answered it yet.'
    : reply.missing.length > 0 ? <><strong className="font-medium text-amber-700 dark:text-amber-300">Not answered by {reply.missing.join(', ')}</strong>; <Plain text={reply.text} /></>
    : <>The fix says {reply.done ? 'done' : 'not done'}{reply.text && <>: <Plain text={reply.text} /></>}</>

/** The comments of the last answer on one file, next to that file. */
export function AskedFor({ round, comments }: { round: number; comments: ReviewComment[] }) {
  return (
    <div className={`border-t border-zinc-200 px-4 py-3 text-sm dark:border-zinc-800 ${wrap}`}>
      <p className="font-medium">Asked for in round {round}</p>
      <ul className="mt-1 space-y-1">
        {comments.map((c) => (
          <li key={c.id}>
            <span className="font-medium">{c.id}{c.kind === 'remark' && ', remark'}, {nameOf(c.lines ?? '').toLowerCase()}:</span> <span className="whitespace-pre-wrap"><Plain text={c.text} /></span>{' '}
            {c.kind === 'change' && <span className={muted}><FixSays reply={c.reply} /></span>}
          </li>
        ))}
      </ul>
    </div>
  )
}

/** Comments of a review, and what the fix says to each change. */
export function CommentList({ comments }: { comments: ReviewComment[] }) {
  return (
    <ul className={`divide-y divide-zinc-200 dark:divide-zinc-800 ${card}`}>
      {comments.map((c) => (
        <li key={c.id} className="px-4 py-3 text-sm">
          <p className={wrap}>
            <span className="font-medium">{c.id}, {humanize(c.kind).toLowerCase()}</span>{' '}
            {c.path === '' ? 'The whole change' : <span className="font-mono text-xs"><Plain text={c.path} />{c.lines && `:${c.lines}`}</span>}
          </p>
          <p className={`mt-1 whitespace-pre-wrap ${wrap}`}><Plain text={c.text} /></p>
          {c.kind === 'change' && <p className={`mt-1 ${muted} ${wrap}`}><FixSays reply={c.reply} /></p>}
        </li>
      ))}
    </ul>
  )
}

/** The page where this item is read and answered; null when it has none. */
function answerRoute(workspace: Workspace, item: Attention, says: (verb: string) => boolean): Route | null {
  if (item.kind !== 'gate' || item.key === null || isAnswered(item) || says('open') || says('more')) return null
  if (!says('parts')) return { kind: 'gate', workspace: workspace.id, session: item.session, gate: item.key }
  const review = findSession(workspace, item.session)?.review
  return review ? { kind: 'review', workspace: workspace.id, session: item.session, round: review.round } : null
}

/** A review is answered file by file: the document says how. */
const asksFor = (item: Attention | undefined) => (verb: string) => item?.how.includes(`reins review ${verb} `) ?? false

/** Where this item is answered on a page here. Null: it is not, or there is no server that could take the answer. */
export function useAnswerRoute(workspace: Workspace | undefined): (item: Attention | undefined) => Route | null {
  const { live } = useContext(ServerContext)
  return (item) => (live && workspace && item ? answerRoute(workspace, item, asksFor(item)) : null)
}

/** How a gate is answered: on its page here, which asks for a signature, or in the host chat. */
export function GateHelp(props: { workspace: Workspace | undefined; session: string; answered: string | null; item?: Attention | undefined }) {
  const to = useAnswerRoute(props.workspace)(props.item)
  return (
    <div className="space-y-2">
      {to && <p className="text-sm"><Link to={to} className="font-medium">Read and answer here</Link></p>}
      <InChat {...props} says={asksFor(props.item)} second={to !== null} />
    </div>
  )
}

/** `second`: the page itself takes the answer. */
function InChat({ workspace, session, answered, item, says, second }: { workspace: Workspace | undefined; session: string; answered: string | null; item?: Attention | undefined; says: (verb: string) => boolean; second: boolean }) {
  const own = says('parts') ? commands.reviewParts(session) : says('more') ? commands.reviewMore(session) : says('open') ? commands.reviewOpen(session) : null
  if (item && own && !isAnswered(item)) {
    return (
      <div className="space-y-1.5 text-sm">
        <p className={wrap}>{second ? `Or ${item.how}` : upperFirst(item.how)}</p>
        <Command command={own} folder={workspace && folderOf(workspace, session)} />
      </div>
    )
  }
  if (item && item.answer_recorded === 'changes_requested') return <p className={`text-sm ${wrap}`}>{upperFirst(item.how)}</p>
  const next = commands.stepNext(session)
  const host = workspace && workspace.host.length > 0 ? ` (${workspace.host.join(', ')})` : ''
  return (
    <div className="space-y-1.5 text-sm">
      {answered === null ? (
        <p className={wrap}>Answer in the host chat{host} with the gate word, for example “approve” or “reject”.{next && ' Then the run goes on with:'}</p>
      ) : (
        <p className={wrap}>
          Answered in the host chat{host}: <strong className="font-semibold">{answered}</strong>. The tool has not picked it up yet.{next && ' It does with:'}
        </p>
      )}
      {next && <Command command={next} folder={workspace && folderOf(workspace, session)} />}
    </div>
  )
}

export function FailedHelp({ workspace, session, step }: { workspace: Workspace | undefined; session: string; step: string | null }) {
  const retry = step === null ? null : commands.stepRetry(session, step)
  const command = retry ?? commands.showRuns(session)
  return (
    <div className="space-y-1.5 text-sm">
      <p>{retry ? 'Fix the cause, then retry the step yourself in a terminal:' : 'See the runs of the session in a terminal:'}</p>
      {command && <Command command={command} folder={workspace && folderOf(workspace, session)} />}
    </div>
  )
}

export function RefusedHelp({ workspace, session }: { workspace: Workspace | undefined; session: string }) {
  const command = commands.showRuns(session)
  return (
    <div className="space-y-1.5 text-sm">
      <p>The tool will not continue this run. See its state in a terminal:</p>
      {command && <Command command={command} folder={workspace && folderOf(workspace, session)} />}
    </div>
  )
}

/** A session over a limit goes on: there is nothing to answer (FR-036). */
export function UsageLimitHelp({ workspace, session }: { workspace: string; session: string }) {
  return (
    <p className={`text-sm ${wrap}`}>
      A warning only: nothing is stopped and there is nothing to answer. See what it used in{' '}
      <Link to={{ kind: 'session', workspace, session }}>the session</Link>. The limits are in <span className="font-mono text-xs">usage.limits</span> of{' '}
      <span className="font-mono text-xs">pipeline.manifest.json</span>.
    </p>
  )
}

/** Why the verdict of a round does not count, or could not be checked, and the command that makes its file again. No word of who did it: nobody knows. */
const notCounted: Record<string, string> = {
  signature_not_valid: 'There is a verdict that is signed and whose signature is not valid, or that is of another round, so it does not count.',
  not_as_recorded: 'The verdict file and its decision record do not agree, so the verdict does not count. That can be a write that failed or an edit.',
  verdict_lost: 'You answered this round, but the verdict file is not there, so the answer does not count. That can be a write that failed or an edit.',
  verdict_not_readable: 'There is a verdict file for this round that cannot be read, so the answer does not count. That can be a write that failed or an edit.',
}

export function VerdictProblem({ of: r, folder }: { of: Pick<Review, 'verdict_from' | 'verdict_problem' | 'verdict_back' | 'verdict_new_round'>; folder: string | undefined }) {
  const why = notCounted[r.verdict_from ?? '']
  return (
    <>
      {r.verdict_problem !== null && (
        <p className={`mb-3 text-sm ${wrap}`}>
          {why === undefined
            ? 'The signature of the verdict could not be checked: '
            : `${why} ${r.verdict_back !== null || r.verdict_new_round !== null ? 'What is wrong' : 'The approvals and remarks of this round must be given again'}: `}
          {r.verdict_problem}
        </p>
      )}
      {r.verdict_back !== null && (
        <div className="mb-3 text-sm">
          <p className={`mb-1 ${wrap}`}>
            Your signed answer is in its record. Nothing has to be given again: this command makes the verdict file from it, in a terminal.
          </p>
          <Command command={r.verdict_back} folder={folder} />
        </div>
      )}
      {r.verdict_new_round !== null && (
        <div className="mb-3 text-sm">
          <p className={`mb-1 ${wrap}`}>This round takes no other answer: a fix of it was given out, or it was answered in an earlier run. A new round is opened, and you answer that one.</p>
          <Command command={r.verdict_new_round} folder={folder} />
        </div>
      )}
    </>
  )
}
