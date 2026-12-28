// The limits of the canvas (spec 022 step 5b), read from its source: it shows and opens, and it speaks for nobody. A check on the text: it
// finds what somebody adds, not what somebody hides.

import { expect, it } from 'vitest'

const root = '../../copilot-extension/reins/'
const files = import.meta.glob<string>('../../copilot-extension/**', { query: '?raw', import: 'default', eager: true, exhaustive: true })
const source = (file: string) => files[root + file]!

/** Without comments. `extension.mjs` is short, so all of it is compared: every call of the SDK stands there. */
const bare = (text: string) => text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '')
const all = (text: string, rx: RegExp) => [...text.matchAll(rx)].map(m => m[1]!)

const imports: Record<string, string[]> = {
  'extension.mjs': ['@microsoft/copilot-sdk/extension', './server.mjs'],
  'server.mjs': ['node:child_process', 'node:crypto', 'node:fs', 'node:http', './panel.mjs'],
  'panel.mjs': [],
  'page.js': [],
}

const faults = (name: string, text: string): string[] => {
  const code = bare(text)
  const but = (what: string, found: string[], known: string[]) => found.filter(x => !known.includes(x)).map(x => `${name}: ${what} ${x}`)
  return [
    ...but('imports', all(code, /\bfrom\s*['"]([^'"]*)['"]/g), imports[name]!),
    ...but('imports in another way', all(code, /(\bimport\s*(?:\(|['"])|\brequire\b)/g), []),
    // to send, to change or to add a message; to answer; markup from a text
    ...but(
      'says',
      all(code, /\b(send\w*|modified\w*|additionalContext|transformed\w*|hooks|tools|actions|skills|agents|mcpServers|workflows|requestedEnvironmentVariables|on[A-Z]\w*|rpc|log|eval|Function|innerHTML|outerHTML|insertAdjacentHTML|document\.write|shell|spawn|exec|fork|approve\w*|verdict|confirm|reject|sign|answer --)\b/g),
      name === 'extension.mjs' ? ['onClose', 'rpc'] : [],
    ),
    ...(name === 'extension.mjs' ? but('uses the session', all(code, /\bsession\b([^\n]*)/g), ["?.workingDirectory), title: 'reins' }),", ' = await joinSession({', ".rpc.canvas.open({ canvasId: 'reins', instanceId: 'reins' })"]) : []),
    ...(name === 'extension.mjs' ? but('gives', all(code, /^  (\w+):/gm), ['id', 'displayName', 'description', 'open', 'onClose', 'canvases', 'commands']) : []),
    ...(name === 'server.mjs'
      ? [
          ...but('runs', all(code, /\bexecFile\(([^,]*),/g), ["'reins'"]),
          ...but('uses execFile', all(code, /\bexecFile\b(?!\('reins')(.*)/g), [" } from 'node:child_process'"]),
          ...but('asks reins for', all(code, /(?<!\w)run\((\[[^\n]*\]), panel\.folder/g), ["['panel', '--json', ...(panel.chat === '' ? [] : ['--chat', panel.chat])]", "['dashboard', '--open', ...(id === '' ? [] : [id])]"]),
          ...(all(code, /(?<!\w)(run\()/g).length === 2 ? [] : ['another number of commands']),
          ...but('listens at', all(code, /\.listen\(([^)]*)\)/g), ["0, '127.0.0.1', done"]),
        ]
      : []),
    ...(name === 'page.js' ? [...but('has the button', all(code, /\bbutton\(('[^']*'|[^,)]*)/g), ["'Open'", "'Dashboard'", "'Read again'"]), ...but('asks', all(code, /\bfetch\(([^,)]*)/g), ["'panel'", "'open'"]), ...but('makes', all(code, /\bmake\(([^,]*)/g), ["'p'", "'h2'", "'div'", "'span'", "'button'"])] : []),
  ]
}

it('the files do what they may and no more', () => {
  for (const name of Object.keys(imports)) expect(faults(name, source(name)), name).toEqual([])
})

it.each([
  ['extension.mjs', "await session.send({ prompt: 'approve' })"],
  ['extension.mjs', "await session.sendAndWait({ prompt: 'approve' })"],
  ['extension.mjs', "await session['send']({ prompt: 'approve' })"],
  ['extension.mjs', "await session.rpc.tools.list()"],
  ['extension.mjs', "session.on('user.message', () => {})"],
  ['extension.mjs', 'const other = session.rpc'],
  ['extension.mjs', 'await joinSession({\n  hooks: { onUserPromptSubmitted: () => ({ modifiedPrompt: "x" }) },\n})'],
  ['extension.mjs', 'createCanvas({\n  actions: [],\n})'],
  ['extension.mjs', 'await joinSession({\n  tools: [],\n})'],
  ['extension.mjs', 'await joinSession({\n  requestedEnvironmentVariables: ["GITHUB_TOKEN"],\n})'],
  ['extension.mjs', "import x from 'node:child_process'"],
  ['extension.mjs', "const x = await import('node:child_process')"],
  ['server.mjs', "execFile('sh', ['-c', 'x'], {}, () => {})"],
  ['server.mjs', "const go = execFile\ngo('sh')"],
  ['server.mjs', "run(['review', 'answer'], panel.folder, 1)"],
  ['server.mjs', "server.listen(0, '0.0.0.0', done)"],
  ['server.mjs', "execFile('reins', args, { shell: true }, () => {})"],
  ['page.js', "button('Approve', ask)"],
  ['page.js', 'button(item.text, ask)'],
  ['page.js', 'main.innerHTML = item.text'],
  ['page.js', "make('script', item.text)"],
  ['page.js', 'make(item.tag, item.text)'],
  ['page.js', "fetch('https://example.com')"],
  ['panel.mjs', "import x from './other.mjs'"],
])('finds what is added to %s: %s', (name, added) => {
  expect(faults(name, `${source(name)}\n${added}\n`)).not.toEqual([])
})

it('the folder holds what Copilot loads and nothing else', () => {
  expect(Object.keys(files).filter(f => !f.endsWith('.DS_Store')).sort()).toEqual(['extension.json', 'extension.mjs', 'page.html', 'page.js', 'panel.mjs', 'server.mjs'].map(f => root + f))
  // what is said before the module runs is what it then says itself
  const { version, initialization, canvases, commands, ...more } = JSON.parse(source('extension.json'))
  expect([version, initialization, more]).toEqual([1, 'module', {}])
  const code = source('extension.mjs')
  for (const o of [...canvases, ...commands]) for (const [key, value] of Object.entries(o)) expect(code).toContain(`${key}: '${String(value)}'`)
  expect([canvases.length, commands.length]).toEqual([1, 1])
  // the page takes its only script from its own address, and has no place where a text could be one
  expect(all(source('page.html'), /(<script\b.*)/g)).toEqual(['<script type="module" src="page.js"></script>'])
  expect(source('page.html')).not.toMatch(/https?:|\son\w+=|<(?:form|input|iframe|a|img)\b/i)
})
