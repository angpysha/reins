// The commands the page offers to copy. Session names and step keys come from folder and file names, so a command
// is only offered when it is safe to paste into a shell as it stands.

const PLAIN = /^[A-Za-z0-9_][A-Za-z0-9_.-]*$/

function command(parts: string[], args: string[]): string | null {
  return args.every((a) => PLAIN.test(a)) ? parts.join(' ') : null
}

/** Continues a session after its gate was answered. Null when the name cannot be pasted safely. */
export const stepNext = (session: string) => command(['reins', 'step', 'next', session], [session])

/** Gives a failed step a new first attempt (human only). */
export const stepRetry = (session: string, key: string) => command(['reins', 'step', 'next', session, '--retry', key], [session, key])

/** Lists the files of the open review round; it answers nothing. */
export const reviewParts = (session: string) => command(['reins', 'review', 'parts', session], [session])

/** Opens a review round, so that there is something to answer; the agent runs it. */
export const reviewOpen = (session: string) => command(['reins', 'review', 'open', session], [session])

/** Allows one more round with changes (human only). */
export const reviewMore = (session: string) => command(['reins', 'review', 'more', session], [session])

/** The same answer in a terminal, signed with an SSH key; the text of a review comes after it (human only). */
export const signReview = (session: string, round: number) => command(['reins', 'review', 'answer', session, '--round', `${round}`, '-', '--sign'], [session])
export const signGate = (session: string, gate: string, verdict: string) => command(['reins', 'step', 'done', session, gate, '--verdict', verdict, '--sign'], [session, gate, verdict])

/** Opens a diagram in VS Code. The name of the file comes from an agent. */
export const openDiagram = (session: string, file: string) => (/^[1-9][0-9]*-[a-z0-9-]+\.md$/.test(file) ? command(['code', `_code_agent/${session}/diagrams/${file}`], [session]) : null)

/**
 * The words for the chat that ask for a diagram. They never begin with `review`: that would be an answer. Null when the round or the
 * gate has no plain name.
 */
export const diagramWords = (number: number, lines: string, about: string, what: string) =>
  /^(round|gate) [A-Za-z0-9_][A-Za-z0-9_.-]*$/.test(about) ? `show ${number}${lines && `:${lines}`} of ${about} as a diagram: ${what}` : null

/** Puts an item of the queue off. It hides nothing. */
export const queueLater = (id: string) => command(['reins', 'queue', 'later', id], [id])

/** Shows the runs of a session. */
export const showRuns = (session: string) => command(['reins', 'runs', session], [session])

/** The keys that sign the human's answers (human only, in a terminal). */
export const keyAddPasskey = 'reins key add passkey'
export const keyReset = 'reins key reset'

/** Reads the logs of the host again and writes what the session used. */
export const usageCollect = (session: string) => command(['reins', 'usage', 'collect', session], [session])
