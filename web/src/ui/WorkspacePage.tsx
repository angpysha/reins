import { useMemo } from 'react'
import type { Bypass, Hub, Workspace } from '../api/types'
import { findSession, parentOf, repoName } from '../lib/hub'
import { specKit, workspaceStatus } from '../lib/status'
import { plural } from '../lib/time'
import { couldHaveUsage, isCollected, rangeOf, rankBy, sliceOf } from '../lib/usage'
import type { Group, UsageView } from '../lib/usage'
import { useDataTime } from '../state/browser'
import { Command, Empty, Facts, Link, PageTitle, Problems, Section, StatusPill, Table, Tag, Tags, Time, card, cell, muted, row, wrap } from './kit'
import { RepoRow, SessionTable, Unrouted, Updated } from './shared'
import { Breakdown, Choice, EstimateNote, Figures, Gaps, LimitsLine, PeriodChoice, RangeText, RankChoice, TopSessions, groupLabel } from './usage'

const noInstall: Record<string, string> = {
  path_unavailable: 'The registered folder does not exist or cannot be read. Nothing below could be read from it.',
  not_installed: 'The folder is registered but has no reins install.',
  manifest_error: 'pipeline.manifest.json could not be read, so the setup and the repo table are not known.',
}

interface Props {
  hub: Hub
  workspace: Workspace
  usage: UsageView
  onUsage: (next: UsageView) => void
}

