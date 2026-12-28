# reins beside the chat

A row above the prompt says what waits for you in `reins`, and `/reins` opens a pane with the list. Each item opens in the dashboard of `reins`, where you read it and answer it.

**What it never does.** It takes no answer, sends no message, writes nothing into the message box and calls no model. It reads no file. It starts two commands and no other: `reins panel --json` to read the list, at most once a minute between turns, and `reins dashboard --open` when you press a button.

**What it needs.** Claude Code 2.1.331 or newer, `reins` on the `PATH`, and a workspace of `reins`. In another folder, or without `reins`, there is no row.

**Where it comes from.** `reins setup plugin` writes this folder and `reins update` keeps it in step, so a change made here is lost. To take the plugin out: `claude plugin uninstall reins@reins`.
