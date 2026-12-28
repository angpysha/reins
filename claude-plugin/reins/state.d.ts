// What the plugin keeps in a session. Claude Code reads this file alone, so it may import nothing.

export type Item = { id: string; text: string }
export type Session = { title: string; lines: string[] }
/** `isPartly`: something could not be read, so it may be that more waits. */
export type Panel = { row: string; title: string; session: Session | null; waiting: number; items: Item[]; more: number; notes: string[]; isPartly: boolean }

/** What the last question to reins gave. */
export type Seen =
  /** Asked, and no answer yet. */
  | { kind: 'asking' }
  | { kind: 'panel'; panel: Panel }
  /** The folder of the chat is in no workspace. */
  | { kind: 'outside' }
  /** A reins that is newer than this plugin. */
  | { kind: 'newer' }
  /** No answer that could be read, with what reins said instead, if anything. */
  | { kind: 'silent'; said: string }

declare module 'claude-code' {
  interface PluginState {
    reins: { seen: Shaped<Seen>; trouble: string }
  }
}