export function WorkspacePage({ hub, workspace: w, usage, onUsage }: Props) {
  const parent = parentOf(hub, w)
  return (
    <>
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
        <PageTitle>{w.name}</PageTitle>
        <StatusPill status={workspaceStatus(w)} />
        {w.temporary && <Tag title="The folder is under a temporary directory">Temporary</Tag>}
      </div>
      <p className={`mt-1 font-mono text-xs ${muted} ${wrap}`}>{w.path}</p>
      {w.sessions.length > 0 && <p className="mt-1 text-sm"><Updated at={w.updated_at} /></p>}
      {parent && (
        <p className="mt-2 text-sm">
          This install is also a repo of <Link to={{ kind: 'workspace', workspace: parent.id }}>{parent.name}</Link>.
        </p>
      )}
      {Object.hasOwn(noInstall, w.availability) && <p className={`mt-3 text-sm ${wrap}`}>{noInstall[w.availability]}</p>}
      <Problems items={w.problems} />

      <Section id="repos" title="Repos">
        {w.repos.length === 0 ? (
          <Empty>No repo is known.</Empty>
        ) : (
          <div className={`overflow-hidden ${card}`}>
            <ul className="-mt-px">
              {w.repos.map((r) => (
                <RepoRow key={r.id} hub={hub} workspace={w} repo={r} details />
              ))}
            </ul>
            <Unrouted workspace={w} />
          </div>
        )}
      </Section>

      <Section id="sessions" title="Sessions">
        {w.sessions.length === 0 ? <Empty>No sessions yet.</Empty> : <SessionTable workspace={w} sessions={w.sessions} label="Sessions" />}
      </Section>

      {w.copies.length > 0 && (
        <Section id="copies" title="Session copies" note="A second session works in its own copy of this workspace, made of git worktrees.">
          <Table label="Session copies" head={['Session', 'Folder', 'Branches']}>
            {w.copies.map((c) => (
              <tr key={c.path} className={row}>
                <th scope="row" className={`${cell} font-normal ${wrap}`}>
                  {c.session === null ? (
                    <span className={muted}>Not known</span>
                  ) : findSession(w, c.session) ? (
                    <Link to={{ kind: 'session', workspace: w.id, session: c.session }}>{c.session}</Link>
                  ) : (
                    c.session
                  )}
                </th>
                <td className={cell}>
                  <span className={`font-mono text-xs ${wrap}`}>{c.path}</span>
                  <Problems items={c.problem === null ? [] : [c.problem]} />
                </td>
                <td className={cell}>
                  <ul className="space-y-1">
                    {c.repos.map((r) => (
                      <li key={r.path} className={wrap}>
                        <span className={muted}>{r.repo === null || r.repo === '.' ? repoName(r.path) : r.repo}:</span>{' '}
                        {r.problem ?? `${r.branch ?? 'no branch'}, ${r.changed_files === 0 ? 'no changes' : r.changed_files === null ? 'changes not known' : plural(r.changed_files, 'changed file')}`}
                      </li>
                    ))}
                  </ul>
                </td>
              </tr>
            ))}
          </Table>
        </Section>
      )}

      {(!Object.hasOwn(noInstall, w.availability) || w.bypasses.length > 0) && (
        <Section id="outside" title="Work outside the pipeline" note="Chats that you freed from the rule that every change of an agent goes through a lane.">
          <Outside workspace={w} />
        </Section>
      )}

      <Section id="usage" title="Usage" note={<>What the agents used here. <Link to={{ kind: 'usage' }}>All workspaces</Link></>}>
        <WorkspaceUsage workspace={w} view={usage} onView={onUsage} />
      </Section>

      <div className="grid grid-cols-1 gap-x-6 lg:grid-cols-2">
        <Section id="skills" title="Skills" note="Listed by where they are placed.">
          <div className={`space-y-3 p-4 text-sm ${card}`}>
            <SkillGroup title="Shared" skills={w.skills.shared} />
            {w.skills.agents.map((a, i) => (
              <SkillGroup key={`${i}:${a.agent}`} title={`Agent ${a.agent}`} skills={a.skills} />
            ))}
            <SkillGroup title="Your own" skills={w.skills.custom} />
          </div>
        </Section>

        <Section id="decisions" title="Gate decisions" note="How often each gate was answered, and how.">
          {w.gate_decisions.per_gate.length === 0 ? (
            <Empty>No gate decisions are recorded yet.</Empty>
          ) : (
            <Table label="Gate decisions" head={['Gate', 'Kind', 'Decisions', 'Answers']} minWidth="24rem">
              {w.gate_decisions.per_gate.map((g, i) => (
                <tr key={`${i}:${g.gate}`} className={row}>
                  <th scope="row" className={`${cell} font-normal ${wrap}`}>{g.gate}</th>
                  <td className={cell}>{g.kind}</td>
                  <td className={`${cell} tabular-nums`}>{g.count}</td>
                  <td className={cell}>
                    {Object.entries(g.answers).map(([answer, n]) => `${answer} ${n}`).join(', ') || <span className={muted}>None</span>}
                  </td>
                </tr>
              ))}
            </Table>
          )}
          {w.gate_decisions.count > 0 && <p className={`mt-2 text-sm ${muted}`}>{plural(w.gate_decisions.count, 'decision')} in total{w.gate_decisions.replaced > 0 && `, and ${plural(w.gate_decisions.replaced, 'older one', 'older ones')} that a later one replaced`}</p>}
        </Section>
      </div>

      <Section id="setup" title="Setup">
        <Facts
          items={[
            ['Host', <Tags items={w.host} empty="Not known" />],
            ['Packs', <Tags items={w.packs} />],
            ['Agents', <Tags items={w.agents} />],
            ['Tracker', w.tracker ?? <NotKnown />],
            ['Dispatch', w.dispatch ?? <span className={muted}>Not set</span>],
            ['Spec Kit', w.spec_kit === null ? <NotKnown /> : specKit(w.spec_kit)],
            ['Constitution', w.constitution ? 'Present' : 'Not set'],
            ['Vision', w.vision ?? <span className={muted}>Not set</span>],
            ['Registered', <><Time at={w.registered_at} unknown="Not known" />{w.source && ` by ${w.source}`}</>],
            ['Workspace id', <span className="font-mono text-xs">{w.id}</span>],
          ]}
        />
      </Section>
    </>
  )
}

