// The change of one file, as git writes it, cut into lines with their numbers. Its text comes from a repository: it is only
// ever shown as text.

export interface DiffRow {
  /** `\` is a note of git, not a line of the file. */
  sign: ' ' | '+' | '-' | '\\'
  old: number | null
  /** The line in the file as it is now; only such a line can have a comment. */
  now: number | null
  text: string
}

export interface Hunk {
  title: string
  rows: DiffRow[]
}

/** `facts`: what the head of the patch says beside the lines, in words. */
export function readPatch(patch: string): { hunks: Hunk[]; facts: string[] } {
  const lines = patch.split('\n')
  if (lines.at(-1) === '') lines.pop()
  const hunks: Hunk[] = []
  const facts: string[] = []
  const head: string[] = []
  let old = 0
  let now = 0
  let open: Hunk | null = null
  for (const line of lines) {
    // a file that became another kind of thing has a second piece
    if (line.startsWith('diff --git ')) {
      open = null
      continue
    }
    const at = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@ ?(.*)$/s.exec(line)
    if (at) {
      old = Number(at[1])
      now = Number(at[2])
      open = { title: at[3]!, rows: [] }
      hunks.push(open)
      continue
    }
    const rows = open?.rows
    if (!rows) {
      head.push(line)
      continue
    }
    const text = line.slice(1)
    if (line[0] === '+') rows.push({ sign: '+', old: null, now: now++, text })
    else if (line[0] === '-') rows.push({ sign: '-', old: old++, now: null, text })
    else if (line[0] === '\\') rows.push({ sign: '\\', old: null, now: null, text: text.trim() })
    else rows.push({ sign: ' ', old: old++, now: now++, text })
  }
  const after = (start: string) => head.find((l) => l.startsWith(start))?.slice(start.length)
  const [made, deleted] = [after('new file mode '), after('deleted file mode ')]
  if (made !== undefined && deleted !== undefined) facts.push(`The file was replaced by another kind of file (mode ${deleted}, now ${made}).`)
  else if (made !== undefined) facts.push('A new file.')
  else if (deleted !== undefined) facts.push('The file was deleted.')
  if (after('old mode ') !== undefined) facts.push(`Its mode changed from ${after('old mode ')} to ${after('new mode ')}.`)
  if (hunks.length === 0) facts.push('It is empty, or only its mode changed.')
  // The line ends of Windows say something only where they are not the same in all lines.
  const all = hunks.flatMap((h) => h.rows).filter((r) => r.sign !== '\\')
  if (all.length > 0 && all.every((r) => r.text.endsWith('\r'))) for (const r of all) r.text = r.text.slice(0, -1)
  return { hunks, facts }
}

// The same signs as `Proof.visible`, which writes the signed text (hidden-signs.json holds the two together). An emoji made of
// more than one sign shows the number of its joiner: rather too much than something hidden.
const HIDDEN = /[\p{C}\p{Z}\p{Default_Ignorable_Code_Point}\u2800]/u

/** Text cut where a sign cannot be seen: such a sign is shown by its number, or it could hide or turn what stands there. */
export function pieces(text: string): { text: string; hidden: boolean }[] {
  const out: { text: string; hidden: boolean }[] = []
  for (const c of text) {
    if (c !== ' ' && c !== '\t' && HIDDEN.test(c)) {
      out.push({ text: `U+${c.codePointAt(0)!.toString(16).toUpperCase().padStart(4, '0')}`, hidden: true })
      continue
    }
    const last = out.at(-1)
    if (last && !last.hidden) last.text += c
    else out.push({ text: c, hidden: false })
  }
  return out
}
