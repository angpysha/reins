// The canvas of reins for GitHub Copilot (spec 022 step 5b), for the desktop app and Copilot CLI. It shows what waits for the human and
// opens the dashboard. It takes no answer, sends and changes no message, and has no action and no tool for the agent.

import { createCanvas, joinSession } from '@microsoft/copilot-sdk/extension'
import { panels } from './server.mjs'

const shown = panels()

const canvas = createCanvas({
  id: 'reins',
  displayName: 'reins',
  description: 'A list for the human of what waits for them in reins. It takes no input and tells an agent nothing; open it only when they ask for it.',
  // what this gives back can reach the agent: the address, and nothing of the list
  open: async ctx => ({ url: await shown.open(`${ctx.sessionId}/${ctx.instanceId}`, ctx.sessionId, ctx.session?.workingDirectory), title: 'reins' }),
  onClose: ctx => shown.close(`${ctx.sessionId}/${ctx.instanceId}`),
})

const session = await joinSession({
  canvases: [canvas],
  commands: [
    {
      name: 'reins',
      description: 'What waits for you in reins',
      handler: async () => {
        await session.rpc.canvas.open({ canvasId: 'reins', instanceId: 'reins' })
      },
    },
  ],
})
