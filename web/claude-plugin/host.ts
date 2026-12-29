// A stand-in for Claude Code around the plugin in ../../claude-plugin/reins, for these tests only: what `claude-code` gives a hooks
// module at run time (`atom`, `read`, `update`, `h`), and a `$` that knows the few calls the plugin may make and throws at every other.
// How the real one behaves is known from its docs and types only; its own tests lie in ../../claude-plugin/reins/tests.

import { vi } from 'vitest'

type Values = Map<string, unknown>
type Atom = { key: string; initial: unknown }
type Holder = { [values]: Values }
// shared by the copies of this file that a test makes
const values = Symbol.for('reins test values')

export const atom = (ref: { plugin: string; key: string }, initial: unknown): Atom => ({ key: `${ref.plugin}.${ref.key}`, initial })
export const read = async ($: Holder, a: Atom): Promise<unknown> => ($[values].has(a.key) ? $[values].get(a.key) : a.initial)
export const update = async ($: Holder, a: Atom, fn: (before: unknown) => unknown): Promise<void> => {
  $[values].set(a.key, fn(await read($, a)))
}

export type Node = { type: string; props: Record<string, unknown>; children: (Node | string)[] }
type Hook = ($: unknown, e: unknown, next: (e: unknown) => Promise<unknown>) => unknown
type Ran = { exitCode: number; stdout: string; stderr: string; isStdoutTruncated: boolean }

export const ran = (stdout: string, exitCode = 0, stderr = ''): Ran => ({ exitCode, stdout, stderr, isStdoutTruncated: false })

const h = (type: string, props: Record<string, unknown> | null, ...children: unknown[]): Node => ({
  type,
  props: props ?? {},
  children: (children.flat(9) as (Node | string | number | false | null | undefined)[]).filter(c => c !== false && c != null).map(c => (typeof c === 'number' ? String(c) : c)) as Node['children'],
})

// not an import: tsc would follow it, and the module has other types than this page
const file = '../../claude-plugin/reins/hooks/register.tsx'
const load = import.meta.glob('../../claude-plugin/reins/hooks/register.tsx')

/** Everything that settles without a timer has settled. */
export const settled = async (): Promise<void> => {
  for (let i = 0; i < 50; i++) await Promise.resolve()
}

export const texts = (node: Node | string): string[] =>
  typeof node === 'string' ? [] : node.type === 'Text' ? [node.children.map(c => (typeof c === 'string' ? c : texts(c).join(''))).join('')] : node.children.flatMap(texts)
export const buttons = (node: Node | string): Node[] => (typeof node === 'string' ? [] : node.type === 'Button' ? [node] : node.children.flatMap(buttons))

const strict = <T extends object>(name: string, known: T): T =>
  new Proxy(known, {
    get: (target, key) => {
      if (key in target) return Reflect.get(target, key)
      if (typeof key === 'symbol' || key === 'then') return undefined
      throw new Error(`the plugin used ${name}.${key}`)
    },
  })

export async function host(answer: (argv: string[]) => Ran | Promise<Ran>, surfaces: string[] = ['terminal']) {
  Object.assign(globalThis, { h })
  const hooks: { event: string; matcher: Record<string, unknown>; hook: Hook }[] = []
  const calls: { argv: string[]; timeoutMs?: number }[] = []
  const timers: { ms: number; fn: () => unknown }[] = []
  const opened: { id: string; title?: string }[] = []
  const commands: string[] = []
  const at = { chat: 'chat-1', surfaces, answer }
  const $ = strict('$', {
    [values]: new Map<string, unknown>(),
    session: strict('$.session', { id: async () => at.chat, surfaces: async () => at.surfaces }),
    process: strict('$.process', {
      run: async (argv: string[], init?: { timeoutMs?: number }) => {
        calls.push({ argv, timeoutMs: init?.timeoutMs })
        return at.answer(argv)
      },
    }),
    clock: strict('$.clock', { every: (ms: number, fn: () => unknown) => (timers.push({ ms, fn }), { cancel: () => {} }) }),
    command: strict('$.command', { register: async (spec: { name: string }) => void commands.push(spec.name) }),
    ui: strict('$.ui', {
      open: async (pane: { id: string; title?: string }) => (opened.push(pane), { isPlaced: true }),
      resolve: () => ({ Box: 'Box', Text: 'Text', Button: 'Button' }),
    }),
  })
  vi.resetModules()
  const module = (await load[file]!()) as { register: (on: unknown) => void }
  module.register((event: string, matcher: Record<string, unknown> | Hook, hook?: Hook) => {
    hooks.push(typeof matcher === 'function' ? { event, matcher: {}, hook: matcher } : { event, matcher, hook: hook! })
  })
  const raise = async (event: string, e: Record<string, unknown> = {}, below: unknown = `below ${event}`): Promise<unknown> => {
    const fits = hooks.filter(x => x.event === event && Object.entries(x.matcher).every(([k, v]) => e[k] === v))
    const from = async (i: number): Promise<unknown> => (i < fits.length ? fits[i]!.hook($, e, () => from(i + 1)) : below)
    const result = await from(0)
    await settled()
    return result
  }
  const press = async (node: Node): Promise<void> => {
    await (node.props.onPress as (e: unknown) => unknown)({ surface: at.surfaces[0] })
    await settled()
  }
  const tick = async (): Promise<void> => {
    for (const t of timers) await t.fn()
    await settled()
  }
  return {
    at, calls, timers, opened, commands, raise, press, tick,
    events: hooks.map(x => x.event),
    start: () => raise('session.start', { cwd: '/w', surface: null, isInteractive: false }),
    /** The row above the prompt; undefined: the plugin passed. */
    band: async (props: Record<string, unknown> = {}) => {
      const drawn = await raise('ui.render', { component: 'AbovePrompt', props: { hasSurvey: false, bodyColumns: 120, view: {}, ...props } }, 'passed')
      return drawn === 'passed' ? undefined : (drawn as Node)
    },
    pane: async (placement = 'dock') => (await raise('ui.render', { component: 'Pane', requestId: 'reins', props: { placement, bodyColumns: 60, view: {} } })) as Node,
  }
}
