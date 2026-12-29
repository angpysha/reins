import type { Hub, Snapshot } from '../api/types'
import hubJson from './hub.json'
import reportsJson from './reports.json'

// Invented data for tests and `npm run dev`. App code never imports it: it must not end up in the built page.
// `satisfies` makes the compiler check the file against the contract; fixture.test.ts checks the exact field set.

export const hub = hubJson satisfies Hub as Hub
export const reports = reportsJson satisfies Snapshot['reports'] as Snapshot['reports']

export function workspaceNamed(name: string) {
  const w = hub.workspaces.find((x) => x.name === name)
  if (!w) throw new Error(`no fixture workspace ${name}`)
  return w
}
