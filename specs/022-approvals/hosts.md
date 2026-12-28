# Hosts and extensions (for step 5)

Read in the official docs on 2026-12-25. Nothing here was tried yet, unless it says so.

**The rule:** `reins` itself works in every host through files, hooks and commands. An extension adds an interface and is never needed. The dashboard and the terminal can do everything without one.

## What each host can do

| Host | `reins` runs there | Interface of its own |
|---|---|---|
| Claude Code, terminal | yes, in use | a plugin with a mod: pane, band above the prompt, status line, toast, buttons |
| Claude Code, desktop app (Code tab) | yes, in use; whether every hook acts the same is not documented | the same mod, except in WSL and SSH sessions; also the preview pane, which can attach to a running server through `.claude/launch.json` |
| Claude Code, VS Code | not checked | the same mod |
| GitHub Copilot CLI | the adapter is built, no live run yet | none documented |
| GitHub Copilot app (macOS, Windows, Linux) | not checked; it reads `.github/hooks` and skills; custom agents of a repository and `AGENTS.md` are not confirmed | canvas extensions in the side panel, from `.github/extensions` |
| GitHub Copilot in VS Code | not checked; hooks are a preview there | webviews of a VS Code extension; plugin canvases (preview, only for Copilot's own sessions) |

## Proposal for step 5

1. One plugin for Claude Code with a mod, for the terminal, the desktop app and VS Code. It shows how many items wait, starts the dashboard when it is not running, and opens an item there.
2. After it a canvas extension for the GitHub Copilot app. VS Code only when somebody asks for it.
3. **No answer is taken in an extension.** The docs of Claude Code do not say whether a click can be told from an action of the agent, and a mod has the rights of the user. The extension opens the item, and the human signs in the dashboard or a terminal. This is the proposed answer to Q3.
4. A smaller first step without a plugin: `reins` offers an entry in `.claude/launch.json` that attaches the preview pane of the desktop app to the running dashboard. Whether a passkey works in that pane is to be tried; if not, the signing window opens in the browser.

## Risks

- Mods are not sandboxed, and one can approve a tool call that a deny rule would block. A mod of a stranger can therefore go around the guard of `reins`. It cannot make a signature of the human. `reins verify` should name the mods that are active, if there is a way to list them.
- All of this is young and changes quickly: check the docs again when step 5 starts.
- Copilot can be tried only with an account that the owner is free to use for it.

## Sources

- Claude Code: `code.claude.com/docs/en/` with `desktop.md`, `plugins/components.md`, `plugins/mods/overview.md`, `plugins/mods/interface.md`, `plugins/mods/api.md`
- GitHub Copilot: `docs.github.com/en/copilot/` with `reference/hooks-reference`, `reference/customization-cheat-sheet`, `how-tos/github-copilot-app/working-with-canvas-extensions`; the app is generally available since 2026-06-17 (`github.blog/changelog`)
- VS Code: `code.visualstudio.com/docs/agents/run/canvases`, `code.visualstudio.com/docs/agent-customization/hooks`
