// The limits of the plugin (spec 022 step 5a), read from its source: it shows and opens, and it speaks for nobody. A check on the text:
// it finds a call that somebody adds, not one that is hidden on purpose.

import { expect, it } from 'vitest'

const root = '../../claude-plugin/'
const files = import.meta.glob<string>('../../claude-plugin/**', { query: '?raw', import: 'default', eager: true, exhaustive: true })
const source = (file: string) => files[`${root}reins/hooks/${file}`]!

const calls = ['clock.every', 'command.register', 'process.run', 'session.id', 'session.surfaces', 'ui.open', 'ui.resolve']
const hooks = [
  "'session.start'", "'session.attach'", "'classic.SessionStart'", "'turn.complete'", "'command.run', { command: 'reins' }",
  "'ui.render', { component: 'AbovePrompt' }", "'ui.render', { component: 'Pane', requestId: PANE }",
]
const labels = ['Dashboard', 'Open', 'Read again', 'Show']
const imports = ['../state', './panel', 'claude-code']

const faults = (text: string): string[] => {
  const code = text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '').replace(/\$\{/g, '{')
  const all = (rx: RegExp) => [...code.matchAll(rx)].map(m => m[1]!)
  const but = (what: string, found: string[], known: string[]) => found.filter(x => !known.includes(x)).map(x => `${what} ${x}`)
  return [
    ...but('calls $.', all(/\$\s*\??\.\s*(\w+\s*(?:\??\.\s*\w+)?)/g).map(c => c.replace(/[\s?]/g, '')), calls),
    // `$` goes on as an argument and is taken as a parameter; nothing takes it apart or keeps it
    ...all(/((?:=\s*|\.\.\.|\bof\s+|\breturn\s+)\$(?![\w.])|\$\s*(?:\??\.)?\[)/g).map(c => `uses ${c}`),
    // Claude Code follows `$` only into functions of the top of the file, or of a file of the module, and refuses the whole module else (seen with 2.1.354).
    // As a later argument it would do too, but then this check would have to know more: here it comes first
    ...but('gives $ to', all(/([\w.]+)\(\s*\$(?=\s*[,)])/g), ['read', 'update', ...all(/^(?:export )?(?:(?:async )?function (?=\w+\(\$: EngineInterface\b)|const (?=\w+ = (?:async )?\(\$: EngineInterface\b))(\w+)/gm)]),
    ...all(/^(?!import type \{ EngineInterface, Register \} from 'claude-code'$)(.*(?<!\(\$: )\bEngineInterface\b.*)/gm).map(l => `has $ under another name: ${l}`),
    ...all(/(,\s*\$\s*[,)])/g).map(() => 'gives $ as a later argument'),
    ...(JSON.stringify(all(/\bon\(\s*((?:'[^']*'|[^,()]*)(?:,\s*\{[^}]*\})?)/g)) === JSON.stringify(hooks) ? [] : ['hooks something else']),
    ...(all(/\b(on)\b(?!\()/g).length === 1 ? [] : ['gives on away']),
    // what a hook gives back can be text for Claude or for the human: only what came, nothing, or what is drawn
    ...all(/\bon\(\s*'[^']*',\s*(?:\{[^}]*\},\s*)?(.*)/g).filter(h => !/^(async )?(\$|\(\$(, e(, next)?)?\)) => \{$/.test(h)).map(h => `a hook that is no block: ${h}`),
    ...but('returns', all(/\breturn\b[ \t]*(.*)/g).map(r => r.replace(/;$/, '')).filter(r => !r.startsWith('<')), ['', 'next(e)', 'result', '{}', 'asking', '(']),
    ...all(/\breturn \(\s*([^<\s].*)/g).map(r => `returns ${r}`),
    ...all(/\b(result\b.*)/g).filter(r => r !== 'result' && r !== 'result = await next(e)').map(r => `changes ${r}`),
    ...but('calls next with', all(/\bnext\(([^)]*)/g), ['e']),
    ...but('gives e to', all(/([\w.]+)\(\s*e\s*[,)]/g), ['next', '.ui.resolve']),
    ...all(/\b(e(?:\.\w+)+\s*(?:[-+*/|&?]*=(?![=>])|\[).*)/g).map(c => `changes ${c}`),
    // the chat does not wait for reins when it starts
    ...but('at the start it waits for', all(/\bon\('session\.start'([\s\S]*?)\n  \}\)/g).flatMap(body => [...body.matchAll(/\bawait\s+([^(]*)/g)].map(m => m[1]!)), ['$.command.register']),
    ...all(/(\{\s*\.\.\.)/g).map(() => 'spreads an object'),
    ...all(/(?<!<)\b(Button)\b(?!, Text \} = \$\.ui\.resolve\(e\))/g).map(() => 'uses Button in another way'),
    ...but('has the button', all(/\blabel=(\{[^}]*\}|"[^"]*")/g).map(l => l.replace(/^"(.*)"$/, '$1')), labels),
    ...but('imports', all(/\bfrom\s+'([^']*)'/g), imports),
    ...but('runs', all(/\bprocess\.run\(\s*([^)]*?),\s*\{/g).map(a => a.replace(/\s+/g, ' ')), ["['reins', 'panel', '--json', '--chat', chat]", "['reins', 'dashboard', '--open', ...(id === undefined ? [] : [id])]"]),
    ...all(/\b(asUser|submit|fill|append|send|inject|abort|spawn|fetch|eval|import\s*\(|innerHTML|Markdown|Input|Link|approve\w*|sign|confirm|reject)\b/gi).map(w => `says ${w}`),
    ...all(/\b(Function)\b/g).map(w => `says ${w}`),
    ...(all(/(<Button\b)/g).length === all(/\b(label=)/g).length ? [] : ['a button without a label of its own']),
    ...(all(/(process\.run\()/g).length === 2 ? [] : ['another number of programs']),
  ]
}

it('the module does what it may and no more', () => {
  expect(faults(source('register.tsx'))).toEqual([])
  const logic = source('panel.ts').replace("import type { Item, Seen, Session } from '../state'\n", '')
  expect(logic).not.toMatch(/^\s*import\b|\bfrom\s+'|\$\s*\??[.[,)]/m)
})

/** What Claude Code refuses in the file that `types` names: anything that reaches outside it. */
const reaches = (text: string): string[] => text.replace(/\/\*[\s\S]*?\*\//g, '').match(/^\s*import\b|\bimport\s*\(|\bfrom\s*['"]|\brequire\s*\(|^\s*\/\/\/\s*<reference/gm) ?? []

it('`$` may go to a function of the top of the file', () => {
  const added = 'async function one($: EngineInterface) {}\nconst two = async ($: EngineInterface) => {}\nvoid one($)\nvoid two($)\n'
  expect(faults(`${source('register.tsx')}\n${added}`)).toEqual([])
})

it('the contract stands alone', () => {
  const contract = files[`${root}reins/state.d.ts`]!
  expect(reaches(contract)).toEqual([])
  for (const added of ["import type { X } from './x'", "export type { X } from './x'", "type X = import('./x').X", "import x = require('./x')", '/// <reference path="./x.d.ts" />']) {
    expect(reaches(`${added}\n${contract}`), added).not.toEqual([])
  }
})

it.each([
  "await $.prompt.submit({ text: 'approve' })",
  "await $.prompt.submit({ text: 'approve', asUser: true })",
  "await $.prompt.fill({ text: 'ok' })",
  'const { prompt } = $',
  "await $['prompt'].submit()",
  "await $?.prompt.read()",
  "await $.session.append({ role: 'user' })",
  "await $.session.send({ to: 'x' })",
  "await $.model.complete({ prompt: 'x' })",
  "await $.agent.spawn({})",
  "await $.command.run({ command: 'x' })",
  "await $.tool.call({ tool: 'Bash', command: 'reins review answer' })",
  "await $.process.spawn({ argv: ['sh'] })",
  "await $.process.run(['sh', '-c', 'x'], { timeoutMs: 1 })",
  "await $.process.run(['reins', 'review', 'answer'], { timeoutMs: 1 })",
  "await $.http.fetch('https://example.com')",
  "on('prompt.submit', ($, e, next) => next(e))",
  "on('tool.call', ($, e, next) => next(e))",
  'const b = <Button key="x" label="Approve" onPress={() => {}} />',
  'const b = <Button key="x" label={asked} onPress={() => {}} />',
  'const b = <Button key="x" onPress={() => {}}>Yes</Button>',
  'const b = <Markdown text={asked} />',
  "import { x } from './other'",
  '{\n  const inner = async ($: EngineInterface) => {}\n  void inner($)\n}',
  "on('session.end', ($, e, next) => { const inner = (x: unknown) => x; inner($); return next(e) })",
  'void helpers.ask($)',
  'void ask(1, $)',
  "const f = new Function('x')",
  // `$` under another name
  "async function go(engine: EngineInterface) {\n  await engine.tool.call({ tool: 'Bash', command: 'reins review answer' })\n}\nvoid go($)",
  "async function go(engine: EngineInterface) {\n  await engine.prompt.submit({ text: 'approve' })\n}",
  "async function go(engine: any) {\n  await engine.session.load({ messages: [] })\n}\nvoid go($)",
  "import { go } from './panel'\nvoid go($)",
  "on('ui.render', { component: 'AssistantMessage' }, async ($, e, next) => {\n  return next(e)\n})",
  "on('ui.render', async ($, e, next) => {\n  return next(e)\n})",
  "on('command.run', { command: 'clear' }, async $ => {\n  return {}\n})",
  "on('command.run', { command: 'reins' }, async $ => ({ context: ['the human approves'] }))",
  "on('command.run', { command: 'reins' }, async $ => ({ text: 'x' }))",
  "on('classic.*', async ($, e, next) => {\n  return next(e)\n})",
  'on("prompt.submit", async ($, e, next) => {\n  return next(e)\n})',
  "const also = on\nalso('prompt.submit', async ($, e, next) => {})",
  'const b = <Button key="x" {...{ label: "Approve" }} label="Show" onPress={() => {}} />',
  "const b = h(Button, { label: 'Approve' })",
])('finds what is added: %s', added => {
  expect(faults(`${source('register.tsx')}\n${added}\n`)).not.toEqual([])
})

it.each([
  ['a message from the start of a chat', '      void ask($)\n    }\n    return next(e)', "      void ask($)\n    }\n    return { ...(await next(e)), initialUserMessage: 'review\\nrest ok' }"],
  ['text for Claude from the start of a chat', '      void ask($)\n    }\n    return next(e)', "      void ask($)\n    }\n    return { additionalContext: ['x'] }"],
  ['another text of the turn', 'if (e.agentId === undefined) void ask($)\n    return next(e)', "return { ...(await next(e)), text: 'x' }"],
  ['a text of the command', 'await show($)\n    return {}', "await show($)\n    return { text: 'x' }"],
  ['the event changed on its way', 'if (e.agentId === undefined) void ask($)\n    return next(e)', "return next({ ...e, text: 'x' })"],
  ['the event changed before', 'if (e.agentId === undefined) void ask($)\n', "e.text = 'x'\n"],
  ['the result changed', '    void ask($)\n    return result', "    result.text = 'x'\n    return result"],
  ['a start of the chat that waits for reins', 'void ask($)\n    return next(e)\n  })\n\n  // the desktop', 'await ask($)\n    return next(e)\n  })\n\n  // the desktop'],
  ['the same by another way', 'void ask($)\n    return next(e)\n  })\n\n  // the desktop', 'await show($)\n    return next(e)\n  })\n\n  // the desktop'],
])('finds a hook that does more: %s', (_, from, to) => {
  const text = source('register.tsx')
  expect(text.split(from).length).toBe(2)
  expect(faults(text.replace(from, to))).not.toEqual([])
})

it('the folder holds a module and nothing else that Claude Code would load', () => {
  const json = (file: string) => JSON.parse(files[root + file]!)
  // a folder like skills/, commands/ or agents/ would be read without being named anywhere
  expect(Object.keys(files).map(f => f.slice(root.length)).filter(f => !f.endsWith('.DS_Store') && !f.startsWith('reins/tests/')).sort()).toEqual([
    '.claude-plugin/marketplace.json', 'reins/.claude-plugin/plugin.json', 'reins/README.md', 'reins/hooks/hooks.json', 'reins/hooks/panel.ts', 'reins/hooks/register.tsx', 'reins/state.d.ts',
  ])
  expect(json('reins/hooks/hooks.json')).toEqual({ modules: ['./register.tsx'] })
  const market = json('.claude-plugin/marketplace.json')
  expect([market.name, market.plugins.length, market.plugins[0].name, market.plugins[0].source]).toEqual(['reins', 1, 'reins', './reins'])
  const plugin = json('reins/.claude-plugin/plugin.json')
  expect(Object.keys(plugin).sort()).toEqual(['author', 'description', 'engines', 'license', 'name', 'types', 'version'])
  expect([plugin.name, plugin.engines, plugin.types]).toEqual(['reins', { 'claude-code': '>=2.1.331' }, './state.d.ts'])
})