function WorkspaceUsage({ workspace: w, view, onView }: { workspace: Workspace; view: UsageView; onView: (next: UsageView) => void }) {
  const { from, to } = rangeOf(view.period, useDataTime())
  const slice = useMemo(() => sliceOf([w], { from, to }), [w, from, to])
  if (!isCollected(w)) {
    if (!w.sessions.some(couldHaveUsage)) return <Empty>No session here has work of an agent yet.</Empty>
    return (
      <>
        <Empty>Not collected. What the agents used here is not known; it is not zero. Collect it with reins usage collect in the folder of the workspace, and for a session with its own copy in that folder.</Empty>
        <Gaps slice={sliceOf([w], { from: null, to })} />
        <LimitsLine workspace={w} />
      </>
    )
  }
  const measure = rankBy(view.rank, slice.total.sum)
  // Without a repo table there is one repo only, so a split by repo says nothing.
  const options: Group[] = w.repos.some((r) => r.id !== '.') ? ['repo', 'agent', 'model'] : ['agent', 'model']
  const group = options.find((g) => g === view.group) ?? options[0]!
  return (
    <>
      <div role="search" aria-label="Filter usage" className="flex flex-wrap items-center gap-x-6 gap-y-3">
        <PeriodChoice value={view.period} onChange={(period) => onView({ ...view, period })} />
        <RankChoice sum={slice.total.sum} value={measure} onChange={(rank) => onView({ ...view, rank })} />
      </div>
      <p role="status" className={`mt-3 mb-2 text-sm ${muted}`}>
        <RangeText slice={slice} />
      </p>
      <Figures slice={slice} />
      <Gaps slice={slice} />
      <LimitsLine workspace={w} />
      {slice.total.sum.calls > 0 && (
        <>
          <div className="mt-5 mb-3">
            <Choice label="By" options={options} names={groupLabel} value={group} onChange={(next) => onView({ ...view, group: next })} />
          </div>
          <Breakdown slice={slice} group={group} measure={measure} />
          <h3 className="mt-5 mb-2 text-sm font-semibold">Most expensive sessions</h3>
          <TopSessions slice={slice} measure={measure} most={5} />
          <EstimateNote />
        </>
      )}
    </>
  )
}

const NotKnown = () => <span className={muted}>Not known</span>

function SkillGroup({ title, skills }: { title: string; skills: string[] }) {
  return (
    <div>
      <h3 className={`mb-1 text-xs ${muted} ${wrap}`}>{title}</h3>
      <Tags items={skills} />
    </div>
  )
}

const hostName: Record<string, string> = { claude: 'Claude Code', copilot: 'GitHub Copilot' }

function Outside({ workspace: w }: { workspace: Workspace }) {
  return (
    <>
      {!w.lane_only && !Object.hasOwn(noInstall, w.availability) && (
        <div className="mb-3 text-sm">
          <p className={muted}>The rule is off here: an agent can change files without a session, and nothing of that is shown. To switch it on, in a terminal:</p>
          <Command command="reins lane-only on" folder={w.path} />
        </div>
      )}
      {w.bypasses.length > 0 ? (
        <Table label="Work outside the pipeline" head={['Chat', 'State', 'Freed', 'Changed files']}>
          {w.bypasses.map((b, i) => (
            <tr key={`${i}:${b.chat}`} className={row}>
              <th scope="row" className={`${cell} font-normal`}>
                <span className="font-mono text-xs">{b.chat}</span>
                <span className={`block ${muted}`}>{b.host === null ? 'Host not known yet' : (hostName[b.host] ?? b.host)}</span>
              </th>
              <td className={cell}>
                <StatusPill status={b.ended === null ? { label: 'Open', tone: 'warning', icon: 'alert', hint: 'This chat may change files without a lane' } : { label: 'Ended', tone: 'neutral', icon: 'check' }} />
              </td>
              <td className={cell}>
                <Time at={b.begun} />
                <span className={`block ${muted}`}>{b.how === 'terminal' ? 'in a terminal' : 'in the chat'}</span>
              </td>
              <td className={cell}><BypassFiles bypass={b} /></td>
            </tr>
          ))}
        </Table>
      ) : (
        w.lane_only && <Empty>No chat was freed.</Empty>
      )}
    </>
  )
}

function BypassFiles({ bypass: b }: { bypass: Bypass }) {
  if (b.files_total === 0) return <span className={muted}>None seen</span>
  return (
    <details>
      <summary className="cursor-pointer">{plural(b.files_total, 'file')}</summary>
      <ul className={`mt-1 space-y-0.5 font-mono text-xs ${wrap}`}>
        {b.files.map((f) => <li key={f}>{f}</li>)}
      </ul>
      {b.files_total > b.files.length && <p className={`mt-1 ${muted}`}>and {b.files_total - b.files.length} more</p>}
    </details>
  )
}
