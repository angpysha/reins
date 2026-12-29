import { useState } from 'react'
import type { Diagram, Got } from '../lib/answer'
import { diagramWords, openDiagram } from '../lib/command'
import { Command, Plain, Problems, Section, TextButton, Time, card, muted, wrap } from './kit'

// Spec 022 FR-035: the diagrams a human asked for. An agent drew them, so all of it is shown as text: nothing is drawn here, no
// link can be clicked, and nothing of it belongs to the answer.

/** What a request is about: a file of the round or the gate by its number. `lines`: chosen ones. */
export interface AskedAt {
  number: number
  /** `round 4` or `gate approve-plan`. */
  about: string
  lines?: string
}

/** A button that gives the words for the chat. The dashboard starts no agent. `of`: the file, for the ones who hear the page. */
export function AskDiagram({ number, about, lines = '', what, of, label = '', first = false }: AskedAt & { what: string; of: string; label?: string; /** Open at first. */ first?: boolean }) {
  const [open, setOpen] = useState(first)
  const words = diagramWords(number, lines, about, what)
  if (words === null) return null
  return (
    <>
      <span className="text-xs">
        <TextButton label={`Ask for a diagram${label && ` of ${label}`}: ${of}`} expanded={open} onClick={() => setOpen(!open)}>Ask for a diagram{label && ` of ${label}`}</TextButton>
      </span>
      {open && (
        <div className="basis-full space-y-1 text-sm">
          <Command command={words} what="words" />
          <p className={`text-xs ${muted}`}>
            Paste these words into the chat of the session and say there what you want to see. They are no answer.
            {about.startsWith('gate ') ? ' Do it before you answer this gate: a message after your answer in the chat withdraws it.' : ' Such a message also withdraws an answer you typed in the chat before it that is not stored yet. Your draft here stays.'}
          </p>
        </div>
      )}
    </>
  )
}

export function DiagramList({ got, session, folder, open = false }: { got: Got<{ diagrams: Diagram[] }> | null; session: string; folder: string; /** The sources are open at first. */ open?: boolean }) {
  if (got === null) return null
  if (!got.ok) return <Problems title="The diagrams cannot be listed" items={[<Plain text={got.why} />]} />
  const { diagrams } = got.value
  if (diagrams.length === 0) return null
  return (
    <Section id="diagrams" title={`Diagrams (${diagrams.length})`} note="An agent drew these. They are no part of what you approve, and nobody checked them: compare each part with the line that stands beside it. No warning is no promise that a file is harmless. Its source on this page is always safe to read.">
      <ul className="space-y-3">{diagrams.map((d) => <Item key={d.number} diagram={d} session={session} folder={folder} first={open} />)}</ul>
    </Section>
  )
}

function Item({ diagram: d, session, folder, first }: { diagram: Diagram; session: string; folder: string; first: boolean }) {
  const [shown, setShown] = useState(first)
  const command = openDiagram(session, d.file)
  return (
    <li className={`min-w-0 space-y-3 p-4 text-sm ${card} ${wrap}`}>
      <div>
        <h3 className="font-medium">{d.number > 0 ? `${d.number}. ` : ''}<Plain text={d.request || d.file || 'Other files in the folder'} /></h3>
        <p className={`text-xs ${muted}`}><Plain text={d.about} />{d.at !== '' && <>{d.about && ', '}asked for <Time at={d.at} /></>}</p>
      </div>
      <ul className="space-y-1 font-medium">{d.says.map((s) => <li key={s}><Plain text={s} /></li>)}</ul>
      {d.warning !== '' && <div><Problems title="Before you open it" items={[<Plain text={d.warning} />]} /></div>}
      {d.faults.length > 0 && <div><Problems title="Not in its form" items={d.faults.map((f) => <Plain text={f} />)} /></div>}
      {d.parts.length > 0 && (
        <ul aria-label="Parts of the diagram, and the code at their place" className="divide-y divide-zinc-200 border-y border-zinc-200 dark:divide-zinc-800 dark:border-zinc-800">
          {d.parts.map((p, i) => (
            <li key={i} className="grid gap-x-4 gap-y-1 py-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
              <span>
                {!p.exists && <strong className="mr-1 font-semibold text-rose-700 dark:text-rose-300">Not there:</strong>}
                <Plain text={p.name} />
              </span>
              <span className="min-w-0">
                <span className={`block font-mono text-xs ${muted}`}><Plain text={p.place} /></span>
                {p.why ? <span className={`text-xs ${muted}`}><Plain text={p.why} /></span> : <code className="font-mono text-xs"><Plain text={p.line} /></code>}
              </span>
            </li>
          ))}
        </ul>
      )}
      {d.left_out.length > 0 && <p>Left out: <Plain text={d.left_out.join('; ')} /></p>}
      {d.source !== '' && (
        <div className="space-y-2">
          <TextButton label={`${shown ? 'Hide' : 'Show'} the source of diagram ${d.number}`} expanded={shown} onClick={() => setShown(!shown)}>{shown ? 'Hide the source' : 'Show the source'}</TextButton>
          {shown && (
            <pre tabIndex={0} aria-label={`Source of diagram ${d.number}`} className={`max-h-96 overflow-auto rounded-md bg-zinc-100 p-3 font-mono text-xs whitespace-pre-wrap dark:bg-zinc-800 ${wrap}`}>
              {d.source.replace(/\r\n/g, '\n').split('\n').map((l, i) => <span key={i}>{i > 0 && '\n'}<Plain text={l} /></span>)}
            </pre>
          )}
        </div>
      )}
      {command && (
        <div className="space-y-1">
          <p className={`text-xs ${muted}`}>To see it drawn, open it in VS Code 1.121 or later, or with an extension for Mermaid:</p>
          <Command command={command} folder={folder} />
        </div>
      )}
    </li>
  )
}
