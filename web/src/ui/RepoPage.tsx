import type { Hub, Repo, Session, Workspace } from '../api/types'
import { isSelfRepo, ownInstall, repoName, sessionsIn, stepsIn, usedBy } from '../lib/hub'
import { rollupStatus, sessionStatus } from '../lib/status'
import { Empty, Facts, Link, PageTitle, Problems, Section, StatusPill, Tag, Tags, Time, card, muted, wrap } from './kit'
import { CurrentList, RepoLinks, SessionTable } from './shared'
import { StepTable } from './StepTable'

export function RepoPage({ hub, workspace: w, repo: r }: { hub: Hub; workspace: Workspace; repo: Repo }) {
  const sessions = sessionsIn(w, r.id)
  const install = ownInstall(hub, w, r)
  const users = usedBy(w, r.id)
  const changes = r.git && (r.git.changed_files === 0 ? 'None' : String(r.git.changed_files))
  return (
    <>
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
        <PageTitle>{repoName(r.id)}</PageTitle>
        <StatusPill status={rollupStatus(r.status)} />
      </div>
      {r.role && <p className={`mt-1 text-sm ${wrap}`}>{r.role}</p>}
      <p className={`mt-1 text-sm ${muted} ${wrap}`}>
        {isSelfRepo(r) ? 'The workspace has no repo table: this is the workspace folder itself.' : <span className="font-mono text-xs">{r.path}</span>}
      </p>
      {r.status === 'unavailable' && <p className="mt-3 text-sm">The folder of this repo is missing.</p>}
      <Problems items={r.problems} />

      <Section id="state" title="State">
        <Facts
          items={[
            ['Branch', r.git ? (r.git.branch ?? 'No branch') : <span className={muted}>Git state not known</span>],
            ['Commit', r.git?.head ? <span className="font-mono text-xs">{r.git.head}</span> : <span className={muted}>Not known</span>],
            ['Changed files', changes ?? <span className={muted}>Not known</span>],
            ['Depends on', r.depends_on.length > 0 ? <RepoLinks workspace={w} ids={r.depends_on} /> : <span className={muted}>Nothing</span>],
            ['Used by', users.length > 0 ? <RepoLinks workspace={w} ids={users.map((u) => u.id)} /> : <span className={muted}>Nothing</span>],
            ['Packs', <Tags items={r.packs} />],
            ['Git state read', <Time at={r.git?.read_at ?? null} unknown="Not read" />],
          ]}
        />
      </Section>

      <Section id="now" title="Running now">
        {r.current.length > 0 ? (
          <div className={`p-4 ${card}`}>
            <CurrentList workspace={w} items={r.current} />
          </div>
        ) : (
          <Empty>Nothing runs here now.</Empty>
        )}
      </Section>

      {!install && r.own_install !== null && (
        <Section id="own-install" title="Its own install">
          <Empty>This repo is also registered as an install of its own ({r.own_install}), which is not in this document.</Empty>
        </Section>
      )}

      {install && (
        <Section
          id="own-install"
          title="Its own install"
          note={
            <>
              This repo is also registered as an install of its own: <Link to={{ kind: 'workspace', workspace: install.id }}>{install.name}</Link>. These
              are the sessions of that install.
            </>
          }
        >
          {install.sessions.length > 0 ? <SessionTable workspace={install} sessions={install.sessions} label="Sessions of its own install" /> : <Empty>That install has no sessions.</Empty>}
        </Section>
      )}

      <Section id="sessions" title="Sessions with steps here" note="A step that names no repo is listed under the workspace only.">
        {sessions.length === 0 ? (
          <Empty>No step was routed to this repo yet.</Empty>
        ) : (
          <div className="space-y-6">
            {sessions.map((s) => (
              <RoutedSession key={s.session} workspace={w} session={s} repo={r.id} />
            ))}
          </div>
        )}
      </Section>
    </>
  )
}

function RoutedSession({ workspace, session, repo }: { workspace: Workspace; session: Session; repo: string }) {
  return (
    <div>
      <h3 className="mb-2 flex flex-wrap items-center gap-x-2 gap-y-1 text-sm font-medium">
        <Link to={{ kind: 'session', workspace: workspace.id, session: session.session }}>{session.session}</Link>
        <StatusPill status={sessionStatus(session)} />
        {session.copy !== null && <Tag title={session.copy}>In its own copy</Tag>}
        <span className={`font-normal ${muted}`}>
          <Time at={session.updated_at} unknown="Time not known" />
        </span>
      </h3>
      <StepTable workspace={workspace} steps={stepsIn(session, repo)} label={`Steps of ${session.session} in this repo`} />
    </div>
  )
}
