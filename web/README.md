# reins dashboard UI

The page behind `reins dashboard`. Contract of the data: `specs/020-project-dashboard/contracts/hub-json.md`.
React, Vite, Tailwind, TypeScript; Node 22.12 or newer.

```sh
npm ci
npm run dev        # http://127.0.0.1:5173 with the invented data of src/fixtures
npm test           # also builds the page and checks the rules below
npm run typecheck
npm run build      # dist/index.html, the file reins ships
```

The build is one file with script and style inside. It loads nothing from the network, and holds exactly one
`<script id="reins-data" type="application/json">null</script>`, which `reins` fills in a generated page.
`plugins/singleFile.ts` makes it and fails the build when a rule is broken.

- `src/api`: the document's types and the one place that reads it defensively
- `src/lib`: routes, the draft of an answer, the lines of a change, filter and sort, status words, times, sums of usage per period (no React)
- `src/state`: where the data comes from, scroll and clock
- `src/ui`: pages; `AnswerPage` reads and drafts an answer, `SignPage` is the window that signs it (`#/sign`, on a server of its own)
- `src/fixtures`: `hub.json` has every field of the contract; keep it so when the contract changes
