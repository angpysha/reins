// `panel.mjs` of the canvas is `panel.ts` of the plugin for Claude Code without its types, since Copilot loads no TypeScript. After a
// change there: npx vitest run -u copilot-extension

import { transformWithOxc } from 'vite'
import { expect, it } from 'vitest'
import { understand } from '../../claude-plugin/reins/hooks/panel'

const files = import.meta.glob<string>('../../claude-plugin/reins/hooks/panel.ts', { query: '?raw', import: 'default', eager: true })

it('the canvas reads what reins says as the plugin for Claude Code does', async () => {
  const { code } = await transformWithOxc(Object.values(files)[0]!, 'panel.ts', { sourcemap: false })
  const head = '// Made from claude-plugin/reins/hooks/panel.ts by web/copilot-extension/panel.test.ts, where a change belongs.\n\n'
  expect(code).not.toMatch(/^\s*import\b/m)
  await expect(`${head}${code.trimEnd()}\n`).toMatchFileSnapshot('../../copilot-extension/reins/panel.mjs')
})

const seen = (more: object) => understand({ exitCode: 0, stdout: JSON.stringify({ version: 1, workspace: 'shop', waiting: 0, items: [], ...more }), stderr: '', isStdoutTruncated: false })
const item = { id: '0a1b2c3d', workspace: 'shop', session: 's1', asked: 'Review' }

it.each([{ waiting: undefined }, { waiting: null }, { waiting: '0' }, { waiting: -1 }, { waiting: 1.5 }, { waiting: true }, { items: undefined }, { items: null }, { items: {} }, { items: 'x' }])('half an answer is none: %j', more => {
  expect(seen(more)).toEqual({ kind: 'silent', said: '' })
})

it('nothing waits only where there is no item, and an item that cannot be read is one', () => {
  expect(seen({})).toMatchObject({ kind: 'panel', panel: { waiting: 0 } })
  expect(seen({ items: [item] })).toMatchObject({ kind: 'panel', panel: { waiting: 1 } })
  expect(seen({ items: [7] })).toMatchObject({ kind: 'panel', panel: { waiting: 1, items: [] } })
  expect(seen({ waiting: 7, items: [item] })).toMatchObject({ kind: 'panel', panel: { waiting: 7 } })
})
