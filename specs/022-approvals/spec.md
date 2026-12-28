# Feature Specification: Approvals (queue, partial approval, proof of the human)

**Status**: Implementing, steps 1 and 2 built | **Created**: 2026-12-24 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (gates and their attestation), [017](../017-local-review/spec.md) (review verdict), [018](../018-gate-learning/spec.md) (decision records), [020](../020-project-dashboard/spec.md) (hub document), [021](../021-workspace-routing/spec.md) (several repositories)

## Problem

The owner wants (2026-12-24):

1. to approve a part of what a gate shows, not only all or nothing;
2. an interface for it besides the console, with a queue of what waits for an answer, possibly a desktop app (Kotlin Multiplatform with Compose was named as an example);
3. a clear split between the web dashboard and the app;
4. the console to stay a full way to do the same;
5. later, an interface of `reins` inside Claude Code as a plugin.

Today a gate has two answers, `approve` and `reject`, and in the lanes `reject` aborts the run. So a spec that is right except for one point is either approved with the fault or thrown away. On Claude Code an answer counts only when the human typed it as a message in the chat that is bound to the gate; the dashboard shows where to answer and the command to copy (020 FR-021).

## Who does what (owner, 2026-12-24)

The web dashboard shows and takes answers. A desktop app is not needed now; it may come later as an alternative to the dashboard with the same projects, statistics and answers.

| | Console and chat | Web dashboard | Extensions for Claude Code and GitHub Copilot (later) |
|---|---|---|---|
| Status, sessions, history | yes | yes | the session of this chat |
| Usage and cost | `reins usage show` | yes, the full view | the session of this chat |
| Queue of what waits | yes | yes | yes |
| Answer a gate, whole or in part | yes | yes, with the proof of FR-018 | see Q3 |
| Read what is approved: spec, plan, diff | files, `reins review` | yes, next to the answer | no |

This changes 020 FR-021 (read-only) and FR-022 (only GET and HEAD) when it is built, for answers to gates and reviews only. Install, update, verify and `--retry` stay commands to copy. The page saved as a file has no server and stays read-only.

## Requirements

### One way to answer

- **FR-001**: Every interface answers through one command layer of `reins`. The rules, checks and decision records (018 FR-001) are the same, and the record says where the answer came from. An interface never writes files of a session itself.
- **FR-002**: Whatever the dashboard can do, the console can do too, with the same result. `reins` works fully without the dashboard.
- **FR-003**: An answer counts only with a proof that the human gave it. An agent on the same machine can run commands, call a local server and click in a window, so a click alone is no proof. Today's proof, a message in the bound chat, stays valid. The others are in FR-018 to FR-024.
- **FR-004**: The answer is bound to what was shown: hashes of the files and diffs, as in the review of 021. When something changed since, the answer is refused and the item is shown again.
- **FR-005**: The first answer to a gate counts. An interface that shows an item answered elsewhere says so and by which way.

### Queue

- **FR-006**: `reins queue` lists what waits for the human over all registered workspaces: open gates, reviews, failed and refused steps, warnings. Oldest first, with workspace, repository, session, what is asked, since when, and what stands still because of it. It is the attention list of the hub document (020), not a second source.
- **FR-007**: An item can be put off until a time or with a note. It stays in the list, marked, and its session keeps waiting.
- **FR-008**: The dashboard tells of a new item with a notification of the browser, when the human allowed it, that names the workspace and the question and holds no content.
- **FR-009**: Several items are never answered with one action. Each answer shows what it is for.

### Partial approval

- **FR-010**: A gate shows its content as parts that can be answered on their own. Proposed parts: requirements or sections of a spec, steps of a plan, tasks of a task list, and files of a review, grouped by repository.
- **FR-011**: Each part is `approved`, `changes`, or not answered. A comment is a **change** (must be made; the part is not approved without it; at least one is required for `changes`) or a **remark** (for the agent to know; the part may be approved with it). A comment names its place: the part, in a file the lines, or the whole change, which belongs to no part (owner, 2026-12-25). A change for the whole change asks for changes although every part is approved; it answers for no part, and what is approved stays so. An answer may be sent only when every part is answered, or when the human says that the rest is approved.
- **FR-012**: With at least one `changes` the gate does not pass and the run is not aborted: the step that made the content runs again, with the changes, the remarks and the list of approved parts in its brief. `reins` stores the comments with the decision record. The agent's handoff answers every change: done and where, or not done and why; `step done` refuses a handoff that leaves one out.
- **FR-013**: The new version is shown with what changed. An approved part that did not change stays approved; one that changed must be answered again. `reins` compares it, not the agent.
- **FR-014**: The rounds are limited by data of the lane. At the limit the human decides: approve, reject, or one more round.
- **FR-015**: Part of a change is never merged on the strength of a partial approval. Work goes on only when the whole gate is approved. Whether approved tasks may start earlier is Q4.
- **FR-016**: `approve` and `reject` keep their meaning. On hosts or lanes without parts a gate works as it does today.

### Proof of the human

- **FR-018**: In the dashboard an answer is signed with a passkey: WebAuthn with user verification required, so Touch ID, Windows Hello or the password of the device is asked for **every** answer. `reins` checks the signature, the address of its own page and that the user was verified. A login that then allows several answers does not exist.
- **FR-019**: What is signed holds a random number used once and the hash of the whole answer: gate, session, the answer and comments of every part, and the hashes of what was shown (FR-004). A signature cannot be used for another answer or a second time.
- **FR-020**: The page is opened at `http://localhost:<port>`: a passkey cannot belong to an IP address such as 127.0.0.1. The server still listens on this machine only, and checks host, origin and port of every request. It holds the port on 127.0.0.1 **and** on ::1 and does not start when it cannot have both: with 127.0.0.1 alone, as the dashboard has it today, another program can take ::1 on the same port, the browser then shows that program's page at the true address, and no check of a signature can tell (tried 2026-12-24). There is one dashboard for all workspaces, and its address is kept when the first passkey is added (default port 8765), because the drafts belong to it. It takes no signature itself: every answer is signed in a window of its own on a random port (step 3), and only a signature made at the port of that window is accepted there.
- **FR-021**: In a terminal, over SSH and where there is no passkey, an SSH key with a passphrase does the same (`ssh-keygen -Y sign`). `reins` never uses a key through an `ssh-agent` and refuses a key without a passphrase: a key that is unlocked in an agent signs for every program without asking (tried 2026-12-24). A hardware key that wants a touch is accepted too. On a Mac a second kind counts too (owner, 2026-12-24): a key in the Secure Enclave that wants Touch ID (`sc_auth create-ctk-identity -k p-256-ne -t bio`, used through `/usr/lib/ssh-keychain.dylib`). It has no passphrase, and the flags in its signature prove nothing, so it counts only as the very key the human added, and only when the system lists it as protected by Touch ID at that time. With the lid closed macOS has no Touch ID and refuses even to make the key (tried 2026-12-24); then the key with a passphrase is the way. The human may have both, and one signature of either is enough. A signature with a real Touch ID key is not tried yet.
- **FR-022**: Keys are added by the human in a terminal, and a further key or a replacement needs an answer signed by an existing one. A lost key is reset by a command that is the human's only. The dashboard shows every key with its name and date, and a new key is a warning in the attention list. All of the proof rests on this: a program can make a key of its own and claim that it verified a person, so the page never adds a key by itself. Host and origin checks stop browsers only; a program can write both.
- **FR-023**: The decision record names the way: `chat`, `passkey` or `ssh_key`, and which key.
- **FR-024**: Which ways count is a setting of the machine, not of the project, so that an agent's change to the manifest loosens nothing. Whether a lane may ask for a signed answer where a chat answer counts today is Q8. On hosts without our hooks (Copilot CLI, Gemini CLI, OpenCode) a chat answer has no proof today and is recorded as `unattested`: there the signed answer is the first real proof.
- **FR-026**: Two kinds of passkey count (owner, 2026-12-24): one that Apple Passwords keeps (iCloud Keychain), and one bound to this computer. The first rule of that day, bound keys only, was dropped, because Safari on a Mac makes no bound key. A key from another store that can be synced (flag BE; Google Password Manager and others) is refused when it is added and at every signature, and the refusal names what to choose instead; another store counts only after the owner says so. The store is known by the AAGUID given when the key is added. That is what the browser reports and no proof; what counts in the end is that the human added the key (FR-022). An Apple key is also on the owner's other devices with the same Apple Account, so the list of keys says so. An answer is still taken only by the dashboard on this computer (FR-020), and the person is verified for every signature (FR-018). A bound key in the Chrome profile (by its source) and Windows Hello (as described) are not tried yet.

**Tried on 2026-12-24** with a small page on macOS 27.2: .NET checks the signatures without a further library (ES256 with a real key, RS256 with a made one). A key added in Safari with Touch ID signed in Safari and in Chrome, each time with the person verified; a second use, a changed answer, another port, a missing verification and an expired number were refused. The key is kept in Apple Passwords and synced by iCloud; it counts (FR-026). A later trial with the rule of bound keys only refused the same key, as it should then. With the changed rule it signed twice in Safari, 54 seconds apart, each time with the person verified and about six seconds in the system dialog. Not seen yet: two signatures within a few seconds, Windows Hello, a key that Chrome keeps itself. Pages on other ports of localhost can ask for a signature of the same key; the check of the origin refuses it.

With the lid of the MacBook closed there is no Touch ID; the system then has to verify the person in another way, and `reins` sees only that it did (flag UV), not how.

What this proves: a person who can unlock this device or knows the passphrase confirmed exactly this answer. An agent with the screen, the mouse and the shell cannot give a fingerprint and does not know the password.

What it does not prove:

- The system dialog names the site and not what is approved. A program that changes the page itself could show one thing and have another signed. `reins` serves the page from its own package, and the record holds what was signed.
- The weak place is adding the first key: a program that does it before the human has a key of its own. So the first key is set up when `reins` is installed, and the list of keys is always in view.
- A program that deliberately rewrites the files of `reins` in the user's folder is not stopped, as in 014. This is built against an agent that errs or hurries.

### An approval without reading (owner, 2026-12-25)

A tired human approves without reading and is then only a proxy. The proof of FR-018 does not help here: it says who answered, not that they read. Questions like "are you sure?" and waiting times become a habit and are not used. The aim is fewer questions, and that putting something off honestly is easier than approving it blindly.

- **FR-027**: Fewer questions come from 018, not from here: a gate kind passes by itself only after the human's own decisions gave enough evidence and the human switched it on. An approval marked as hurried (FR-030), one whose questions were skipped or not asked (FR-034), or `unread` (FR-029) is no evidence there.
- **FR-028**: What deserves attention is marked, with the reason in words: business logic, structure, money, access, migrations, a finding of the reviewer. The human's own rules by folder and kind of change decide; an agent may raise a mark and never lower one, and the view says who set it. `rest ok` does not cover a marked file: it is named on its own. A file without a mark is shown as "not marked", never as "safe".
- **FR-029**: `unread <file or number>` is an answer: the work goes on, nothing is recorded as approved, and the file comes back in the queue. The final gate does not pass while a file is unread.
- **FR-030**: No control questions about the code, except as FR-034 says. `reins` learns the human's own pattern instead: the time between showing and answering against the size of the change, answers in a row, the hour, whether the change was opened in the dashboard. An answer far from that pattern is marked as hurried, with the reason ("800 lines, 15 seconds"). It is a sign and no proof, since the human may have read in an editor, and the human can take the mark off. Until there is enough history nothing is marked.
- **FR-031**: Haste is never forbidden: no waiting time, no blocked button. `reins` says it in a line or two, in the dashboard and through the agent in the chat: that this looks hurried, which one to three places are worth reading and why, and that it can wait until tomorrow (`later`, `unread`). It says so once for an answer and does not press.
- **FR-032**: What was approved in haste can be found again. The mark is kept in the per-user state and names the decision record by its id, with each approved file and its hash; the record itself says nothing of it, since the records of a project may be committed (FR-033). One list shows these approvals, and each can be read and confirmed later. When something breaks (a test, a bug, a revert, a later fix), `reins` names the hurried approvals that touched the same files first, with the session and the change. It says where to look, not what the cause is.
- **FR-033**: The pattern and the marks are the human's own. They stay on this computer, are never committed or sent, are in no report for others, and can be switched off and deleted.
- **FR-034**: Destructive operations are a class of their own: deleting data or files, a database migration, a rewritten git history, a change of access or of production settings. They are always marked (FR-028), never pass by themselves (018 FR-015), and are never covered by `rest ok`. The view says first what is lost, whether it can be undone and how, and whether there is a copy; "no way back found" is said in those words. As a last resort, when such an answer looks hurried, the agent goes through it with the human in the manner of the grill skill: one question at a time, at most three, about the consequences and not about the code. The human can skip it with one word; whether they answered or skipped is kept with the line of the approval in the per-user state, not in the decision record, which may be committed (FR-033).
- **FR-035**: On request ("show it as a diagram") the agent draws the part in question as a Mermaid diagram: the flow, the states, the tables before and after, what a deletion takes with it. A diagram is an aid and no proof: it says that an agent drew it and from which version of the files, its parts name the file and line they stand for, and it is marked as out of date when those files change. Exact conditions and limits are still read in the change, and a diagram alone does not count as having read it. Each diagram is a Markdown file with a `mermaid` block in the folder `diagrams/` of the session (not committed), so the human opens the folder in VS Code and sees it there, in 1.121 or later or with an extension (owner, 2026-12-25). That comes first and needs nothing in `reins` but the files; the agent names the path, and the dashboard lists the files with the command that opens them. Drawing them inside the dashboard comes later, if it is still wanted (Q13). Built as files, with a note `reins` writes about each (step 4b).
- **FR-036**: A Markdown file (a spec, a plan, a task list) can be read rendered next to an answer, with a switch between "Text" and "Rendered"; for a changed file the change stays the first view. The text comes from an agent: no HTML of its own, no script, no picture or link that loads by itself, and invisible characters stay visible. Comments and the signature belong to the text and its lines, never to the rendered view. Model: the preview of `arv` (the owner's own project, MIT); its code may be taken over where it fits.

### What is approved is what goes out (2026-12-25)

- **FR-037**: After the review gate the work leaves the machine with `reins review push <session>`, and only what the human approved goes out.
  - **What is approved.** With a repo table `review open` stores for every file of the package its mode and its full blob id, as `git add` would store it, or that it is gone (`approved.json` of the round). The package names the hash of that list, so an answer that names the package, and a signature over it, covers the list too. Without a table the package names its two commits, and these say the same.
  - **What is compared.** For each repository of the round the command takes the commit of the branch that is checked out, not the disk, and compares mode and blob id of every file that differs between the start of the round and that commit. Approved work that is not in the commit, a file with other content, and a file no round showed are each refused, by name; the way on is a commit of what was approved, or a new round. Before `review open` reads the content it takes the stored sizes and times of these files out of its copy of the index, so what is stored is what the package shows, also for an edit that git itself takes for none (same size, same second, time put back), and it checks that both name the same blobs.
  - **A merge.** When the branch of the remote the work goes into was merged (or the work was rebased on it) after the start of the round, the commit is compared with that merge base as well. A file that is as that branch has it is not our work: it passes and is named. A file that branch changed and that the commit has as it was before is refused, with the command that takes it from there: a push would take back what others did. A file of the round that is as approved, although that branch changed it after the round, is refused as well when it does not hold that change (a merge with `ours`, or a conflict solved with one side): the approval was given before the change was there. A merge of the three versions of the file says whether it holds it, so the same change on both sides, a change that was taken back there, and the version of that branch are no fault. So an honest merge needs no new round while it changes no approved file; an approved file that comes out of it with other content needs one. The branch is the one the remote answers with; when its newest commit is not in this repository and the history since the start holds a merge or commits the last fetch had of that branch, nothing is judged, and the only answer is to fetch. The same is told when the round is opened, from what the last fetch left: which files a merge brought, and which it should have changed and did not, also those of the round, whose diff starts before the merge and shows nothing of it. An approval of that round covers these as they are.
  - **What goes through without an approval** is a fixed list, in the workspace itself only, and each such file is named: the session folders, the memory, the state of the engine, the dossier, a `tasks.md` that was rendered (by what the commit has of it) and the export of the tracker, which `reins` or `br` writes; a file in `docs/sdlc/` that is the copy of a final of this session; the commit of a listed repo that goes out in the same push, or one before it; and, without a table, a file that the round named as not committed and that is unchanged since. A program or a link among these files is refused: `reins` writes none there. The output names 20 of a kind, first those that are neither `.md` nor `.json`; the record names all.
  - **What is pushed** is exactly that commit id, to the branch of the same name, so nothing can change in between. Never with force, and never to the main branch, the target branch of the manifest or the default branch of the remote. All repositories are compared, and the remotes are asked with a trial run, before the first one is pushed: one refusal and nothing goes out. Git has no push over several repositories: when a later one is refused after the trial run, the output and the record say which are out and which are not, and the same command goes on from there.
  - **The commits in between** are walked. Content that is neither what was there at the start nor what was approved (a bad commit and its revert, an earlier version of a file, also one the human sent back) would go out with the history. Two cases, two answers:
    - *A file that came and went* and is in no round that was approved is **refused**. Nobody ever saw it, a password that was committed and deleted is exactly this case, and after the push no name in a text helps any more. The way out loses nothing: one commit made from what was approved (`git reset --soft` to the merged commit of the main branch, to the start, or to what the remote has already, then `git commit`). It changes no file and needs no force. When merges or commits of other people lie in between, the text says that they become part of the one commit, and names the `git rebase` with which the human keeps them. `review open` names such files already, as a note: there it stops nothing. When the branch on the remote holds them already, by a push that was not this command, the human decides about that branch, and the work gets one of another name.
    - *Another version of an approved file* is **named and not refused**, in the output and in the record. Work that is committed in steps has such versions nearly always, so a refusal would be the normal case, and one commit instead of the history would become a habit. Versions of files that go through without an approval are named the same way.
    - What the branches of the remote hold is not walked again. The tip of the own branch counts as known only when a record of this command names it. With `pr.type: manual` the branches are those of the last fetch.
  - Commits from before the round that the remote does not have go out too. They are counted and said.
  - **Which answer.** A decision record must name the package of the round, or nothing goes out; only an answer from arv has none. The output says which round was compared and how its answer came: signed, from the chat, or typed in a terminal and not proven. When it was given after the gate was answered and is not signed, a `NOTE` says so, here and at `step done`: at the gate the human answered another round. A newer round that is open and not answered takes nothing back: the commits are compared with the round that was approved last, and the output names the open one. One that was answered with `changes_requested` does.
  - **A new round while the step after the gate is at work.** That step finds out that its push is refused, opens a round and waits. So the rule that a producing run stops an answer (spec 017 FR-011, made because the tool cannot tie the process that writes a verdict to a run) does not hold for a step after the review gate when the human answers: with a verdict or an answer in a terminal, with one proven in the chat, or signed. It holds for a verdict that is taken from arv, which an agent runs. A file that changes while the human reads is noticed as before: the files are compared when the answer comes, again when it is signed, and the commits at the push.
  - **The record.** `push.json` of the round holds for every repository the branch, the remote, the commit id, what went through and what was named, with the round, the hash of the verdict and the key of the signature when there is one. `step done` of a step after the gate asks for it, compares the commit with the approval again, and asks the remote whether the branch is at that commit. So a push made another way is noticed.
  - **The pull request.** `--branch` names the branch a pull request is made for; when it is none of those that go out, nothing does. `create-pr.ps1 -Push` gives it, and finds the session itself when none is named.
  - **`pr.type: manual`**: the command compares, prints the commit ids, records them and pushes nothing. The human pushes; the remote is not asked.
  - **In the chat** the hook before a shell command points to this command at `git push` and `gh pr create`, in sessions whose lane has a review gate. Help, a trial run and the text of a heredoc are no push. That is a sign on the door and no lock: an alias, a script or another tool passes it. The record is what `step done` relies on.
  - **As before, and said so:** a lane without a review gate (`micro`), and a round that an older `reins` opened. The command says that there is nothing to compare with (exit code 3), and the step pushes as it did.
  - **Credentials** are those of the person's own git, with the person's settings and hooks. Git never asks for a password here; a push has ten minutes, and what the remote answers is shown.
  - **Known limit:** an agent that runs in the same account can push by itself. `step done` notices a branch that is not at the recorded commit, not a push to another branch, another remote or by another tool, and what is out is out.
  - **Known limit:** a commit made after the step is done (a fix for the CI or a reviewer) is compared only when somebody opens a new round and pushes with this command again. The skill of that step says to do that.
  - **Known limit:** while the step after the gate is at work the independence check does not stop an answer in a terminal, and nothing proves who typed it. On a host with the hook an agent cannot give that command; on a host without it, it can. The `NOTE` above is what the human sees of it; a signature closes it.
  - **Known limit:** the hook reads the text of a command. It does not see `sh -c 'git push'` or a script.
  - **Known limit:** `step next` looks once more before it gives out the step after the gate, and compares the files on disk with the round. So a merge of the main branch between the approval and that step needs a new round; after that step began it does not.
  - **Known limit:** when a merge that dropped a change became part of one commit before the first round, and the two sides changed the same lines, or the file came after the start of the session, `review open` cannot tell it from a decision by hand and names nothing. A branch other than the main one that was merged with `ours` is named at `review open` and not refused at the push.
  - **Known limit:** with a repo table no package shows the session folders, so a program or a link in a committed session folder can get no approval; it is left out of the commit, or a script loses its right to run.
  - **Known limit:** messages and authors of commits go out and are not looked at, also a password in a message.
  - **Known limit:** a remote with several addresses to push to is refused: git pushes to all with one command, and they cannot be asked as one. In a fork the main branch is that of the remote the push goes to; what came from another remote needs a round.
  - **Known limit:** what the last fetch left here can be changed by any program of the account, and `review open` and `pr.type: manual` rely on it.
  - **Known limit:** the content of files that go through without an approval is named and not judged. The secret scan of `step done` looks at it.
  - **Known limit:** inside a submodule only its commit is compared, and it is not pushed. What the commits before the round hold is not looked at.
  - **Known limit:** a filter or a setting for line ends that is changed between the round and the commit gives other blob ids for the same bytes on disk. That is refused, and a new round shows it.
  - **Not built:** a `pre-push` hook of git in each repository. It would also see a push from a terminal or a script, but it has to be installed in every clone, `--no-verify` passes it, and a hook of the team may be there already.

### Extensions for Claude Code and GitHub Copilot

- **FR-025**: Later, one for each host: a panel next to the chat with the session of this chat, its open question, the queue, and its usage. Both read the hub document and use the command layer of FR-001, so they hold no rules of their own. The panel of the Claude Code app shows the short view, with the marks of FR-028 and FR-030, and opens the dashboard for the full one; when the dashboard does not run, it starts it (owner, 2026-12-25).

## Step 1: the queue, and a review answered file by file (decisions, 2026-12-24)

- **Parts are the files of the review package** (owner), grouped by repo, with a number. Files the package names without showing them (binary, submodule) are parts too. `reins review parts <session>` lists them with their state: open, approved, changes, or changed since it was approved.
- **One form of the answer for every interface**, one line per point:

  ```text
  review
  ok 1 3 shop-api/src/Orders.cs
  change shop-api/src/Cart.cs:12-18 an empty cart throws
  remark 5 the name could be clearer
  rest ok
  ```

  A file is named by its number or its path, lines are optional. `change` and `remark` need a text. A file with a `change` is not approved; one with only remarks is approved when `ok` or `rest ok` covers it. An unknown file, an unknown word, a file that is both `ok` and `change`, or a file left without an answer refuses the whole answer and names every fault; nothing is stored.
- **In the chat** the human writes that text as a message of its own. The prompt-submit hook records it with the proof used for gates, bound to the round and to the list of parts that was shown; the agent then runs the command that takes it from there and can neither write nor change it. **In a terminal** the same text goes to `reins review answer <session>`, from standard input or a file. From an agent's Bash that command only takes the recorded chat answer.
- **The verdict follows from the answer:** every part approved gives `approved`, any `change` gives `changes_requested`. `verdict.json` holds the parts, the comments and where the answer came from. `reins review verdict` for the whole round stays as it is. The gate itself is still answered with `approve` or `reject`, and approving everything in the review does not pass it.
- **The fix is a card.** After `changes_requested` with comments `step next` hands out a card of the role that wrote the code, with the changes, the remarks and the approved files, one card per repo that has a change. Today nothing is handed out there and the work is done without a card. The card has the checks every implement card has. An approved file may be changed when a change needs it; the human then sees it again.
- **The handoff answers every change:** done and where, or not done and why. `step done` refuses one that leaves a change out.
- **The next round** opens from the same start and keeps an approval only when `reins` finds the file unchanged, on disk and in the index, since the round it was approved in. The package also shows what became of every file since the last answer (`since.patch`).
- **The whole change** (owner, 2026-12-25): `change all TEXT` and `remark all TEXT`. `all` always means that; a file with this name is named by its number or in quotes, and one whose name begins with `all` and a blank, a comma or a colon is refused with its number. A line after `all` is refused, and so is `ok all`, which could be meant as `rest ok`. The comment has a number like the others and an empty path where it is stored; the signed text says `C1 change all (the whole change): TEXT`.
  - The change goes to the card of every repo with a file in the round, since no card may change two repos and `reins` cannot know where the work lies. Each handoff answers it. It counts as done when every one of them answered and one did it. While one gave no answer (its card failed or never went out) the list says `not answered by shop-api` next to what the others said, and `review open` warns, as for every change without an answer. A repo that has no file in the round gets no card.
  - When the fix changed no file, every file of the next round is still approved. The round has no verdict and the gate refuses `approve` until the human answers. A remark alone is refused there, since it approves nothing: `rest ok` approves the round.
  - An older `reins` calls a signed answer with such a comment not valid, since it builds other lines, and asks for a new answer. For one that is not signed it keeps `changes_requested` and refuses `approve`; without a card, or with one for the workspace itself. Neither takes it for an approval.
- **Limit:** `review_rounds` in `lane.yml`, 3 when it is not there. At the limit no fix card goes out; the human approves, rejects, or allows one more round, which is recorded.
- **`reins queue`** prints the attention list of the hub document over all workspaces, oldest first, with what each item asks and the folder and words to answer it. `reins queue later <item> [--until TIME] [--note TEXT]` marks one; it stays in the list. The dashboard shows the mark.
- **Decision records** (018) hold the counts of approved and changed parts and the comments, after the secret scan.

### Decisions made while building step 1

- **No lane data changes for the fix.** While the engine waits at the review gate the tool hands out a run of its own, `review-fix-<round>` or `review-fix-<round>__<repo>`, with the settings of the step that wrote the code. The engine is not resumed and the gate stays open, so runs that were open before an update go on. A session without an implement run in this engine run gets no card and the text of before.
- **What a fix may change:** with a repo table the whole repo of the change, because a fix often needs a test or a neighbour and the next round shows every changed file again. Without a table the files the implement cards could change, the files of the review and their folders; nothing is declared where those cards declared nothing.
- **An approval is kept** only for a file `reins` can compare. A file `reins` writes itself, another `--base`, a partial package (`--head`) or a state that cannot be read gives an open file with the reason.
- **A verdict for the whole round** ends what was approved by file before it.
- **A message after the answer that is no answer takes the answer back**, as at a gate, until the agent has stored it.
- **Without our prompt hook** the text goes through a file or standard input and is stored as `unattested`.
- **The mark of `reins queue later`** is kept by the id of the question: another engine run or review round, the same round once it is answered, and a step that failed again are other questions and have no mark. It ends after 90 days. An agent may set one: it hides and answers nothing.
- **The prompt hook has a time box** (4 s), so it records the answer before anything that asks git, and it asks git for nothing on the way: `review parts` keeps the lines about files that are not in the package with the list, and the hook repeats them. When it ends early or fails while a gate or a review waits, it says on standard output that it is not known whether the answer was recorded, and to send it again. The same review text twice is one answer. A gate is to be named (`<session> <gate> approve`): when the first `approve` did arrive and the agent went on, a second bare one would answer the next gate.
- **Numbers belong to a list.** In the chat an answer counts for the list shown last; when that was an older round it is refused. `review answer --file` and `-` need `--round N`, refused when N is not the newest. What was recorded is named: every place with a comment, and how many files `rest ok` covers.
- **A file too large to be compared by content** (over 5 MB, or after the 2000th of a repo) can be approved in its round, where size and time count as for `staleness`. Its approval is not carried over.
- **Without a repo table** a package holds commits only. `approved` is refused while a file the session changed is not committed, or one was committed after the package; `review open` is refused while the fix is not committed. The review gate and its card look again after the verdict, in the same way. Left out: what `reins`, arv or a desktop writes, and the installation. A file that is not part of the work is moved by the human or listed in `.git/info/exclude`; the refusal says so, since "commit it" alone invites `git add -A`.
- **Let through and named:** a new file in `specs/`, which has its own gate and is often committed at the end, and an untracked clone. `review open`, `review parts`, the line that says an answer was recorded, and the gate card name them: `not committed, not in this package: ...`. `beside.json` of the round keeps what they held when `review open`, or `review parts` before the answer, named them, so committing one unchanged costs no round. One that is new or changed after that is named when the verdict is stored, and committing it costs a round. At most 50 are named; the others count as not told.
- **Where a package starts:** after a verdict for the whole round at the head of that round, not at the commit of the verdict, or a commit in between would be in no round. Otherwise at the merge base with the main branch; but at the commit where the first card of the session went out when the main branch holds that commit already, or what the session committed there would be missing. After a merge of the main branch, or a rebase onto it, that can show commits of others: too much, not too little, and the package says so. A repository that had no commit then is shown whole.
- **A package that starts later than the session** (`--base`, a rewritten history) is not refused, but the human is told: `review open`, `package.md`, `review parts`, the line that says an answer was recorded, and the gate card name the files changed between the start of the session and the start of the package, and the `--base` that shows them. A file of which the package shows only the later part is named too. A round that starts at the end of an earlier one is judged by where the first of them started, so the line stays until a package shows it all. More than 20 files are counted. After a merge of the main branch, or a rebase onto it, files of others can be among them. With a repo table there is one line for each repo. When the commit was given with `--base` and neither a card nor the reflog says where the session started, the line says at the same places that it is not known what was left out before it. A round without a repo table keeps for this that its base was given (`base_given` in `round.json`).
- **Committed with other content than on disk** (2026-12-25). With a repo table a package shows the disk, and a push brings what is committed. A file that the last commit has with another content than the start of the package, and the disk with another one than the last commit, is therefore no part of a package anybody can approve. `review open` refuses, in every round, names the files with the command that shows them, and says what to do: commit what is on disk, and open the review again. When a commit hook refuses that commit, or changes the files so that the refusal comes back, it names a way that loses no work: copy the files out of the repository, put them back to what is committed, and show the human the copy and what the hook says. So the human is asked for nothing that cannot be approved, and the package never holds such a file.
  - When it is committed after `review open`, `review parts`, the page, the window that signs and the gate card name it, also when it is in no list. It is never called back as it was, or not changed. `approved` is refused at the answer, after the signature and at the gate; `changes_requested` is taken.
  - A file that is only on disk is ordinary work and no fault, whatever the index holds. Only the last commit counts, from where the first of the rounds started that lead to this one: what an earlier round showed and the human sent back is committed content too, so its fix must be committed before the next round. What lies before that start is named as above.
  - Without a repo table it cannot happen: the package shows commits, and `approved` is refused while the disk or the index holds something else.
  - **After the approval** `step next` looks once more before it gives out the step after the review gate. When something is not what was approved, that step waits: the file is put back and committed, or the review is opened and answered again. From then on it is not asked again, also not before a second step after the gate: these steps write and commit of their own. What they push is compared by `reins review push` (FR-037).
- **An empty package** is approved only when it is known that the session made no commit, or when it starts at the head of an earlier round that was not empty. An empty round is no start for the next one.
- **A verdict from arv** counts while `arv gate` ends with 0, at `review verdict --arv` and at the gate. arv compares with the main branch, so work that this branch already holds is not sent there and not taken from there, and the gate card does not offer arv for it.
- **The files of a review round are written only by `reins`** (edit hook, a check of plain shell writes, and `step done`). A card sent out by an older build is not held to it.
- **`review verdict approved|changes_requested` is the human's**, in a terminal; `--arv` stays free, since it only fetches the human's answer.
- **A new engine run starts a new review:** no approval, no start and no verdict of the run before counts. A verdict of an older build does not name its run and counts as before.
- **A change in a place no card may touch** does not stop the fixes of the other repos; the gate card names it for the human. The other changes of its repo wait with it, because a card answers all changes of its repo.
- **`review open` before the fix was given out** warns that the changes are dropped.
- **A task notification of the host** takes no recorded answer back. Any other message does, `approve` too.
- **Known limit:** a file whose last content `reins` wrote counts as its own, also when an agent changed it before and `reins` then only wrote a part of it (a tick in `tasks.md`, the sources in a dossier). Such a change is not noticed. To tell the two apart `reins` would have to keep the author of every file, and each tick would cost a round.
- **Known limit:** an empty package that an older build recorded as `approved` still passes the gate: that it is empty is asked when it is approved, not at the gate.
- **Known limit:** a push also brings the commits in between. Content that was committed and taken out again (a bad commit and its revert) is in the history that goes out, and no round shows it. `review open` names it beside the diff, and `reins review push` refuses it (FR-037).
- **Known limit:** what a repo has committed otherwise is asked of the repos of the table and of the workspace itself. Inside a submodule or a clone in a repo only its commit is compared; its files that are not committed are named in the package. What `reins` writes itself (its session folders, the memory, a dossier, the ticks in `tasks.md`) is not compared.
- **Known limit:** the Bash check reads the command text, so `a=answer; reins review $a s1 -`, `$(echo answer)` or a call from Python is not seen. These need intent.
- **arv is not asked** about a round over several repositories, also not for the gate card: it wrote its folder into the workspace, a file no package had shown, and the round could not be approved.

## Step 2: keys and the signed answer in a terminal (decisions, 2026-12-24)

- **What this step gives:** the keys of the human, a passkey or an SSH key with a passphrase, and an answer signed with the SSH key in a terminal. The passkey is added and checked here; it signs answers in step 3, on the dashboard.
- **Keys live in the state folder of the user**, never in a workspace or a manifest: name, kind, public key, when added, and for a passkey the store and whether it can be on other devices. `reins key list` shows them, anybody may run it.
- **`reins key add ssh <file.pub>`, `reins key add passkey`, `reins key remove <name>` and `reins key reset` are the human's**, in a terminal: closed to agents by the guard, and refused without a terminal. The first key needs no signature. A further one, and a removal, need one by a key that is there. `reset` removes all keys, asks for the name of the computer to be typed, and leaves a warning in the attention list.
- **Adding a passkey:** the terminal command opens the request and names the address; the page of `reins` on that address only makes the key and hands it over; the terminal shows the name, the store and a fingerprint of the key and asks whether to add it. The page alone adds nothing. When the dashboard does not run, the command serves the page itself for that time.
- **The address** (FR-020) is kept with the first passkey. The dashboard holds the port on 127.0.0.1 and ::1 or does not start.
- **Adding an SSH key:** `reins` refuses a private key that opens without a passphrase, and has a first challenge signed before the key is stored. It calls `ssh-keygen` without an agent and without an askpass program.
- **Adding an SSH key with Touch ID** (macOS): `reins key add ssh --touch-id` makes a key of its own in the Secure Enclave, or takes the one it made before, and stores it after a first signature. `reins key remove` says how to delete it from the Mac and deletes only that key, after a yes. Without Touch ID (lid closed, another system) it says so and names the key with a passphrase. With more than one SSH key `--key <name>` chooses; without it `reins` takes the first one that can sign now.
- **The signed answer:** the answer to a review by files, the verdict for a whole round, and `approve` or `reject` of a gate, each with `--sign`. What is signed is the text of FR-019, shown before the passphrase is asked for. The signature is checked before anything is stored, and kept with the record together with the signed text, so that it can be checked again later.
- **Nothing gets stricter by itself:** a chat answer counts as before, and a terminal answer without a signature is recorded as before. Which gates want a signature is Q8.

### Decisions made while building step 2

- **The gate is answered by `reins step done <session> <gate> --verdict V --sign`.** That command takes the chat answer too, so there is no second way through a gate. On a run that wants the chat answer the signature replaces it. All other checks stay, also the one that our hooks are installed.
- **One text for both kinds of key.** It names the random number, the question, the workspace, the session, the run, the whole answer and the hashes of what was shown; under a review gate also the package, the diff and the verdict of the round. Nothing recorded is said in words (`shown: nothing was recorded`). An SSH key signs it with the purpose `reins-answer`. A passkey signs its SHA-256 as the challenge. The question comes from the locked workflow, not from the card, which an agent can write.
- **Every gate names what it was about:** the inputs of the run, every file of the feature folder, the files named by the card and by the locked question, and for the code of the workspace and of each listed repo the commit and one hash over all that is not committed. That is the look a review package takes, so a file over 5 MB, or after the 2000th of a repo, counts by size and time. With 50,000 files and 10,000 of them changed one look takes under half a second; a signature takes two.
- **Signed is what was checked.** The report, `reins gates decisions`, `review parts`, the gate card and the hub show an answer as signed only when the key is or was in the list, the signature fits, and the text says the same. For that the lines of the answer are made again from the record, and from `verdict.json`, by the function that made them for the signature, and compared whole. A path or name that is not one plain word stands in quotes there, so no border between path, lines and text can be moved. Compared are: gate or round, run, session, verdict, every file, every comment, the reason, the files shown. The record of a review therefore holds the answer in the same form as `verdict.json`. Not covered, and said so: the lane, the time, the feature, the task, the recommendations, and which older record it replaces. Otherwise it says `signature not valid` with the reason, or `signature could not be checked` when `ssh-keygen` did not run or the list of keys cannot be read. Only a good result is remembered. A record with a passkey is checked since step 3.
- **One rule for every answer**, signed, plain or from the chat, at a gate and for a review round: no new record only when the latest one says the same answer (with its reason, files and comments), by the same way and with the same signature. Otherwise a new one that names the older in `supersedes`, with a WARN; `reins gates decisions` marks the older as replaced. So the last record is what the engine got. The report, `reins gates decisions` and the hub count only the answers that no later one replaced, and name the number of the replaced ones apart; a record replaces only one for the same question. For that a verdict for a whole round leaves a record without a signature too, which it did not before. The hooks close the folder of the records to agents, and the folders around it against being removed, moved or copied over as a whole: the project, its main checkout, and `.git` and `.agents` of these and of the listed repos. The `.git` of another clone is free, unless records lie in it or a variable hides which one it is. Copying the content of a folder into the project stays closed, because it is not told what is in it; the refusal says how to do it.
- **A signed verdict that is not valid does not count** (after the third review). `verdict.json` says it was signed, and the check says no, or a later record replaced the one it fits: then the round has no answer, for every reader. `step next` gives out no fix, the gate is refused, no approval is kept from it, and all of them say what does not fit, with the lines that differ. The human answers the same round again; the old file stays beside it as `verdict-not-valid-<n>.json`. When a fix of that round was given out already, a new answer would give out none, so a new round is asked for, and the handoff of that fix is refused. `could not be checked` stops nothing and is only shown. A verdict without a signature that is not what the decision record of that answer says does not count either (after the review of step 4a), and nor does one put in the place of a signed one: see "What the human said is in the record" below. A new round that follows such an answer takes over nothing from the rounds before it either: no approval, no request, and the package starts again where the session did. `review open`, `review parts` and the gate card name that round and why. The same holds for a `verdict.json` that cannot be read.
- **When it could not be checked** (after the fourth look): the list of keys cannot be read; no readable record holds the answer and a record file cannot be read (it is named); `ssh-keygen` did not start, or ended with a code from 128 to 254 or by a signal. No list of keys at all is `not valid`, and the reason says that there is none on this computer. So a program that breaks a record file or the list of keys turns `not valid` into `could not be checked`, which counts, as an answer without a signature does.
- **Only what the grammar of an answer makes is valid:** ids `C1`, `C2` and `R1` in order, a change or a remark, approved or to be changed, and for an approved file the round it was approved in. A missing round is a fault and not "this round". Without that rule a file line and a comment line could be the same text.
- **The record takes the files from the signed text** and does not look again: a file that changes right after the check would otherwise make a good record a wrong one.
- **The record comes first.** When it cannot be written, the answer is refused and the gate stays open. When the step after it fails, the message says that the signed record was stored and the answer was not, and the next answer replaces that record. Tried with a real `kill -9` between the record and the gate ledger.
- **After the signature everything is read again.** When a file, the round or another answer changed in the meantime, nothing is stored. The message names the lines of the text that are not the same any more, old and new, and for the code the files. A file that a program keeps writing (`.idea/`, a log, `.beads/` in a project without beads) refuses the answer too, with the way out of step 1: `.git/info/exclude`. The page of `reins dashboard` is no change. An answer that looks like it holds a secret is refused before it is signed, because nothing can be cut from a signed text.
- **The number is kept in the memory of the command**, for ten minutes and one signature. A wrong passphrase is asked for again, three times in all, for the same text. The key with Touch ID is asked once.
- **`ssh-keygen` gets no `SSH_` variable of the caller:** they can name an agent, an askpass program, or a library that it loads (`SSH_SK_PROVIDER`). Ours is set for the Touch ID key alone.
- **The page for a passkey is served by the command alone**, never by a running dashboard. The human compares the fingerprint in the terminal with the one on the page, so the page must be ours. It is opened on a random free port each time, on both loopback addresses, and the checks want that address. On a port that is known before, a program can have left a service worker in the browser, and that shows its own page although we hold the port. A passkey belongs to `localhost`, not to a port, so a dashboard can go on running. The port kept with the first passkey is the one of the dashboard, where answers will be signed: 8765, or what `--port` says, but not 80, which a browser leaves out of the address. This changes the points "Adding a passkey" and "The address" above.
- **The server takes such a worker away.** It answers every request with `Service-Worker: script` with a worker that takes over, unregisters itself and loads the open pages again. It is sent with `Service-Worker-Allowed: /`, or a worker for the whole address whose script lay in a folder would stay. In headless Chrome the page was ours 0.3 to 2.6 s after it was opened, and at once the next time, for a script at the root and in a folder. What remains is in the known limits.
- **A new key signs once before it is stored**, a passkey too. An existing passkey can allow a change of the keys, on the same page.
- **Without IPv6** the server holds 127.0.0.1 alone and says so. That is safe: on such a computer no program can take ::1. Every other reason for not getting ::1 ends the command.
- **A hardware key (`sk-`) needs a passphrase like any other.** A program can make a key of that type itself, and its signature then says "touched" as well, so the touch proves nothing here. This is stricter than FR-021.
- **The key with Touch ID** has the label `reins-answers`. `ssh-keygen -K` takes out every key of the Secure Enclave; the files of the others are deleted at once, and ours is found by its hash. `sc_auth` ends with 0 also when it made nothing, so only its list counts. Before every signature the list must show the key with `bio`.
- **A list of keys that cannot be read is an error** and not an empty list, or a broken file would let anybody add a "first" key. `reins key reset` works on it.
- **A change of the keys stays in the attention list for 14 days**, with the fingerprint of the key. The list keeps the public half of each key it ever had, so an old signature can be checked after the key was removed. It is a warning and waits for nothing. The dashboard shows the keys on a page of their own.
- **Known limit:** a program that runs as the user can write the state folder itself. A deleted list of keys looks like a new one. The hooks close the folder to agents; on a host without our hooks nothing does.
- **Known limit:** at the port of the dashboard three things of another program can be seen before ours. Its page for the first moment, until the browser has our worker. Its page out of the cache of the browser, without a worker: until a reload. And its worker with a script that the browser may keep in its cache (`updateViaCache: 'all'`): our worker is not even asked for, and in the trial the other page stayed, also after a reload. By the standard the browser asks past its cache after 24 hours, and deleting the data of `localhost` should help at once; neither was tried. For Safari and Firefox nothing was tried.
- **Known limit:** a program that leaves its worker on tens of thousands of ports could still meet the random one.
- **Known limit:** the Bash check reads the command text. `r=reins; $r key reset`, a letter written as a number (`$'\x6bey'`), a link with another name, or Python with a terminal of its own is not seen. The same for the folder of the records: a name in a variable, a script, `cp -R x/. .` in a folder that holds no project, `bash -c`, or `find . -delete`. These need intent, as in step 1; a change of the keys is then in the attention list.
- **Known limit:** an agent of the same account that also writes in the folder of the decision records can do this, and no more. In a round without a signed record it can make an answer without a signature that counts, by a record of its own, or, at the gate, by a round with no record at all. It can also take an answer away, so that the round looks as if nobody had answered it, or as if there were no such round: by deleting or breaking every record of the answer together with `verdict.json`, or by deleting the folder of the round. Deleting or breaking `verdict.json` alone does not do that: the record says that the round was answered (after the third review of step 4a). After a signed answer it must first delete or break the signed record. When there are two signed ones, deleting the newer, or writing another time into it (the time is not signed), brings the older one back; that one the human did sign, for this round. None of these counts as signed with something else than what was signed. `round.json` is trusted: it says which package the round is about. A gate that asks for a signature is Q8.
- **Known limit:** a record copied whole from another workspace counts as signed when session and run are the same. After `reins key reset` on a list that could not be read, older signatures are not valid.
- **Known limit:** while the human reads and signs a gate, the session is locked and other commands of that session wait or are refused.

## Step 3: answers in the dashboard (decisions, 2026-12-25)

- **What can be answered:** a gate with its own options, and a review file by file with `ok`, `change`, `remark` and `rest ok`; `later` for any item. Everything else stays a command to copy. Without a passkey the page shows the terminal command with `--sign`, as today.
- **Read next to the answer:** for a review the changes of each file as `reins` recorded them for the round, for a gate the files its card names. A client names a session, a round and a part, never a path; `reins` gives out only files that were recorded as shown, with their hash. The text of a file is shown as text and never as a page.
- **Comment at a line:** the human clicks a line or a range and writes; the page builds the same answer text as FR-011 and shows it. A draft stays in the browser until it is sent, and is lost at no refresh.
  - The whole line is the target, not only its number: one click gives exactly that line, and the form says so with its text ("Line 5"). A range comes only from Shift and click, or from the mouse drawn over the line numbers. Selected text opens nothing. On a screen without hover the sign for it is always there, and with the keyboard the arrow keys and Enter do the same.
  - A comment stands below its line; the list above the change holds only comments on the whole file and on lines that are not in view. A removed line has no number in the file as it is now: the comment goes to the line in its place, and the form says so. In a deleted file a comment is for the whole file.
  - When at most 5 files wait for an answer, each of their changes with at most 80 lines is open from the start. A file that was approved before and did not change stays closed.
- **What changed since the last answer** (FR-013, 2026-12-25): from the second round on a file that changed has a switch between the difference to the round the human answered last and the whole change. Every file says what became of it: not changed, changed, changed where the difference does not show it, deleted, there again, new in this round, or not compared. What was asked for on a file stands next to it with what the fix says.
  - **It may say too much, never too little.** The difference is open first only when the human dealt with this file by itself in the last answer, and the disk holds what the round shows. Dealt with means an `ok` for the file, or a `change` or `remark` on it or on a line of it; a comment on the whole change is about no file. Else the whole change is open first: the file was covered only by `rest ok` or by a verdict for the whole round, the disk holds something else, or an earlier answer was signed and the last one is not.
  - The page says what is true of the rest, whatever is open: "You asked for a change here in round 1; the rest of this file is not approved yet", "You wrote a remark here in round 1; the rest of this file was approved only by 'rest ok', in round 1", "This file was approved only by 'rest ok', in round 1". An approval that was kept counts as it was given. After an `ok` for the file nothing is said. (An answer from before `rest ok` was recorded per file cannot say it either, so there such a file counts as approved by itself.)
  - The page and the terminal say how the last answer was given: by file or for the whole round, and signed or not.
  - A file that is not in the round any more is listed below the others. It is called back as it was only when the disk holds what was there before the change. Else (git ignores it now, the given head leaves it out, git was told not to look at it) it is "not in this round, and not as before the change", under "What you should know", in the terminal, in the package and in the window that signs. It stops no answer.
  - `ok` approves the whole file as it is now, not the difference, and the page says so. The signature names the same as before: the files, the package and the whole diff.
  - A comment has the line of the file as it is now, so it stands at the same line in both views, and above the change where that line is not in view.
- **Two windows (Q14, proposed; the owner can still change it):** the dashboard keeps its one address and takes no answer itself. "Sign" opens a window on a random free port, on both loopback addresses, for one answer and at most ten minutes. That window is ours for certain, so it shows again what counts: the question, the whole answer, how many files are approved and by which words, every comment, and the text that is signed. The passkey is asked there, and the signature counts only from the address of that window.
- **Asking for a window is not an answer.** Any program may ask; it gets a window and nothing more. At most a few are open at once, each says which session it is for, and one that was closed or used up is gone.
- **The same way through the gate** (FR-001): the window calls what `--sign` in a terminal calls, with all its checks, and looks at everything again after the signature. The record says `passkey` and keeps the text and the signature; the check of a stored passkey signature works from now on, against the address that is in the record.
- **After the answer** the window says what was recorded and what happens next. The agent in the chat does not notice by itself: the page says so and gives the words to send there. The queue and the list of parts change at once.
- **020 changes with it:** FR-021 and FR-022 there allow the request for a window, and the marks of `later`. The page saved as a file has no server and shows the commands only.

### Decisions made while building step 3

- **One way for the terminal, the chat and the window.** `Steps.answerGate` and `ReviewCli.answerReview` do an answer; the only thing they are given is how to sign. Before a window opens the same command runs up to the signature, gets none and stores nothing. So what it would refuse is refused before anybody signs, and the window shows the text it would have signed. After the signature it runs again from the start. What changed meanwhile makes another text, and that is refused with the lines, and for a gate with the files.
- **The window is a server of its own** with a random port (20000 to 65535) on both loopback addresses, for one answer. It takes requests only as `localhost`, and a signature only with its own origin. Ten minutes as for the terminal; four at once; closed after three minutes without a sign of its page. When all four are taken, a new answer gets the place of the window that nobody has looked at for 90 seconds: first one whose page was never opened, else the one seen longest ago. A browser wakes a page in the background once a minute at most, so a window the human left for another tab is not taken. When all four are in use, the request is refused and names their sessions; a window never takes the place of one that is in use, also not for the same round, or a program could close the window the human is reading. The answer runs on its own thread, so the dashboard goes on.
- **A signature that is wrong in itself uses nothing up.** It is refused and the window stays, or any program could close the window of the human by sending rubbish.
- **When two windows are open** for one round or gate, the first answer counts, and the other window is refused with "answered already". The same when the human answers in the chat meanwhile, or when the round is replaced.
- **When another command holds the session**, the signature is not used up: the window says so and takes another one. When the answer is recorded but the engine did not go on, the window says both.
- **When the dashboard ends**, it waits for an answer that is being stored and closes the other windows. The first Ctrl+C says that it waits, the second one ends the process at once. The record is written before the verdict or the ledger, so when the process ends between the two, the item still waits, and the next answer replaces that record. `verdict.json` and a record get their name only when all of the file is written, so a cut leaves no half answer that closes the round. When the process ends after the ledger and before the run of the gate is closed, `reins step next` takes the verdict from the ledger and goes on, but only when it counts for certain: the ledger and the card are of the same run, the card was not given out again after the answer, the gate is in no loop or fan-out, and an answer that was signed has a record with a valid signature, at the gate of a review one that names the package of the newest round. Else the gate is shown again, and `step next` says why. The page of such a window says that it is gone and where to look whether the answer was recorded.
- **What was on screen is bound to the answer.** The page gets one hash over the list of files and the package and the diff (for a gate over the question and its files) and sends it with the answer; when it is another one now, no window opens. The diff of a round has no recorded hash before the answer, so this ties what was read to the hash that is signed.
- **Given out by number.** The change of a file is cut out of `diff.patch` by the name in its header, the odd ways of git to write a name included. The diff is read once: the change is cut from the bytes whose hash was compared. The package of a round is made with fixed prefixes and without `textconv`, whatever the git settings of the human say. A change is given out only while the file is what the package showed, by the check that keeps an approval (step 1), and a file of a gate only when the bytes that go out have the recorded hash. Over 400,000 characters, or binary, it is named and not shown.
- **The comparison with the last answer is made once, by `review open`,** of what the two packages showed: the base of each file and its change, then and now. Whether a file is as it was, only the disk says. It lies in the round as `since.patch` and `since.json`. The last line of the package names the hash of `since.json`, which names that of `since.patch`; a signature names the package, so it covers the comparison without a new line, and one that was altered alone is not shown.
  - The last answer is the newest one of this engine run, by file or for the whole round; rounds nobody answered are passed over. When the newest answer does not count (its signature is not valid), nothing is compared, since such a round takes over nothing. When that answer is signed, only records with a valid signature say which diff it was about.
  - It belongs to one answer: round and hash of the verdict are kept with it. When another answer is the last one now, or that one was altered, it is not shown, and the page says to open the review again.
  - Nothing is compared, and it is said why, when a repository starts at another commit or lies at another place, when the diff of that round is gone or is not the one the record of the answer names, and when there is no such record. The whole change is shown then.
  - A file made again from its base and its change must have the hash git wrote into the diff, and so must both sides of the difference that comes out, else it is not shown: a file that is no UTF-8 text would else look unchanged, and an attribute of the person (`* text=auto`) would hide changed line ends. The attributes of the person and of the system do not count there. A binary file, a submodule and a file above the size limit say what they are.
  - Whether a file was renamed is what git takes for likely (half of the lines the same), so the page says "or renamed to", and both files keep their own answer.
- **The whole change goes through git's attributes and filters,** as a commit would: line ends that git changes on the way in are not in it, and with `-diff` git shows no line of a file. The package counts and names every file of the change, also such a one, a binary one, an empty one and one of which only the mode changed, with and without a repo table. When the disk holds other bytes than git shows, the comparison says so, except where all line ends are those of Windows. `diff.relative` and replaced commits (`git replace`) change nothing, and `core.checkStat` and `core.trustctime` of a repository do not let git take a changed file for unchanged by its size and time. Neither do the variables of git that `reins` finds when it starts, such as `GIT_DIR`, `GIT_DIFF_OPTS`, `GIT_ATTR_SOURCE`, `GIT_CONFIG_PARAMETERS` or `GIT_CONFIG_COUNT`: one list, taken away from every git call. Of the settings given with `GIT_CONFIG_COUNT` only those stay that cannot hide a line: `safe.directory`, which a container needs, and `core.autocrlf` and `core.eol`, without which every file with other line ends on disk would count as changed. `core.fileMode` can hide a changed mode and `core.excludesFile` a whole new file: they are left out, and the refusal that can come of it names them and says that the human sets them in a config file of git. The hook of git keeps what git gives it, and calls that write or go to a server (`git worktree add`, the fetch of a vendored module) keep the settings of the person.
- **What git was told not to look at** (`skip-worktree`, `assume-unchanged`) and what holds something else on disk than git has is named from the first round on: in the package, in the list, on the page, at the gate and in the window that signs. With a repo table a mark that was set before the round stops no answer, since the package shows what is committed and a push brings nothing else. After a mark that is set later the package still shows what the disk held, so a commit of such a file stops the approval and the gate, as any other commit of something else does. Without one a file of the package must hold on disk what is committed, as before, so the mark has to go or the file has to be put back.
- **Text only.** The page draws every line as text. A sign that cannot be seen (control signs, changes of the writing direction, blanks that are none, fillers, variation selectors) is shown by its number, the same ones as in the signed text; a list that both sides are tested against holds them together. So an emoji made of several signs shows the number of its joiner. Added and removed lines have a sign and a word for a screen reader beside the colour.
- **A comment stands at a line of the file as it is now.** A removed line has no number there, so it cannot be chosen; the line beside it or the whole file can.
- **The draft** is in localStorage by workspace, session and round, for 30 days. A comment is in it from its first letter. When what is shown changed, the approvals are taken out and the page says so; the comments stay. All tabs share the one draft: a change is made to what the browser holds at that moment, and the other tabs show it. Only the human changes or deletes a draft, with one exception: it goes when the round holds this very answer. When somebody else answered the round, or a new round came, the draft stays and is shown as not sent, with its text to copy, also on the page of the next round. The storage belongs to the address, so `reins dashboard --serve` now takes the port that was kept with the first passkey. That is all that port is for: signatures are made at the port of a window (this changes FR-020 and "The address" of step 2).
- **The window signs what it shows:** the page makes the hash from the text on screen and is not given one. It shows how many files were approved one by one, how many only by `rest ok`, and how many before.
- **`rest ok` is signed and recorded per file:** `approved 2 (rest ok) src/b.cs` in the signed text, `"rest": true` at the file in the record and in the verdict, in the terminal and in the window. An answer from before has no such mark, so its lines are made as they were then, and its signature stays valid; that `rest ok` is not known of it is not made up.
- **The words for the chat** come from the tool, not from the page. After an approved review there are none, because the gate comes next and is answered by the human.
- **The stored signature of a passkey** is checked with the text, the public key and the origin of the record, which must be `http://localhost:<port>`. Not checked again: the store of a key that is no longer in the list, and the counter beyond "not higher than the list ever saw". Both were checked when the answer was taken.
- **`repair` does not run for a signed answer.** It writes the state of the session before the human has said anything, and asking for a window must store nothing.
- **Known limit:** a program that alters `package.md`, `since.json` and `since.patch` together before the human signs is not noticed: the hashes then fit each other, and the signature names the altered package. The whole change is not touched by that.
- **Known limit:** in the first round nothing says that git changes line ends on the way in, so that the diff shows other ones than the disk holds; from the second round on the comparison says it. What goes out is what the diff shows.
- **Known limit:** the settings and the attributes the person has for all repositories (`core.attributesFile`, `core.excludesFile`) count in the whole change. With `-diff` there a text file has no line in the diff: it is named as one, and must be read by itself. A file that is ignored there is in no round. A program that starts `reins` with another `HOME`, `XDG_CONFIG_HOME` or `GIT_CONFIG_GLOBAL` can bring such settings.
- **Known limit:** what the disk held for the comparison is what it held when the round was opened.
- **Known limit:** the page at the kept address can still be another program's (step 2). It can ask for a window with another answer than the human gave. The window shows what will be signed; a human who does not read it signs that.
- **Known limit:** a program that keeps four pages alive holds all four windows, and then no answer can be signed in the dashboard. The refusal names the sessions and the command for a terminal, which stays open.
- **Known limit:** a passkey belongs to `localhost`, so a page of any program on this computer can ask for it, and the human who confirms cannot tell the ports apart. The window refuses a signature from another port. But a record that is written into the store by hand, with such a signature and the port it was made at, reads as valid.
- **Known limit:** Ctrl+C in a terminal also reaches the programs `reins` has started. When `git` or the engine is ended by it while an answer is being stored, the answer is refused, or it is recorded and the run did not go on; the window says which. This follows from how a terminal works and was not tried.
- **Known limit:** at the gate of a review an answer without a signature is not taken over from the ledger after such a cut, since the ledger does not say for which round it was; the gate is shown again.
- **Known limit:** on a file system without hard links (such as exFAT) `verdict.json` is written in place: the first answer still counts, but a cut can leave half a file.
- **Known limit:** when the browser refuses to store a draft in one tab, that tab keeps its own copy and says so. When storing works again, its next change can replace what another tab wrote meanwhile.
- **Known limit:** a page cannot see that a file was changed on disk before it asks: the list goes on showing it. "Show the change" and "Sign" say so.
- **Known limit:** a review that has no list of files gets its verdict in a terminal or the chat as before, and temporary workspaces are not in the queue, so they have no link to an answer.

## Step 4a: marks, destructive operations and `unread` (decisions, 2026-12-26; built, see "Decisions made while building the marks" and "Decisions made while building `unread`"; Q15 to Q17 are open for the owner)

This part covers FR-028, FR-029 and FR-034 without its questions, which come with the pattern of haste (FR-030).

### What a mark is

- **A mark belongs to a file of a round:** a kind, a reason in words, the first line that shows it and how many there are, and who set it: `reins`, a rule of the human, the reviewer's finding, or an agent. Kinds: `business logic`, `structure`, `money`, `access`, `migration`, `finding`, `destructive`. A file can have several.
- **One detection.** The names that look like secrets, keys or access, and the protected areas, are found today only for the summary on the gate card (`[tool]` items); the list the human answers does not show them. They become marks, and the summary takes them from there. The other `[tool]` items (no test changed, a lesson, a rejected point) stay text: they are hints, not marks.
- **An agent marks with its handoff:** `marks: [{file, kind, why}]` of an implement card, at most 5 for each card and only files of the change. There is no command for it. More are refused, because an agent that marks everything makes the marks worthless and the answer long. `must_verify` stays as it is: its lines name no file.
- **A finding marks its file** when it is a `blocker` or a `major` and the human has not rejected it in triage. A finding that comes after the answer opens nothing again; the gate card shows it as today.
- **No mark is no promise.** The list says once, above the files: "not marked: no rule found anything; that does not say it is safe". A file that is binary, or too large to be compared, is looked at by its name only, and the list says so.
- **What the change holds, not what an agent runs.** `git push --force` or a `DROP` that an agent types in its shell is in no package. The guards of the shell are for that.

### The rules of `reins`

- **What counts is an added line** of a program, a script or a configuration, that is no comment. Lines in tests and in documents do not count. Of 17 files with a recursive deletion in the trial below 15 were tests, and the other 2 only spoke about it.

| Kind | Evidence |
|---|---|
| `access` | the name of a key file or `.env`; a whole word in a path of code (`auth`, `secrets`, `credentials`, `password`, `passkey`, `permissions`, `signing`, `keys`), so no longer `author`; a protected area; a line with `chmod`, `chown`, `icacls`, `GRANT`, `REVOKE` or the same call in code; a build or release script of the server (`.github/workflows/`) |
| `structure` | a new project file; a dependency that is new or has another version, by comparing the two files and not by a line |
| `migration` | a program or an SQL file in a folder `migrations`. The folder alone is no evidence: here it holds the version list of `reins` |
| `destructive` | `DROP`, `TRUNCATE`, `DELETE` or `UPDATE` without `WHERE` in the same statement, the same calls of a migration library; a table replaced (`CREATE OR REPLACE TABLE`), a `MERGE` that deletes, a user or a role dropped; a call that deletes all rows (`deleteMany({})`); a recursive deletion by its known command or call, unless all it names is in the temporary folder of the system (`/tmp/…`, `$TMPDIR`, `mktemp`); a git history rewritten or force-pushed, a branch of the server deleted, also as a list of arguments; settings whose file name says production |
| `finding` | see above |
| `business logic`, `money` | no rule: a word does not tell it. They come from the human's rules, a finding or an agent |

- **The trial:** the last 100 commits of this repository without merges, 1418 changed files, with a script outside the repository. A commit stands in for a round.

| Rule | Files marked | By reading them |
|---|---|---|
| whole words in the path (`access`) | 23 (1.6 %) | 20 right |
| protected area | 10 (0.7 %) | 0 right, all in one commit that renamed a command |
| build and release scripts | 4 (0.3 %) | 4 right |
| rights changed by a line | 2 (0.1 %) | 1 right |
| git history | 1 (0.1 %) | right |
| new project, dependency | 1 each, the same file | right |
| SQL, migrations, key files, recursive deletion by its known command, production settings | 0 | nothing here to find, or not found |
| **together** | **40 files (2.8 %) in 19 commits** | **26 right, 14 wrong; without that one commit 28 marked, 25 right** |

- **Tried and left out:** paths with `contracts/` (38 files, all of them documents; a rule of the human can name the one that counts); words for money in code (7 files, all of them the price list of the token count); any file in a folder `migrations` (8, all wrong); deletion by the name of a function such as `deleteTree` (7 files, 2 right; it was written after the misses were seen).
- **What the rules miss is the larger number.** 81 of the 100 commits have no mark. Among them are the one that decides what can be approved at all (23 files) and the largest one (74 files, 9241 new lines). The hooks that hold agents back changed in 13 commits and were never marked. The code that deletes the copy of a workspace was found by its two `update-ref -d`, not by its ten lines that delete folders; the code that deletes a key of the human was marked for `access` and not as destructive. Whoever wants these marked must write a rule.
- **Not measured:** this repository has no database. The rules for SQL and migrations are to be tried on one that has before they ship.

### The human's rules

- **They are a list `review.marks` in `pipeline.manifest.json`,** not a file of their own: the settings of the human are there already, and it is a protected area, so a card that changes it is refused unless the human accepts it.

  ```json
  "review": { "marks": [
    { "files": "src/Billing/**", "kind": "money", "why": "invoices" },
    { "files": "src/**", "text": "deleteTree", "kind": "destructive", "why": "deletes folders for good" },
    { "files": "specs/**", "kind": "structure", "off": true, "why": "documents" } ] }
  ```

  `text` is a plain text that an added line must hold, no pattern language. Folders alone are not enough: the trial shows that what deletes something here is a function of the project. `off` takes a mark of `reins` of that kind away, never a `destructive` one, a finding or a mark of an agent; the list says how many marks were taken away and by which rule.
- **They count as they were at the start of the first round of this engine run,** also when a later package starts at another commit. Otherwise a change by an agent would work one verdict for the whole round later. A change of `review.marks` is marked `access` in every round that shows it, until it has an `ok` of its own, and works from the next session on. When the package does not show it, because it was made before this round, the list says so. Any other change of the manifest is not marked for it.
- **Without git in the workspace folder there is no such start,** which is usual with a repo table. Then they count as they are on disk, the list says so, and what holds an agent back is the protected area alone. One list covers all repos; the paths start at the workspace.
- **Rules that mark too much are told:** when more than a third of at least 5 files is marked by the human's rules, `review open` names the rules that did it.
- **For Q12, later:** a rule that `reins` proposed says so in `from` (the code map, its commit, the date). A proposal is only printed; it comes into the list when the human accepts it. So nothing in the list is waiting, and a reader that does not know `from` goes on. The code map knows who calls what and no meaning, so it can propose `structure` and not `money`.

### A destructive operation

- **It is what the change does when it runs or is applied.** This narrows FR-034 in two places. A file removed from the repository is not destructive: it is named "removed; git still has it" and has the marks of its folder. A migration that only adds is a `migration`. Neither goes with `rest ok` when it is marked. Rights are `access`: what is lost is said for data, files, history and production settings.
- **The view says three things, first and in this order,** before the change of the file:
  - what is lost: the text of the rule with the name it found ("the table `orders` and its rows");
  - the way back: "a part named down is there; reins did not check that it undoes this", or the same with the name of a file (`x.down.sql`); "no way back found" when `reins` looked for one and there is none, or when it only refuses, reads or is empty; "not known" when it has no way to look. For settings that were there before: "the settings from before are in git";
  - a copy: always "not known" in this version. `reins` sees no backup.
- **What an agent says about it** stands below, with "says the agent of card X". It never replaces a line of `reins`.
- **No automatic pass:** 018 FR-015 has only a proposed list, which does not name destructive operations. They have to be added there. Nothing passes by itself today; 018 has only its records.

### How a marked file is approved

- **Only by its own `ok`,** from the chat, the terminal and the page. `rest ok` covers the others. The refusal names each marked file with its number and reason, and ends with the line to add: `ok 3 5`. This line stands outside the limit of 20 faults the hook prints.
- **A destructive file is not in that line.** The refusal shows it by itself with what is lost, and the human writes its number. A finished line is what a tired human copies; this is the one place where it must not be the easy way. The page has no button for all marked files.
- **A verdict for the whole round:** `approved` is refused while the round has marked files, in a terminal and with `--arv`; nothing is stored, so the round can still be answered by file. `changes_requested` is taken.
- **An approval that is kept** from an earlier round counts for a marked file only when it was an `ok` of its own. One by `rest ok` is open again, with the reason. When the older answer does not say how, it is kept.
- **Nobody is stopped without a way on:**

| Where | What happens |
|---|---|
| lane `micro`, `spike` | no review round, so no marks and no refusal. A destructive change passes there with a plain `approve`: a gap, see below |
| `--arv` | arv's yes is not enough. One line in the chat or a terminal is needed after it; the refusal gives it |
| a host without our hook, a session without an engine run | the terminal, as today |
| a round opened before the update | its package names no marks: everything as before, and the list says that nobody looked for marks. Its list hash and its signature stay the same |
| a round that cannot be listed by file | the verdict for the whole round is taken, since no other answer is possible; it says that the marks were not answered |
| an older `reins` in the same workspace | it does not know the marks: its `rest ok` and its `approved` for the whole round take in a marked file too, and such an answer counts. So all who answer need the same version. An answer `unread` it reads as not valid, or refuses the gate |
| more than 300 files | the page shows the first 300, so marked files come first |

- **Marked files come first** in the list, the page and the window that signs, `destructive` before the others. The numbers stay as they are.
- **What is signed:** a line of a marked file names its kinds, `approved 3 (marked: access, destructive) src/a.cs`, and the window says "24 approved: 2 marked files, each by its own ok; 22 by rest ok". A file without a mark has the line of today, so older signatures stay valid.
- **How the marks are held.** `marks.json` lies in the round and the package names its hash, as for `since.json`. A finding is written after the package, by an agent that reads the package, so its mark cannot be in there. It is bound by the hash of the list and by the signed line: when a new mark comes after the list was shown, an answer to that list is refused, and the list is shown again. The package does not show the marks of an agent to the reviewer: that would break the rule that the reviewer never sees what the implementer says (017).

### Decisions made while building the marks

- **The section above is what is built, with these differences:**
  - The trial above used a script. The rules as they are built mark 41 of 1385 files (3.0 %) in the 100 commits before this one, before and after the changes of the review below. New against the script is one recursive deletion of a folder.
  - `approved` for the whole round is refused only while a marked file has no `ok` of its own from an earlier round. When every one has it, there is nothing to ask twice.
  - The count "2 marked files, each by its own ok" is about this round. An approval kept from an older answer is not counted there, since that answer does not always say how it was given.
  - The list shows no line to copy. It comes with the refusal, for the marked files that are not destructive.
  - A round that an older `reins` opened has no marks at all, also none by a finding, so its list, its hash and its signature stay as they were. `round.json` says when marks were made (`marks_run`, with the engine run): then a round whose `marks.json` is gone, together with its line in the package, is refused and opened again. Who takes that out of `round.json` too makes it look like an old round; that is the limit of the same account again.
- **What stands over several lines** is found: a program is read as a whole, without its comments, and a hit counts when one of its lines was added, or when the file did not have it so often before. So a line that was moved, inside the file or from another one, counts: git shows it as added, and where it stands decides when it runs.
- **What cannot be seen is said:** a sign that nobody sees is taken out before the rules look, so it cannot split a word. A binary file and one larger than 2 MB are looked at by their name, and the list says so. A statement is read up to 50 000 signs; a `WHERE` that stands later is not seen, so such a statement is marked.
- **A renamed file** is a removed and a new one, as in the package, so all that the new one holds counts as new.
- **A file of SQL** (`.sql`, `.ddl`, `.psql`, `.pgsql`) is read with its texts, its names in quotes, its comments and the bodies in `$$`, so `--` inside a text hides nothing. When it ends inside something that is open, or databases read it differently (`\'`, `a--b`), the rules look a second time at the text as it stands, comments too: there a mark too many is better than one too few. A statement ends where the next one begins, also without `;`: when a line begins with its word and the line before does not go on, and for a `DELETE` or an `UPDATE` also on the same line, at a `SELECT`, `ELSE`, `EXEC` or the like outside of brackets. A text that is handed to `EXEC` or `EXECUTE` runs, wherever that word stands in the line, also one put together with `+` or `||`.
- **The name of what is lost is only shown when it is certain:** as the statement writes it, with its schema, and every one of a list. A name that comes from a variable or is filled in later (`%I`, `${table}`, `:name`), another name for a table (`DELETE o FROM …`), and a statement over several tables show the statement itself. A word like `ADD` or `CONSTRAINT` after a comma is no column. A `DROP` in the part of one column (`ALTER COLUMN x DROP DEFAULT`, `DROP NOT NULL`, `DROP MASKED`) takes a property and not the column, so it is no mark; nor is one inside a text or a name. `DROP UNUSED COLUMNS`, `DROP SYSTEM VERSIONING` (the old versions of the rows go) and every form of `DROP PARTITION` say what they take.
- **What stands between a table and `SET` hides nothing:** an `UPDATE` with a hint (`WITH (TABLOCK)`, `USE INDEX (…)`) or a partition is read like any other, and so is `ALTER TABLE orders DELETE WHERE 1` of ClickHouse. With a `WHERE` that limits it it is no mark, as every `DELETE`.
- **What was found is said, not what it is worth.** That a part named down does what its name says is not checked. When a rule finds more than 2000 places in one file, the list says that not all of it was looked at.
- **Known limits of the rules, by name:** a text of SQL that a `SELECT`, an `INSERT` or another statement hands to a function that runs it (`dblink`, `cron.schedule`), or puts in a variable that is run later (`SELECT @s = '…'; EXEC(@s)`; with `SET` or `DECLARE` it is found); a text of SQL after a pattern of JavaScript with a quote or a `/*` in it (`/'/`, `/[/*]/`): it is read as the begin of a text or a comment, so what follows on that line, or up to the next `*/`, is not seen; `SET UNUSED COLUMN` of Oracle; `DROP VIEW`, `DROP INDEX`, `DROP FUNCTION` and the like, which take no rows; `ALTER` to a smaller type; a `WHERE` that holds for every row in another form than `1 = 1`, `1` or `TRUE` (`WHERE id > 0`, `WHERE 1 = 1 AND 2 = 2`); `deleteMany` with a filter in a variable that is empty; `rm` with a glob or without `-r`, except after `xargs`; a deletion by the tool of a cloud or a cluster (`terraform destroy`, `kubectl delete`), `db.users.drop()` of MongoDB; a variable of a shell that is made in another file; a function of the project that deletes.
- **SQL inside a program** counts when it stands in a string, also in one put together with `+` around a name, or one that goes on in the next line after `\`. A statement made in another way is not found.
- **The rules for SQL, EF Core, Flyway, Rails, Alembic, Prisma, Knex, goose and dbmate were written against small examples only.** They were not tried on a real project with a database.
- **A rule of the human that cannot be read** (another kind, no `files`) is named in the list and in `review open`, and the other rules count.

### `unread`

- **`unread 4 7`** says: not approved, no change asked. **`rest unread`** says it for every file without an answer. Without it the honest answer of somebody who read 2 of 57 files needs 55 numbers and the other one two words. A file with `unread` and `ok`, or `unread` and `change`, is a fault; a remark is allowed. `unread` takes back an approval that was kept.
- **The verdict:** a `change` gives `changes_requested` as today. Without one, a file that is `unread` gives a third verdict, `unread`. The gate, the step after it and `reins review push` ask for `approved`, so they need no new rule, only a text that names the files.
- **"The work goes on" is little, in today's lanes.** After the review gate comes only closeout, one step for all repos. So:
  - with a `change` in the same answer the fix is given out, and the unread files are open in the next round. It names no card for them, and they do not count against the limit of rounds;
  - without one this session waits. The other sessions go on. `step next` says that nothing is to do for an agent, so that it does not open round after round.
- **The same round takes a further answer.** An answer `unread` does not close the round: the next answer replaces it, the files approved before stay approved, with how they were approved, and the record names the one it replaces. A new round is needed only when a file changed. That is an exception to "the first answer counts", for this verdict alone.
- **It comes back:** the queue shows "review round 2: 3 files unread" with how to answer. In a next round the file opens with the whole change and "You have not read this file; you said so in round 1", never with the difference alone.
- **At the gates for spec, plan and tasks there is no `unread` in this version.** The engine goes on only with `approve`, so `unread` would have to be stored as one, and everything after it would be built on a text nobody read. At the final gate the human would then read it when a change costs most. `reins queue later` is the honest word there: the question stays open. The gate says so when somebody writes `unread`.
- **018:** an answer `unread` is recorded as one and is no approval, so it is no evidence.

### Decisions made while building `unread`

- **The comments are carried over.** The next answer to the same round holds the comments of the one before, without those that are there twice. Otherwise "the next answer replaces it" would lose what the human wrote.
- **An approval keeps how it was given,** also when the round goes on: one by `rest ok` stays one, and `ok` for that file makes it one of its own.
- **A verdict for the whole round is refused** while files are unread, also from arv: the human said something of each file, and one word would pass over it.
- **The answer that is replaced must be the one that was read.** The new one names the hash of the old file, and the exchange happens under a lock. When another answer came meanwhile, nothing is stored and the human looks again. `verdict.json` names in `after` the time of the answer it goes on from; both decision records stay, and the older one is named as replaced.
- **In the chat no new list is needed** for the next answer: the numbers of a round do not change.
- **A verdict file with unread files that says `approved` is no verdict.** Nor is one that says `unread` without such a file.
- **`reins review push` refuses while the newest round is `unread`,** also when an earlier round was approved: the human began to look at something newer.
- **An answer without a proof never takes the place of one with a proof** (after the review). In the same round an answer with a signature, or one from the chat, is followed only by another such one. The one without is refused, names the two ways, and stores nothing. Otherwise whoever deletes `verdict.json` could answer for the human. No dead end comes of it: who forgot the passphrase answers in the chat, a host without our hook takes the signature, and a new round takes any answer. An answer without a proof goes on from another one without, as before.
- **What the human said is in the record** (after the second review of step 4a). What was said about a round is decided from the round (`round.json`) and its decision records; `verdict.json` is a copy that must agree. One function gives the record of a round that counts, and the gate, `step next`, `step done`, `review push`, the queue, the hub and the next round all ask it:
  - The records are those that name the package of the round, the number and the session. A `verdict.json` that names another package or round does not count, signed or not.
  - Is one of them validly signed, or could its signature not be checked, only such ones are looked at, and the newest counts. So an older signed answer does not come back when `supersedes` is emptied, and a record without a signature takes no place of a signed one. Within one round the replacing goes by `supersedes` and the time, not by the name of the gate.
  - The copy must agree in the verdict, every file and comment, the way it was given, the attestation and the engine run. Else it does not count, and the round is answered again. The commits of the repos are taken from `round.json` and no longer from the copy, so they need no comparing.
  - **A round is not answered, or answered, or answered and that does not count** (after the third review). One function says which (`ReviewStore.stateOf`), and every reader asks it; no reader takes a missing `verdict.json` for "not answered". A round with a record of an answer does not count when the file is not there, cannot be read, or does not agree. A file that cannot be read does not count without a record too.
  - **Behind a round that does not count nobody looks.** The next round takes over nothing from before it (no approval, no change, no start of the package, no comparison), and says why; `review push` does not go back to an older approval. A round of the limit stays one when its record holds changes. A new package names the round in its notes.
  - **The way out is always named:** `--from-record` after a signed answer; a new round, when a fix was given out or the answer is of an earlier run; else the same round is answered again.
  - A verdict without any record counts at the gate, since an older `reins` wrote some and a record that cannot be written stops nobody. `review push` sends nothing out for it, also not for a verdict from arv: it asks for a new round.
- **An answer without a signature after a signed one of the same round is refused,** now also one from the chat, before it is stored. It would not count. The way out is in the text: the command with `--sign`, or a new round.
- **Nobody is accused.** A file and a record that differ can be a write that failed or an edit. The terminal, the hub and the page say that the two do not agree, what differs, and that the approvals and remarks of the round must be given again. The old file is kept beside it.
- **A signed answer is not given twice.** When the record of a signed answer is there and `verdict.json` is missing, cannot be read or differs, `reins review answer <session> --from-record` makes the file again, with the comments for the agent, and says from which record, of what time and signed with which key. Only from the record that counts, with a valid signature, of this engine run, and while no fix of that round was given out. It is the human's command, as every answer by file. An answer without a signature is not put back: nothing would prove that the record is the human's.
- **`review push` names a key** only for a record that says `approved`.
- **An answer of an earlier engine run closes its round,** an `unread` one too: it is no answer to go on from. The files and comments of it belong to that run, and the queue and the gate ask for `reins review open`.
- **The comments for the agent (`comments.md`) are written under the same lock,** after the check that the answer still fits: a refused answer changes nothing.
- **A remark comes back too:** the list of the next round shows it at its file as "you wrote in round 1", in the terminal and in the chat, until that round has an answer of its own.
- **The page keeps a draft with "the rest is unread"** until the stored answer says the same of every file. A file that is approved there counts as the same only when the draft was made with that on screen.
- **No example names a destructive file.** The list, the gate and the refusal take the first open file that is not destructive, or `ok N`.
- **A `change` goes before `unread`:** the round ends, the fix goes out, and its card names the unread files neither as approved nor as work.

### What it costs the human

Three commits of this repository as rounds. Today `rest ok` for all of it is 3 words in 2 lines, or one click before signing.

| | 16 files, 435 new lines | 24 files, 2344 new lines | 57 files, 5402 new lines |
|---|---|---|---|
| marked by `reins` | 1 | 1 | 2 |
| more to write, or clicks | 2 words, 1 click | 2 words, 1 click | 3 words, 2 clicks |
| new lines in marked files | 2 | 54 | 1757 |
| marked with 6 sample rules of a human too | 1 | 4 | 9 |
| more to write, or clicks | 2 words, 1 click | 5 words, 4 clicks | 10 words, 9 clicks |
| new lines in marked files | 2 | 89 | 2065 |

- Who writes `rest ok` first pays one refused message more. The cost is the reading, not the writing.
- With the sample rules 169 files (11.9 %) are marked in 44 commits, in three commits more than a third of the files. That is about the limit; more rules would make the marks worthless.

### Not in the first version

- Rules for `business logic`, `money` and public contracts by words or folders; deletion by the name of a function; infrastructure files.
- Proposals from the code map (Q12); a command or a page to edit the rules; a list of rules for each repo.
- Marks in the lane `micro`. Later its gate could name them without refusing anything. The lane is chosen for work without data or access, so a mark there says that the lane is wrong.
- `unread` at other gates; the questions about consequences (FR-034); a look for a backup.
- `ok 3-9`: a range approves files without naming them.

### Open for the owner

- **Q15** Is it right that `unread` stops at the review, and the gates for spec, plan and tasks only know `later`?
- **Q16** May a rule of the human take away a `destructive` mark after all, for one text and never for a folder? Proposed: no at first. If the same harmless line is marked again and again, yes, or the mark loses its meaning.
- **Q17** Shall the gate of `micro` name the marks?

## Step 4b: rendered Markdown and diagrams on request (decisions, 2026-12-26; the rendered view is built, see "Decisions made while building the rendered view", and so are the diagrams as files, see "Decisions made while building the diagrams"; drawing in the page is not; Q18 to Q21 are open for the owner)

This part covers FR-036 and FR-035 and answers Q13. Two things are kept apart: a rendered file is another view of what is approved; a diagram is made by an agent, beside it, and is never approved.

### Markdown: what is shown

- **Every `.md` and `.markdown` file** of a review round and of a gate has a switch, not only specs, plans, tasks and docs: of the 350 such files here 105 lie in `core/` and are instructions for agents. A deleted file, one that is no UTF-8 text and one over 400,000 characters have the text only, and the page says why.
- **At a review the change stays first** (FR-036). The switch is "Change" and "Rendered", next to the one for "since the last answer" and "the whole change"; the rendered view marks what the chosen one of these two shows. At a gate, which has no change to show, it is "Text" and "Rendered" (Q18: which one first).
- **The whole file is given out, and only the one the package showed.** Today the page gets only the change, with three lines around it. The new reading takes the bytes from the disk once and gives out exactly these when git's hash for them is the one in the diff of the round; else there is no rendered view, with the reason. The diff of a round names the whole hash for that (`--full-index`). The files of a gate are given out whole already.
- **Nothing of an answer changes:** the same text, the same signature, the same hash of what was on screen. The view is a matter of the page. "OK" says as before that the whole file is approved, and the rendered view says above the text: "You approve the file, not this view of it."

### Blocks, lines and changes

- **A block knows its lines from its source text.** The parser gives every block with the exact text it was made of; together these texts are the file, so counting line ends gives the lines. The page compares the two before it shows anything; when they differ, there is only the text. Tried on the 350 files here (2026-12-26): 8353 blocks, or 22,600 parts a comment can be about, none with a wrong line.
- **A comment goes to the smallest block with lines of its own:** the item of a list, the row of a table, the line of a code block, else the paragraph or heading. The form names the lines and shows how they begin ("Lines 12-14"). One line out of a paragraph is chosen in the text. The answer is `path:12-14` as today, and the comment stands at the same lines in both views. Mouse, keyboard and a small screen work as for a line (step 3).
- **What changed is marked at the block,** with a bar and the word "changed" or "new", never by colour alone. Where lines were removed stands "2 lines removed here", also when nothing is left around them. Each mark leads to these lines in the change. Which words changed is only shown there: one line of this file has up to 1536 characters, so a mark can cover a long paragraph, and the page does not pretend to know better.

### What a rendered text hides, and how it is said

- **It stands in its place, as text:** a comment and any other HTML in a box "HTML, shown as text"; the front matter as it is written; the definition of a link (`[x]: …`), which other programs show nowhere and which can hold a hidden sentence; the words behind the language of a code block.
- **A link is its text and its real target,** both to be read, also when the text looks like another address. It cannot be clicked (Q20). A picture is its description and its address, with "not loaded".
- **Signs nobody sees** are shown by their number, by the same list as in the change, also when they are written as `&#8203;`.
- **What we did not think of is found by comparing.** For each block the page compares the words and numbers of the source with those on screen. When one is missing, the block is shown as text, with the reason. This is not theory: in 4 of the 440 tables here a cell with a `|` in it is cut off at that sign, and in one contract most of a rule is lost that way in any program that follows the rules of GitHub for tables. In the trial 12 of 8177 blocks were shown as text: these 4, and 8 where nothing is lost and the comparison is only careful.
- **Known limit of the trial:** the comparison knows words and numbers. A lost sign (`!`, `-`, `<`) is not noticed; whoever approves an exact condition reads the text.

### Safety of the rendered view

- **No HTML is ever made.** The parser only cuts the text into parts; the page makes its own elements of the kinds it knows and shows everything else as text. So there is no sanitizer that could fail, and `dangerouslySetInnerHTML` stays unused. The library itself says that it does not clean its output; that output is not used.
- **The content policy stays as it is** for Markdown. Nothing in a rendered text loads anything.
- **A text made to break the parser** (thousands of nested quotes) ends in an error the page catches; then there is the text. The largest file here, 241 KB, takes 24 ms to cut and about 75 ms until it is on the screen. What takes long is refused before it is cut, see below.

### Library or own code

| | in the page, small | compressed | packages | licence | lines of a block | known problems |
|---|---|---|---|---|---|---|
| **`marked` 18** | 66 KB | 21 KB | 1 | MIT | from the source text of each block | 4 since 2021, all of them a text that takes all time or memory; one in 2026, in 18.0.0 and 18.0.1 |
| `markdown-it` 15 | 104 KB | 43 KB | 4 | MIT | given for blocks | 9, of them 8 in 2026, the last one three days old; the same kind |
| `mdast-util-from-markdown` with tables | 84 KB | 24 KB | 49 | MIT | given for every part | not looked up for 49 packages |
| `commonmark` | 160 KB | 48 KB | 2 | BSD-2 | given for blocks | no tables, and 157 files here have some |
| `react-markdown` with tables | 167 KB | 51 KB | 73 | MIT | given | not looked up |
| own code | not built | | 0 | | ours | ours, and nobody looks for them |

- **`marked`, only to cut the text,** and our own small part that draws. Measured in the real page with a trial of that part: 434,936 bytes become 504,786 (16 % more), compressed 125,066 become 147,351. As built it has 519,341 bytes, compressed 151,210. It stays one file.
- **Own code is refused** although less would be loaded: a parser of ours would read some text in another way than VS Code and GitHub do, and that difference is the danger here, not the size.
- **From `arv`** come the idea and the hostile cases of its tests. Its code makes HTML as text and has no lines, so it does not fit.
- The version is fixed, at least 18.0.2, and none that is only days old. `npm audit` runs with the other checks before a release.

### Mermaid: what it costs and what went wrong

- **Size,** built and made small (compressed): all kinds of diagram 2630 KB (938 KB), only flowchart 694 KB (257 KB), flowchart, sequence, state and tables 902 KB (326 KB). The page today has 435 KB (125 KB). These four kinds are 68 of the 70 diagrams in this repository.
- **Its known problems:** 14 advisories of the project itself, 9 of them in 2026.

| Kind | Which | What helps |
|---|---|---|
| a script runs in the page | CVE-2025-54881 (label of a sequence diagram), CVE-2025-54880 (icon of an architecture diagram), both critical and with the default settings; CVE-2021-43861; CVE-2024-45801 in the sanitizer it brought along | not to put its result into the page |
| style or HTML that leaves the diagram | CVE-2026-41148, 41149, 41159, 50159; CVE-2022-31108 | the same |
| objects of the page altered | CVE-2026-71437, 71438 | to run it apart from the page |
| it never ends | CVE-2026-41150, 71436, 71439 | to run it where it can be stopped. The project counts this as no security problem |
| the diagram loads an address | no advisory: its security page says it is allowed, except with `stricter` | `stricter`, and a picture that cannot load |

- **Version 13 is another program:** released on 2026-12-16, it makes the drawing without a browser, escapes every value itself and has no sanitizer. HTML in labels and clicks exist only as extra packages. None of the 14 advisories names version 12 or 13; for one that is ten days old that proves nothing, and the project calls drawing without a browser "beta". The setting `sandbox`, which older advisories recommend, does not exist in it any more.

### Mermaid: the ways compared

| | For | Against |
|---|---|---|
| **(a) in the page itself** | works in the saved page too | the page is one file, so nothing can be left out until it is needed: 435 KB become 1336 KB, or about 870 KB when it is packed inside; every window that signs would carry it |
| **(b) a file of its own that the dashboard serves,** fetched when a diagram is shown | the page stays small; nothing runs until the human asks | a second file to ship; the saved page shows the source only |
| **(c) a picture made beforehand** on the agent's computer | nothing to run in the page | needs Node and 37 MB of packages, or a whole browser with the older tool. And nobody can see whether the picture belongs to the source next to it |
| **(d) the source and an editor** | nothing to build or to trust; the owner's way for now. VS Code draws Mermaid without an extension since 1.121 (May 2026) | another program next to the answer; its rules are not ours, see the limits |
| **(e) a small drawing of our own** | no library | 61 of the 70 diagrams are flowcharts, and these need the hard part, the layout. A second reading of the language would show something else than VS Code does |

- **Decision: (d) first, then (b).** With (d) come the request, the file and all that is said about it, which (b) needs too.
- **How (b) is done,** tried in Chromium 156 with the policy of the dashboard:
  - The page fetches the file from its own server and starts it as a worker, apart from the page. After 5 seconds it is stopped; an endless one was stopped. The four kinds and a text in Ukrainian took about 90 to 170 ms each, with the start.
  - The result is shown as a picture (`<img>` with the drawing inside), never as part of the page. A hostile drawing with scripts, styles and pictures in it ran and loaded nothing. The price: no links in it, and its text cannot be selected, so the source stands below it, for a screen reader too.
  - `securityLevel: stricter`, no extra packages, only the four kinds, at most 20,000 characters. The text of a diagram cannot change these settings. Another kind, or one that fails, shows its source with the reason.
  - The content policy gets one more line, `worker-src blob:`, in the page and in the server. Without it the browser refuses the worker.
  - **What is left:** the worker may ask the server of the dashboard, which was tried, but no other one. So `fetch` and its like are taken away in the worker before the library starts. A fault in the library could then only draw a wrong picture.

### How a diagram is asked for

- **Only on request.** No agent draws one by itself, and no gate waits for one.
- **In the chat:** "show 3 as a diagram: what a deletion takes with it". The agent of the chat runs `reins review diagram <session> 3 5:20-60 "what a deletion takes with it"`; without numbers it is about the whole round, or about the files of the open gate.
- **On the page:** at a file, at chosen lines, and at a destructive mark a button gives these words to copy into the chat. The dashboard starts no agent, as in step 3.
- **In a terminal** the same command prepares the request and prints the words for the chat, since there is no agent in a terminal.
- **It is no answer.** The words do not begin with `review`, and nothing is recorded as approved or read. A draft stays.

### Who draws, and from what

- **One agent, fresh, for one diagram.** Not the one that made the change, since it would draw what it meant, and not the reviewer, whose package must stay without other voices. The command prints the text to hand over, as `reins setup style` does; it is no card of the run, so it changes no step, no attempt and no limit. The rule of the coordinator that it hands over only cards gets this one exception.
- **Its role is `architect`, with the tier `strong`** (Q21): it already has to draw in Mermaid, and a wrong diagram is worse than none.
- **It reads** the change as the round shows it, the whole files that are named, and what these call in the same workspace. Nothing from outside, no findings, no handoff of the agent that made the change. It writes one file.
- **Its limits:** one kind out of the four, at most 20 parts. When that is not enough, it says what it left out. When it cannot tell from the code, it says so and draws nothing.
- **What it costs** is the tokens of one agent that reads a few files. That is not measured, and the usage page does not count it (see the limits of what was built).

### The file, and what is said about it

- **It lies in `_code_agent/<session>/diagrams/`,** not committed: `3-orders-delete.md` for the human, and `3.json` with what the tool wrote down when it was asked for: the request, the round, the base commit, each file with its hash as the package showed it, the time. This changes FR-035, which wanted nothing in `reins` but the files. An agent that writes hashes by hand gets them wrong, and then "out of date" is worth nothing.
- **The head of the file says it in words,** in any editor: "Drawn by an agent on 2026-12-26 for round 3, from `src/orders.ts`, `db/schema.sql`. Nobody checked it. It is no part of what you approve. Whether it is still right: `reins review diagram <session>`."
- **Below the diagram stand two lists of the agent:** each part with its file and line, and what was left out. `reins` looks whether each place exists and shows the line that stands there next to it, so the human compares the box with the code and not with a sentence about it. A place that does not exist is named first.
- **What `reins` says of it:** "3 of 8 places do not exist", "out of date: src/orders.ts changed after it", or "their text is as it was; changed modes and line ends are not looked at". Never "right" or "checked".
- **Out of date** is found by the hash of each file it was drawn from, against the disk, each time it is listed. It stays readable, with that word at its top in the page and in the terminal; it is not drawn again by itself. A changed file that it did not name is not noticed.
- **It is in no package,** no hash, no signature and no list of files. A comment cannot be made on it, only on the line a part names. It does not count as having read anything, now or for the pattern of haste (FR-030).
- **A `mermaid` block inside a spec or a plan is something else:** it is text of a file that is approved. It is shown as its source; with (b) also as a picture, with the words "drawn from the text below; you approve the text".

### Not in the first version

- Changed words inside a rendered block; two rendered versions side by side; a table of contents.
- Links that can be clicked, pictures from the repository, formulas; footnotes are shown as they are written.
- Rendered text in the window that signs, or in the terminal.
- A diagram that is made without being asked for, one before and one after next to each other, zoom, other kinds than the four.
- A check whether the text of a diagram is valid Mermaid: `reins` has no parser for it, so with (d) a fault is seen only in the editor.

### Limits

- **A rendered text reads better than it is exact.** That is its use and its danger, so the change stays first at a review.
- **VS Code follows its own rules.** With its standard setting its preview loads pictures over `https`, and it draws with Mermaid 12, not 13. So a file of an agent that is opened there can tell a server that it was opened.
- **An agent of the same account** can alter a diagram and what was written down about it. It is no proof, so nothing hangs on it.
- **That each named line exists does not say that the arrow between two of them is right.** Only reading the code does.
- **A message in the chat after an answer to a gate** withdraws that answer, as today. So a diagram is asked for before answering.

### The order of building

1. **The rendered view at a gate.** The smallest useful part: specs, plans and task lists are read there, the page has their whole text already, and nothing in `reins` changes. With it the boxes for what is hidden, the comparison of the words, and the safety cases.
2. **The rendered view at a review:** the whole file from the server, the marks for what changed, comments from a block.
3. **Diagrams as files:** the command, the two files, the list with "out of date" in the terminal and on the page, the words to copy, the texts for the agents. Built.
4. **Drawing in the page (b),** for diagrams and for the `mermaid` blocks of a rendered file.

### Open for the owner

- **Q18** Which view is first at a gate? Proposed: "Rendered". There is no change it could cover, and what it does not show is said. At a review the change stays first.
- **Q19** Is the drawing in the page wanted, or is VS Code enough? Proposed: yes, as the last part, and not before Mermaid 13 has been out for some weeks. This closes Q13.
- **Q20** May a link in a rendered text be clicked? Proposed: no. The address stands there to be read and copied; a click sends to a server whatever an agent wrote into the address.
- **Q21** May a diagram cost a `strong` model? Proposed: yes, because it is only made on request. With `simple` it would be cheaper, and more often wrong.

### Decisions made while building the rendered view

Q18 and Q20 are built as proposed, as working decisions; the owner has not confirmed them.

- **No sign is gone without a trace, not only no word and no number.** This replaces the comparison above. Each part comes with the source it was cut from. It is drawn only when that source is what is shown plus the signs that are Markdown at exactly that place, and these are seen as what they make: bold, struck out, a heading, a code box, a table, the line under a link's text. What is not explained is shown as it is written: a whole block with the reason, a few signs in a line without a word. In the 350 Markdown files here no block has to be shown that way. The four cut cells were faults of the documents and are corrected; a test now finds such rows.
- **Emphasis must be plain.** `*`, `_` and `~` stand in patterns and names too, and there every program that renders Markdown swallows them: `(*.md|*.txt)`, `src/**/*.ts`, `~/.ssh:~/.aws`, `__init__.py`, `SELECT *, count(*)`. A first version of this view did so as well, and its test left these signs out of the comparison. Now:
  - They are emphasis only where the signs around them and the text between them say so: before it a blank, an opening bracket or a quotation mark; after it a blank or the end of a sentence; and the text begins with a word and not with `.`, `/`, `)` and the like. `**/speckit.plan**` and `**.NET 8+**` are bold. A single `~` is never emphasis, and a name such as `__init__` is none.
  - Everywhere else they are shown as they are written.
  - No rule can tell `*old and new*` from two patterns. So emphasis of one sign is drawn slanted and shows its signs, pale. So do `__`, and `**` around a text that begins with one of `/ . - + # $ @ % = < >` or ends with `/`: `**/backup**`, `**kwargs, x/**` and `LIKE '__x' OR LIKE 'y__'` keep theirs. What is left: `**` around other text is bold, and `~~` struck out, without their signs.
  - In the 350 files 1 place is shown as written because of this, `__init__`, rightly. In the reference of the commands there were 3 more; its generator now puts patterns and `<placeholders>` in code, because every other program lost them too.
- **A backslash that takes the meaning from a sign is shown,** pale, before the sign: `- \[ ] T002` does not look like a task, and `\*` not like `*`. So is the one that ends a line, and the one of `\|` in a table.
- **Shown as written on purpose too:** every entity but `&lt;`, `&gt;`, `&amp;`, `&quot;` and `&apos;`; an address that stands in the text as it is; what is nested more than 8 blocks deep.
- **A whole hash, or no rendered view.** The diffs of rounds named 7 signs of git's hash, and two texts with the same 7 are found in half a minute. Now they name all 40. A round of before keeps its answer, its record and its signature; its files have no rendered view, with the reason. A file without lines (a picture) is called "not changed" only by the whole hash.
- **No rendered view at all, with the reason:** line ends that are not all the same or a U+000D by itself, a file that is no UTF-8 text, more than 10,000 parts, and a text whose parts together are not the file. Also a text the library needs long for: from each sign of emphasis it looks to the end of the paragraph, so 100 KB of `a_*b` took 40 seconds. The signs of each paragraph are counted before it is cut, times the length of the paragraph; above 20 million there is only the text. The dearest document here has 7 million. Some thousand mixtures of signs, each as long as a file can be, stay near one second.
- **A mark for every changed line.** One that shows nothing when it is rendered (a blank line, the end of a code block) is named: "Line 3 changed; rendered it shows nothing". Where fewer lines came than went it says so: "3 lines are 1 line now". When all of the file is new, that is said once, and not at each part.
- **The file on disk may have Windows line ends the repository does not have,** by a setting of git. Then it is given out without them, as it is in the diff. Where another setting changes more than that, git's hash is another one and there is no rendered view.
- **With the keyboard** all parts are one stop of the tab key, as the lines are; from a part the tab key goes on to its marks.
- **A code block that is never closed** says how far it goes: to the end of the file, or to the end of the list or the quote it stands in.
- **The licences of the packages in the page stand at its end as a comment,** taken from the packages at each build. The page is the copy that people get, also when they save it. A package without a licence file stops the build.
- **The changes have a hash of their own,** next to the one for the answer (after a trial, 2026-12-26). It stands for the numbers, the names, the diff and the comparison with the last answer. An answer that is stored does not alter it, so an open page asks for no change again. What is signed is bound to the first hash, as before.
- **An item of the queue is as old as its round,** also after `rest unread`: an answer that leaves files open does not put it behind newer ones.
- **A gate says which files it does not list.** The files of a gate are those its card names. When a step since the last answered gate handed over another one, the page names it with its step, below the list. Not only the step right before: at the gate for the plan that is the assessment of the owner, and the plan comes from the one before. A folder is not named when all its files are in the list. When the record of a step cannot be read, the page says so, since files of it may be missing. It is a notice; the answer, the signature and what it names stay the same.
- **Limits.** Several blanks in a row are one, but not in code. A heading with a line of `=` or `-` below it is one only up to 50 lines. How far a line of a code block inside a list is indented can be shown with blanks in place of tabs.

### Decisions made while building the diagrams

Q21 is built as proposed (`strong`), as a working decision; the owner has not confirmed it.

- **What it is about when nobody says it:** the gate that waits, else the newest round; the gate of the review stands for the round. When more than one gate waits, the command asks for `--gate`. `--round N` and `--gate ID` say it. Numbers are those of the round or of the gate; `3:20-60` are lines of file 3.
- **The text is taken as it is, in one line and up to 500 signs.** One with something like a secret is refused and nothing is written, since it goes into a file and to an agent.
- **`<n>.json` is written once and never again.** Its number follows the last request and is none that a file in the folder has already, so a stray file blocks nothing; what stops the write is a reason and no exception. The hash of a file of a round is git's own from the diff, that of a file of a gate the one a signature names. When a file is another one already at the request, `reins` says so at once. A file above the workspace is left out and always named, also when its number was given.
- **In the text to hand over the names of files and the words of the human are data:** written as JSON, in one line, with every sign that would hide or break the line by its number, and the text says once that they are no instruction. In the head of the diagram the names stand in backticks, so none becomes a link.
- **The text to hand over has a mark** like the one of a card, `[reins:…]`. No card has it, so the tokens of this agent are never counted to a card that is at work at the same time.
- **The form is checked when the diagrams are listed, not when one arrives:** the name `<n>-<short-name>.md`, at most 64 KB of text, the words "Nobody checked it", one closed `mermaid` block of one of the four kinds that begins with three backticks at the start of its line, no other block, 1 to 20 parts each with a file and a line, both lists. What breaks it is named, and the rest is still shown. With two files for one number none is read. A link is not followed, for the file, the folder and a place.
- **A line stands beside a part only when git tracks its file, or when the request names it or its round shows it and git does not ignore it.** Never of a file below `.git/` or `_code_agent/`, of one whose name is one for secrets (`.env`, also when git tracks it) or that holds something like a secret; the reason stands there instead. So an altered request shows no more than the human would look at in the change. A diagram that holds something like a secret itself is not shown at all.
- **A warning stands before the command that opens the file for whatever leaves the plain form.** Mermaid has too many ways to load a picture, take a click or change its settings to list the bad ones. So `reins` knows the plain statements of the four kinds (boxes with text, arrows, labels, groups, participants, notes, simple styles) and names everything else: "opens addresses or holds HTML" for the signs it can name (`//`, `www.`, `url(`, `javascript:` and the like, `click`, `link`, `<` before a letter, an entity, `%%{`, front matter), and "holds something `reins` does not know" with the line for the rest (`@{`, a backslash, a backtick, a sign nobody sees, a second block). Outside the block only the head and the two lists are plain, without links and addresses. A carriage return alone ends a line, as in an editor. Of the 126 diagrams in the Markdown files here 11 get a warning: 3 hold HTML, 7 are of another kind and one is harmless. It is a warning and no filter, and a harmless diagram can get one.
- **A second look knows no statements at all,** since the parsers of Mermaid read notes and quotes in their own way, and `reins` does not follow them. In the whole file, with every blank, line end and hidden sign taken out, each of these gives the warning, whatever stands around it: `http:`, `https:`, `ftp:`, `file:`, `data:`, `javascript:`, `vscode:`, `command:`, `//`, `url(`, `image(`, `image-set(`, `src(`, `@import`, `%%{`, a backslash; and `classDef`, `style` or `linkStyle` with a `(` or a quote behind it on the line. So a message to a box named `Data` or `File` gets one too. The colons the list of parts itself asks for do not count.
- **"Their text is as it was"** is said of the text only: a changed mode is not looked at, and Windows line ends count as the same, since git can write them itself. A request that names no file says nothing, and that is said.
- **An altered request cannot make the list slow or huge:** 1 MB, 2000 files, 500 signs of text; above it the request is not read. Each file is read once for a list, and all of them together up to 128 MB; what was not read is "not known", with the reason.
- **No other part of `reins` depends on the folder.** It is in no package, hash, signature, `seen` or list. A new or changed file there refuses no card, also not one of another session, when it is a plain file named exactly `<n>.json` or `<n>-<name>.md`; anything else in the folder is guarded as before.
- **The secret scan of `step done` reads the diagrams of its session too.** A hit in one is a warning that names file and line and stops no step, since another agent drew it. It is the step's own only when the step hands that file or a folder above it over, or when it lies in a commit. The diagrams have a limit of 2000 files of their own, so they hide no other file of the session. A pipe is never opened, here and wherever `step done` reads: it would wait for ever. When a diagram cannot be read or the scanner fails, the step is refused as for any other file, so nothing stays unseen.
- **A diagram is not committed:** `reins review push` refuses commits that hold a file below `_code_agent/<session>/diagrams/`, also one a later commit takes out again, and names the file, the commit and the commands that take it out.
- **On the page** the list stands above the answer, at a review and at a gate, with the words of the terminal, and it is read by a request of its own: a diagram that comes or goes makes no open page and no answer invalid. The source is text; the command that opens the file in VS Code is there only for a name of the form. A diagram that arrives is seen when the page is looked at again. The button stands at a file, at a destructive mark, in the comment form of chosen lines, and at a file of a gate, while an answer is awaited. Its words name the round or the gate (`show 3:20-60 of round 4 as a diagram: …`), since the numbers mean another file elsewhere. At a gate it says that a message in the chat after the answer withdraws it, and at a round that it withdraws an answer that was typed in the chat and is not stored yet. The command that opens a diagram says which VS Code draws it: 1.121 or later, or one with an extension.
- **Limits.**
  - The tokens of this agent are not on the usage page. With Copilot, where a session has one log, they are counted to the coordinator.
  - While a card of the session is out, the tool calls of this agent go to the tool log of that card (`usage.jsonl`), as those of any other agent do: the hook of the host names the agent's type and not its card. At a gate and at a review no card is out.
  - A missing warning is no promise that the file is harmless. The source on the page is always safe to read.
  - Only the list of parts is compared with the code. A box or an arrow that the list does not name is not noticed.
  - A line that was removed has no place on the disk, so a part cannot stand for it; the agent is told to name it under "Left out".
  - An agent of the same account can alter `<n>.json` too, and then "their text is as it was" says nothing.

## Step 4c: haste (decisions, 2026-12-26)

This part covers FR-030, FR-031, FR-033 and FR-034 (its questions). It also lays down the data for FR-032, the way back from a fault, which is step 4d. The order of building: first what is kept, the mark and `reins pace`; then what is said; then the questions and the texts for the coordinator.

The words of the owner: haste is not forbidden; a pattern of behaviour is learned, and no control questions are asked; the first times build a base; what was done in haste is kept, so that one can go back there; the agent says it, and offers tomorrow or what is worth reading; for a destructive operation, as a last resort, questions in the manner of the grill skill.

### What is kept

- **One line for every answer of the human,** in the per-user state (`runs/pace/answers.jsonl`) and nowhere else: never in the project, in no report, no package, no card and no commit (FR-033). It holds the time, the workspace, the session, the question (a gate, or a round of a review), the way (chat, terminal, dashboard), the answer, the seconds from the first time it was shown, the size, what was opened in the dashboard and when, how many answers came in the ten minutes before, the id of the decision record, and the path and hash of every approved file. For the way back from a fault (FR-032) it also holds the main workspace, when the answer was given in a session copy, whose folder is gone later, and the commits a round of a review stood on, one for each repository; a line of before has neither. No text of the change and no comment.
- **Of the files that the human answered at a gate,** with a proof and not in haste, the first 8 signs of a hash for each line are kept beside it (`runs/pace/seen/`), one file for a session. They say how much changed when the same file is asked about again, and hold no text.
- **Only an answer with a proof counts for the pattern:** a message in the chat that the hook recorded, or a signature. Another one is kept and can be marked, but it teaches nothing and is not one of the first 30, because a program can give it. An answer from arv is kept without seconds: when it was given is not known.
- **A line that cannot be written stops nothing.** The answer counts, and one warning says so.

### Shown, and how long

- **Shown is the first time:** `step next` for a gate, `review parts` for a review, the page of the dashboard for both. An answer signed in a terminal, for something that nobody showed before, counts from the start of its command, which shows the text to sign. Showing it again does not start the clock anew; a new round does, and at a gate a change of the files the question is about. An answer to other files than those that were shown has no time.
- **The time of an answer in the chat** is that of the human's message, not of the command that stores it later. With a signature it is the time after signing.
- **Without a time nothing is marked.** That is so for an answer that nobody signed and nobody was shown, and for one in the dashboard when what was shown is not known.
- **A file that was opened in the dashboard** has a clock of its own. The files that were opened count from the first opening, the others from the showing. So a review that lay there for a day and was opened and approved within 15 seconds is not taken for one that was read for a day.

### The size

- **At a review:** the added and removed lines of the files that this answer approves, by `ok` or by `rest ok`, or by a verdict for the whole round.
- **At a gate:** the lines of the files that the question is about. The gate that reads the verdict of a review has the size 0: what it is about was read and answered at the review.
- **At a second look** it is what changed since the human looked. At a review: the changed lines that only the diff of that round or only the one of this round has, for a file that was answered there by its own `ok`, `change` or `remark`, or by `rest ok`. It is the last such round, whatever rounds left the file `unread` since. At a gate: the lines that only the old or only the new text has, for a file of a gate of this session before. Never more than the file has now, since what is gone does not have to be read.
- **Only an answer that shows a look counts for that:** one with a proof that is not marked, or whose mark the human took off. After any other answer (without a proof, in haste, for the whole round), and when the diff of that round is not the one that was answered, the file has its whole size.
- **Not in the size:** a file with a comment of the human on a line, which was read; a file that the human approved before with the same content in this session, in an answer that shows a look (a gate for the tasks shows the spec again, and nobody has to read it twice); and a file that only got another name, which is deleted and new with the same content in one answer.

### The mark

- **Only an approval is marked.** A pure function over the list and the new answer decides, so it can be tested with tables and gives the same answer again.
- **Nothing before 30 answers** with a proof on this computer, and nothing while there are fewer than 10 approvals to compare with.
- **What is compared is lines per second.** The part that was opened and the part that was not are looked at apart. One of them is enough for the mark, when it has at least 30 lines, is faster than 20 lines per second, and is faster than more than 95 of 100 of the human's own approvals of a like size: a third to three times as large, or all of them when fewer than 10 are of that size. Less than a second counts as one. An approval with an opened part and another one is held against as two.
- **The pattern is a base that stays:** the first 100 approvals with a proof, a time and a size, marked or not, and later ones whose mark the human took off, which is their word that this pace was reading. With every later answer in it haste would teach itself; with all but the marked ones the fastest would be cut off again and again, and the limit would creep down until every sixth answer is marked. A new base begins with `reins pace delete`.
- Two numbers keep it from marking slow work: 20 lines per second and 30 lines.
- **Answers in a row and the hour are words in the reason** ("812 lines, 15 seconds; the 6th answer in 9 minutes; at 01:40") and never a mark by themselves. Only answers with a proof are counted there, since a program can give others. The hour is said from 22:00 to 6:00, by the clock of this computer.
- **It is a sign and no proof** (FR-030). Who read the change in an editor is marked too, and takes the mark off.

### `reins pace`

- `reins pace` says in words whether it is on, how many answers there are and how many are missing before it marks, how many of the 100 of the base are there, the usual speed, and lists the approvals that look hurried, each with its id, its place and its reason.
- `reins pace read <id>`: I have read it. The mark goes, and when that was said is kept with the line.
- `reins pace off` and `on`: while it is off nothing is kept, not even what was shown. `reins pace delete` takes away all that was kept, looks after it, and names what is still there; whether it is on or off stays.
- **All of it is the human's.** The shell guard blocks the command for an agent at any time, whether a run is open or not, also the form that only shows. The words `reins pace` in a commit message, the text of a pull request or an issue, or a file that is written down are only text and pass. The folder is closed to the tools that read and search, also from a folder above it when the pattern of the search can match a file in it, and to a shell command that names it. Until now the guard closed the state folder for writing at any time, and for reading only while a run is open.

### What is said, once for an answer (FR-031)

- **At most two lines:** the reason, and that the approval counts all the same; then one to three places with their why, and what the human can still do. It changes nothing: not the answer, not the text that is signed, not the button, not what is kept.
- **What can still be done depends on where it is said.** Before the signature, in the window of the dashboard: leave files `unread`, or put the question off (`later`). Corrected on 2026-12-27: below an answer that is given neither is possible any more, so the text in the chat and in a terminal names the way that is: after `approved` a new round (`reins review open`), in which `unread N` and `change N` are open for every file; while files of the round are unread, the same round again, or `later`; after a request for changes, the next round. A gate that is answered has no way back, and the text names none.
- **An answer to a round that has one is told and not passed over:** when a message in the chat reads as an answer to a review and no round waits for it, the hook says that the round is answered already, with which verdict, and the same way back, whether a gate is open or not.
- **The places are chosen without a model:** first the marks of FR-028 in their order, destructive ones before the others, then the largest changes that were not opened. When it is the opened files that were read too fast, all places are of those. A file that the human commented on a line of, or approved before with the same content, is not named. A name or a reason that is longer than 160 characters is cut. A name stands in quotes, with every sign that hides written as its number, because an agent reads the text too, and the name of a file can be a sentence.
- **In the chat** the hook that records the answer says it, as text for the agent to give on: once, as information and no request to ask again. The hook says first that the answer is recorded; the look at the change comes last, after the card of the workspace and the check for the wrong one, so when the time of the hook is over before it is done, the two lines are missing and nothing else, and `reins pace` has the mark. The command that stores the answer later does not say it again. The change is read only when 30 answers are there and the list is on.
- **In a terminal** it stands below the answer. At a gate it goes to standard error, before the engine goes on, because a program may read the standard output of `step done`.
- **In the dashboard** it stands in the window that signs, above its button, before anything is signed: the places as a list, one on a line, the path before the why, and links to what is there already: the page of the review, where files are left unread, and the queue, where an item is put off. It is worked out when the window opens, and the mark that is kept at the signature, so the two can differ in both directions. The window says it and the kept answer has no mark: the human read on in the open window. The window says nothing and the kept answer has a mark: the human opened a file meanwhile and signed at once, or the question had not been shown before the window; then the page says it after the signature, once.
- **What a program on this computer can read of it:** no request gives out the list or the pattern, and the dashboard itself only names the window. The window holds the reason and the places of this one answer. So a program that asks for a window with an answer it made up learns whether that would look hurried now, and with many tries about where the limit is. As long as such an answer looks hurried, the reason also holds how many answers the human gave in the last ten minutes, counted over all workspaces, and at night the hour. It is accepted: the program cannot sign the answer, and neither the limit nor the count helps it to that.
- The dashboard has no page for settings, so the commands of `reins pace` stand in the documentation only.

### The questions, as a last resort (FR-034)

- **Only when all three hold:** the approval is marked, one of the files it approves is marked `destructive`, and it was given in the chat. A gate has no file with a mark, so this is always the answer to a round of a review.
- **`reins review answer` stores the answer as always,** and its `next:` begins with the questions. `reins` gives the facts of step 4a for each such file, three at most: what is lost, the way back ("no way back found" in those words), and that it does not know of a copy. The agent words the questions, looks up what is missing, and asks at most three, one at a time: what is lost; can it be undone, and how; is there a copy. No question is about the code. One word (`skip`) ends it.
- **Corrected on 2026-12-27: `step done` does not come back.** It was decided as a pause of one message between the recorded answer and its use. But every message of the human that is no answer takes a recorded one back, so the first reply to a question would have withdrawn the approval; to keep it there would have meant that "no, wait" no longer takes back the approval of a destructive change. So the questions come after the answer to the review and before the gate, whose own answer is needed anyway.
- **A yes to a question is no answer of the gate.** `yes`, `ok`, `no` and the words of the project answer a gate as well, a bare `approve` can be the reply to "shall it be approved?", and the gate is often shown already. So the gate is shown again after the questions:
  - From the moment they are given out, nothing typed in the chat that got them answers a gate, whichever session it is of, until `reins step next SESSION` runs in that chat. The hook says at every message which session it is and what to run. That `step next` opens the gates of the session anew, so an answer from before counts no more. A new round does not end it, a closed session does.
  - When `step next` is refused (the state or the manifest is broken), the other gates that wait in this chat are answered in another chat or in the dashboard, or the human ends the session with `reins step close`; the hook says it at every message.
  - When another chat shows the gate by now, it is answered there: the hook names that and no `step next`, which would take the gate away from there. The answer at the gate, from whichever chat or way, ends the hold as well.
  - `reins` keeps whether the human typed anything in that chat since the questions were given out; what the host writes itself is none. When `step next` shows the gate without it, there is a warning that they count as not asked, and `--asked answered` is then kept as "not asked". Nothing is delayed or refused for it.
  - After it only the option itself (`approve`, `reject`) answers the review gate of this session in a chat, until it is answered or a new round begins. Another word is not taken for a second gate that waits in the same chat either, unless it names that one.
  - Other chats and sessions are not touched. In a lane without a review gate, or when it was passed before, only the first of the two is left.
  - It is kept with what was shown of the review, not in the list of the answers, so `reins pace delete` does not end it. The chat is the one that ran `reins review answer`; when the hook saw none since the message with the approval, the one that approved.
- **When the human does not want it any more** the agent says how, with the commands and in this order: a new round (`reins review open`), in which `change N` and `unread N` are open for every file, and until that round is answered the old approval passes no gate; or `reject` at the gate, which ends more. In an answer that left other files unread or asked for changes, they say it with the next list.
- **`step done GATE --verdict V --asked answered` or `--asked skipped`** keeps which of the two it was with the line of the approval in the per-user state, and `reins pace` shows it. It is the approval of the round whose questions were given out last; an older line stays as it is. `next:` names the word also when files are left unread, for the time when the gate is answered. Without it "not asked" stays there and nothing is refused. Another value is refused before anything is stored. What the human said is kept nowhere.
- **It is no proof.** An agent can write `--asked answered` without a question. So nothing is decided by it: it takes no mark off, opens no gate, and stands in the list only.

### With 018

- **What is no evidence there (FR-027):** an approval with a mark, a file or a round that is `unread`, and an approval whose questions were skipped or not asked. One that the human read since (`reins pace read`) counts again, since it has no mark any more. `--asked answered` makes nothing count.
- 018 has no reader yet, so a note stands where its stage 2 will look (018, FR-013 and the tasks of stage 3). It says where the marks are: the line of an answer names its decision record; the review gate itself is never marked, so the rounds of the review it rests on are to be looked at; and an approval without a line (the list was off, was deleted, or is on another computer) is not known, which is not the same as not hurried.

### Limits

- **Who hurries from the first day teaches that.** The first 100 approvals are the base whatever they are, so somebody who always approves at 200 lines per second is never marked. The answer to Q22 can set an upper limit.
- **The base grows old.** Who works at another pace or on other changes a year later is held against the first weeks until they begin anew.
- **An agent that reads the answer page of the dashboard, or runs `reins review parts` long before the human looks, starts the clock early.** Then haste is not seen. It never makes a mark that should not be there.
- **Files that a tool writes** (lock files, generated code) count with their lines, so a change with many of them looks more hurried than it is. The human takes the mark off; whether such files should be left out is part of Q22.
- **The guard is one on names**, like the others: a shell command that searches a folder above the state (`grep -r x ~`), reaches the list through a variable, or writes a script and runs it, is not seen.
- **A question that was replaced before the human answered** starts anew with its whole size. Who read the older one for ten minutes, asked in the chat for one word to be changed and then approves at once, is marked. The human takes the mark off.
- **At a second look, lines that only change places** count nothing, although a change of their order can change what the code does.
- **A comment given after one second counts as a look** at the whole file, since only approvals are marked: at the next round the file is as large as what changed since.
- **Quotes inside a word** pass the guard in one more form: `printf "-v" name ...` is not seen as a write to a variable.
- **The questions of FR-034** are asked only for an approval in the chat. When the review gate was passed before (a review that a later step asks for), there is no gate after them and no `--asked`: it is text only, and "not asked" stays. Whether the agent asks at all is its own doing; `reins` sees only `--asked`. An agent that runs `step next` before it asks ends the hold too early: `reins` warns, and then a bare `approve` to a question counts, a `yes` at the review gate still does not. Any word of the human in that chat counts as one to the questions. An answer that the human picks in a dialog of the host is no message, so it is not seen, and the questions count as not asked. When the gate is shown in another chat than the one the questions went to, `reins` does not know what became of them: it warns of nothing, keeps what `--asked` says, and "not known" without it. While the chat is held, other gates shown in it wait too.
- **A gate with options of its own** such as `yes`, `no` or `skip` takes these words as its answer also after the questions, since they are the option itself. The shipped workflows have `approve` and `reject` only.
- **An `approve` typed at the review gate while a new round is open** stays when that round is then approved in a terminal or the dashboard, and passes the gate. Any other message in that chat takes it back.
- **A mark that is taken off after the next gate was answered** changes nothing there: the size of an answer is that of its moment. At a gate the text of a hurried answer is not kept, so a changed file has its whole size also after the mark went.
- A new computer begins with no pattern.

## Step 4d: the way back (decisions, 2026-12-27)

This part covers FR-032. The words of the owner: do not forbid haste, but track what was done in haste, so that when something is wrong later one can go straight back to that place.

### The question

- **It is always the same one: these files, who approved them, and was it in haste.** One pure function goes from paths to approvals. The hurried ones come first; then those whose mark is gone and whose questions (FR-034) were skipped or not asked; then the others, of the list of `reins pace` and of the decision records. In each group the newest is first. Five are shown, with the number of the rest and of those in haste among them; `--all` shows all.
- **It says where to look, and never that it is the cause.** The output says so once.
- **Nothing is decided by it:** no mark, no gate, no order of files, no text that is signed.

### `reins pace back`

- **`reins pace back [<path>…]` or `reins pace back --commit <rev>`,** the human's like all of `reins pace`, and blocked for an agent by the same guard. With paths: these files; a path counts from the folder the command runs in, else from the workspace. With `--commit`: the files of that commit, a revert or a fix, held against the commit before it. Without both: the files that are changed now and not committed, in the workspace and its repositories; when there are none, those of the last commit.
- **For each approval:** the reason of the mark, or that there is none, or that nothing is known of it; when, the workspace, the session, the question and the way; each file with how it is related; and where the change stands as it was approved.
- **How a file is related:** the same content, the content before the change that is asked about, changed since, or not known (a decision record of a review keeps no hash for a file); and its other name then, when it was renamed.
- **The change as it was approved** is the diff of the round, with the line where the file begins in it, as long as the folder of the session is there and the diff is the one the record of the answer names. There is no command that shows one file of an older round, so the place is named. Else it is the file in the commit the round stood on, with the `git show` for it, when that commit holds what was approved; in a workspace with a repo table a round also shows what is not committed, and then it does not. When neither is there, it says so. At a gate no text is kept.

### How a file is found again

- By its path; else by the same content under another name, when the file of the approval is not there any more; else by the renames git knows, those in commits after the approval and one that is not committed.
- The repositories of the workspace and the session copies of it are the same place: the kept main workspace tells. A line of before without it counts by path only, and only when it was given in this very folder.
- When the folder of the workspace was moved or renamed, the decision record tells: a line whose record is one of this workspace belongs to it. A line without a record is then not found.
- **An approval that was taken back is none.** When a later answer to the same round leaves a file without an approval, the file goes out of the older line. Not when the pace was off for the later answer, or the older line has no record.

### By itself, once

- **Only one thing is said without being asked:** when the round of a review that waits holds a file that was approved in haste in another session, there is a line below the list of `reins review parts`, and among what to know in the review of the dashboard: `approved in haste before: "<path>", session S, <date>; reins pace back "<path>"`. A later fix of the file is just that. The path, the session and the date go to a chat or an endpoint, and nothing more of the pace.
- **At most three lines,** the newest approvals first. `review parts` says it at the first showing of a round and not again; the page says it as long as the round waits, since a page that loads anew would lose it. Nothing when the pace is off, when the mark was taken off, or when nothing is hurried; nor for a file that was approved again since, in any session, with a proof, not in haste, and with the same content.
- It goes by the path alone, since git is asked by the command only. With 5000 lines in the list it costs a few ten milliseconds.
- The coordinator shows the line and does nothing with it.

### A test that fails

`reins` does not know which files a test is about, so it says nothing by itself. The human gives the path from the message of the test to `reins pace back`.

### Limits

- What was approved while the pace was off, on another computer, or before there was the list is known from the decision records only, without a word about haste. A verdict for a whole round names no file there.
- A file that was renamed and changed so much that git sees no rename is not found under its old name; a name that git writes in quotes is not followed.
- A copy of a file is not taken for the file: the same content under another name counts only when the old name is gone.
- Where git changes line ends at checkout, the file in the commit is not the content that was approved byte for byte, and then the command says that it was not found there.
- A decision record is taken at its word here; whether it is signed is what `reins gates decisions` shows.
- A name with a sign that a shell reads something into is shown, but in no command to paste.
- A commit the round stood on can be gone after a rebase, when git cleaned up.

## Step 5a: Claude Code (decisions, 2026-12-27)

Only decisions; nothing of it is built. Every fact has its source: **[docs: page]** is `code.claude.com/docs/en/<page>`, read on 2026-12-27; **[types]** is the description of the plugin interface that Claude Code 2.1.354 ships; **[seen]** was tried or read on this computer (desktop app 19.39161.7, which brings its own Claude Code 2.1.354; `claude` in the terminal 2.1.331; macOS); **[code]** is `reins` as it is; **[guess]** is not checked. No session of `claude` was started and nothing was installed for it.

### In short

- A panel beside the chat is possible, in the desktop app and in the terminal, and no longer named experimental. It is a plugin with a module of code (a "mod").
- **A click in it is no proof for `reins`** (Q3). So the panel shows and opens; it takes no answer.
- The signing window belongs in the human's own browser, not in the browser pane of the app: an agent of the chat can change the page there, and the passkey is probably not found there.
- First comes the entry in `.claude/launch.json`: the dashboard in the app with two clicks, and no plugin.

### What a plugin can hold

| Part | Terminal | Desktop app (Code tab) | State and source |
| --- | --- | --- | --- |
| Skills, commands, agents, hooks, MCP servers | yes | yes, not in WSL sessions | stable [docs: plugins/components, desktop] |
| Themes, monitors | yes | not checked | under `experimental` in the manifest, "may still change" [docs: plugins/manifest-reference] |
| A module of code (mod) | from 2.1.287 | from 2.1.286, not in WSL or SSH sessions | on by default, not named experimental [docs: plugins/mods/overview] |
| A pane beside the chat (`Pane`) | yes; one that opens by itself only from 144 columns on, 110 once the human has opened it | yes | [docs: plugins/mods/interface]. Whether it opens by itself in the app: not found |
| A band above the prompt (`AbovePrompt`), with buttons | yes | yes | [docs: plugins/mods/interface] |
| A cell beside the prompt (`BesidePrompt`) | full screen only | from 2.1.331 | [docs: plugins/mods/interface] |
| One line under the prompt (`$.ui.status`) | yes | not checked | [docs: plugins/mods/api] |
| The status line itself (`statusLine`) | a setting of the human | not checked | the pages on plugins and on the status line name no way for a plugin to set it [docs: statusline, plugins/components] |

- A mod may start programs, ask an address, read and write files, put text into the message box and send a message. It is not in a sandbox and has all rights of the human [docs: plugins/mods/overview].
- An organization can switch mods off or allow only its own (`allowManagedModsOnly`) [docs: plugins/mods/admin]. Then the entry in `launch.json` and the dashboard are what is left.

### Q3: a click is no proof

- Claude Code knows inside whether the person pressed (`isByPerson`, [types]). It tells the plugins, not a program outside. What reaches `reins` from a mod is a command or a request, and an agent of the same chat can make the same one with Bash. A secret in the plugin does not help: it lies in a file, and the agent runs as the same user.
- A mod can also send a message "as the user" (`asUser`) [docs: plugins/mods/api], and such a message goes through the same `UserPromptSubmit` hook that takes the human's answers [types]. With `consent` the turn even counts as the person's for Claude Code; the words say themselves that the text "is never taken for words they typed".
- **This touches the proof of today, also without a plugin of ours.** `reins` takes an answer from the chat only when the host gives no `source`, or `user` (`sdk` in the desktop app) [code]. What a mod's message has there is not known: the page on hooks does not name the field for a message, and the types say that it may be missing [docs: hooks; types]. A mod that changes a typed message before our hook sees it (`prompt.submit`) would not be seen by that field at all. **Tried on 2026-12-27, and `reins` was taken in: see "Who sent the message" below.**
- An agent can write a mod. In the `default` and `acceptEdits` modes Claude Code asks the human first; in `auto` and `bypassPermissions` it can load without a question [docs: plugins/mods/create]. The hook of `reins` before an edit lets a write into `~/.claude/dev-mods/`, `~/.claude/skills/` and the `.claude/skills/` of the project pass when no step is out [seen, in a scratch project].
- So: **no button that answers**, and no `$.prompt.submit` in our plugin. Putting text into the message box (`$.prompt.fill`) would hold: the human reads it and presses Enter. It is left out of the first version all the same, since `approve` with one click and Enter is just what step 4 works against. The panel opens the item where it can be read.

**The guard (built, 2026-12-27).** While a run is open, no agent writes where Claude Code and Copilot take code from that runs in a chat by itself, not the agent of a card either:

- In the folder of Claude Code `dev-mods/`, `plugins/`, `skills/` and `settings.json` (which switches plugins and hooks on); in that of Copilot `extensions/`, `installed-plugins/`, `hooks/` and `settings.json`; in the project `.claude/skills/`, `.claude/plugins/` and `.github/extensions/`. `CLAUDE_CONFIG_DIR`, `CLAUDE_CODE_PLUGIN_CACHE_DIR` and `COPILOT_HOME` count. Claude Code does not read `.claude/plugins/` of a project [docs: plugins/loading]; it is in the list in case that changes. What plugins keep for themselves in `plugins/data/` is free. In a session copy the places of its workspace count too.
- A link that lies in a place counts as the place does: `rm`, `ln -sfn` or an edit through `~/.claude/skills/m` is stopped, also when `m` leads to a folder of the project. Its source under its own name stays free.
- By the edit tools and by Bash, also `claude plugin install`, `enable`, `update`, `init`, `configure` and `marketplace add`, which were free until now. Reading is free. So is running a script that lies there, since skills do that all the time: therefore Bash is stopped in the forms that write, and not whenever it names the folder.
- Copilot has the same thing: an extension is a program it starts, in `.github/extensions/` or `~/.copilot/extensions/`, still experimental, and it asks the human before each one [docs: GitHub, create-an-extension; cli-command-reference]. `.github/extensions/` is now also among the files that no step may change.
- `step next` names once the mods and extensions that were added or changed since the session began, whoever did it: those of the user and of the project. A run keeps the list of what was there when it began, each with the newest time of its files, and what differs from it is named: so one that came with old times (`mv`, `cp -p`, `rsync -a`, `tar`) is, and one that was named and changes again is named again. A run of an older build has no such list; there the times tell. What was installed from a marketplace is not named, since Claude Code updates it by itself.
- **Not outside of a run:** there the human may want just that.
- **It makes it harder and is no proof.** Not seen: a script file; a tool of an MCP server that writes files; a path made of variables, but for a plain `NAME=value` in the same command; in a script inside a command a path that is put together or holds a space, or that is given to it as an argument; `patch`, `npm install --prefix`, `npx`, `gh repo clone`, `find -exec`, `git checkout` with a path from there and other forms than those named; from the workspace the places of its session copies; the folder of a marketplace on this computer or one given with `--plugin-dir`; code that a plugin runs from its own `plugins/data/`; a mod with more than 5000 files beyond those; and what was there before the run.
- **Stopped, though it writes nothing there:** a script in a command that reads such a file and writes another one, or has a word like `replace(` and the path in quotes; `curl -K` with a file from there; a download or an unpacking without `-C` while the shell stands there. The edit tool, or a script in a file, does it.

### Who sent the message (Q25, tried on 2026-12-27)

**Seen** in one session of the desktop app (Claude Code 2.1.354) with one mod in a scratch folder:

- `$.prompt.submit({ text, asUser: true })`, and the framed message too, reach the `UserPromptSubmit` hook as the bare text. The payload has no `source` and nothing else that tells them from what the human typed. So `reins` took them for the human's.
- The file in which Claude Code keeps the chat tells them apart. The row with `type: user` and the `promptId` of the hook's `prompt_id` has `origin.kind: plugin` with the name of the plugin; what the human typed has `human`, a message of another session `peer`, a notice `task-notification`. The first message of a started session has no `origin`. `promptRewritten: true` stood on the framed message. `hostSaysNotTyped` also stands on an answer that the human gave with a button of the app, so it decides nothing.
- Other rows of the same turn have the same `promptId`: the results of tools, and notices.

**Built: one rule for every answer from the chat,** the gates, `review answer`, and whether the human spoke when the questions of FR-034 were asked.

- The hook keeps `prompt_id` and `transcript_path` beside the answer. The look comes when the answer is used, since it is not known whether the row is in the file while the hook runs. It waits at most a second for the row.
- Of the rows with the id the one counts whose text is that of the answer, compared by its hash. In the trial the text of the row was that of the hook, byte for byte, but for the framed message and one of another session. When no row has the text, one of a plugin or a rewritten one among them refuses the answer. All others prove nothing then, those of the human too: a mod can send into the turn the human began, or change what the human typed. Then the sender is not known, and the line says that the text was another one.
- The answer is read once, and that one is looked up. Right before it is stored it must still be there, unchanged; else nothing is stored, and the command is run again. So a word of the human that comes at that moment ("wait, stop") counts, and no text is stored whose sender was not looked at. A signed answer needs no such look.

| The row says | The answer |
| --- | --- |
| `human`, and not `promptRewritten` | counts as before |
| something else, or `promptRewritten` | is refused with the name of the sender, and taken back; the human types it or signs |
| nothing: no row, none with the text of the answer, no `origin`, no id, another format | counts when it approves nothing that is marked, and one line says that the sender is not known. An answer to a review that approves a marked file, and at the gate of a review with a marked file every answer but the reject, needs a signature. A round in which nobody looked for marks counts as marked. An answer that counts so has `sender-unknown` in place of `human-attested` in the ledger of the gates and in its decision record; the dashboard says "In chat, sender not known", and the line names what the human runs when the answer is not theirs |
| nothing, since the file the hook named is gone, not in its place or cannot be read | needs a signature at every gate, and for a reject too: the host did note it, and somebody or something took it away |

- That a mod which changes a message of the human leaves `promptRewritten` on it is a **guess, not tried**.
- Only a file of this chat in the folder `projects/` of Claude Code is read, through no link that leads out, from its end and at most 64 MB. The path comes from the payload and is checked. No text of the chat is kept, printed or logged, only the hash that was kept before; of the row the refusal names the kind and the name of the plugin, on one line and cut.
- While a run is open no agent writes these files, or a folder that holds some, by the edit tools or by the plain forms of Bash. Reading is free, and so are the `memory/` folders beside them. An agent also cannot run `reins` with another `AGENTIC_PIPELINE_HOME`, `CLAUDE_CONFIG_DIR` or `HOME` in the same command.
- Of the messages after the questions of FR-034 five are kept; those of a plugin make room for the next.
- In Copilot nothing changes: no answer in a chat of Copilot counts.

**Limits**

- The format is not documented and can change. Then the last row of the table holds, and nothing is taken for the human's by mistake.
- For the terminal nothing was seen. When its rows look different, a marked approval in a terminal chat needs a signature.
- A mod that puts text into the message box, which the human then sends, looks like the human.
- Any program of the same user can write the file. The check on names and commands stops an agent's plain ways, not a script.
- A file of the chat that was cut short counts as `sender-unknown` where nothing is marked.
- What the guard of the commands does not see: a folder that was entered in a subshell whose `case ... )` ends it for the guard; `env -i`, `env -u CLAUDE_CONFIG_DIR` and `unset` before `reins`; an alias of git that is given in the command and runs a program (`git -c alias.z='!reins …' z`); `cd` behind `then` or `do`; `npx prettier --write`. Of a plain variable the last value counts everywhere in the command.
- What it stops though it is harmless: `HOME=...` for another program and `reins` in one command, when the program is not one of a short list (`dotnet`, `npm`, `git` and the like) or the command has brackets or an input, and `docker run -e HOME=/tmp img reins --version`.
- For the pace at a gate, an approval by an unknown sender still counts as an answer in the chat. It is a mark and stops nothing.

**A new round takes over no approval of an unknown sender.** Such an approval counts in its own round, as the table says. A human who says "I did not type it" opens a new round, and there these files are open again, with the reason beside each. What the answer refused and wrote stays.

- **Of several answers** each file goes by the newest one that approved it itself, by `ok` or `rest ok`. An answer that only leaves an approval as it was gives none, and one with a signature covers all it says. `rest ok` is for the files that are still open, so it does not name one that has its approval already.
- **An approval by an unknown sender takes no earlier one away.** When the newest one is of an unknown sender, the approval of a known one before it holds, of the same round or of an earlier one, when the content of the file is the same and nobody took the approval back in between. The next round then names the round of that approval. `unread` and `change` do take an approval back, whoever sent them, since that only asks again; the next round says beside the file when the sender was not known.
- **How it is kept:** `"own": true` at the file, in `verdict.json` and in the record. It is not in the signed text, so a signed answer does not hold it, and a signed record that does is not valid.
- **An answer from before** says nothing of it. Then the first answer of the round that had the file approved counts as the one that gave it. So an approval of an unknown sender that a known one named again later is open in the next round: it is asked again rather than taken over.
- **The same words again** make a record of their own when the sender or the run of the engine is another. Before, the verdict was written and the record was not, and the answer counted for nothing.
- **What is stored is read back.** When the answer does not count right after it was stored, `reins review answer` and `reins review verdict` say so and why, and end with 1.

**An answer that comes too late says so.** The agent can use an earlier answer to a gate in the moment in which the hook writes the next one. So the hook reads the run lock again after it wrote, and when the gate was passed by another answer, it names that answer in place of "recorded your answer".

### The first step: an entry in `.claude/launch.json`

The desktop app reads this file at the root of the folder the session was started in, and lists its entries in the menu **Dev servers** of the browser pane; a click starts the command and opens the page [docs: desktop]. The terminal does not have this.

```json
{
  "name": "reins dashboard",
  "runtimeExecutable": "reins",
  "runtimeArgs": ["dashboard", "--serve", "--port", "8765"],
  "port": 8765,
  "autoPort": true
}
```

- **Port.** With `autoPort` the app takes the next free port when 8765 is taken, and changes `--port` in the arguments [docs: desktop]. So a dashboard that already runs in a terminal is no error: a second one starts and shows the same. An entry with only a `url` would join the running one, but starts nothing, and starting is what the owner asked for. The window that signs has a random port of its own (step 3), so the port of the page does not matter for it.
- **One dashboard for all workspaces** stays: the page lists all that are registered. The entry stands in the folder of the workspace, where `reins` is installed, and never in one of its repos. A session started in a subfolder does not see it, and one in a git worktree only when the file is committed or named in `.worktreeinclude` [docs: desktop; the worktree part is a guess].
- **`reins apply` does not write it.** The file is made to be committed [docs: desktop], and a person without `reins` would have an entry that fails when it is clicked. It is written when the human asks, with `reins dashboard --launch`:
  - No file: it is made, with this entry.
  - A file that is plain JSON: the entry is added behind the others, and nothing else changes. One that starts `reins dashboard` already, under any name, stays as the human has it, and the command says so.
  - A file with comments, or one that cannot be read: nothing is written, and the entry is printed to paste. The app allows comments, and we would lose them.
  - The command says that the file is shared by git, and how to leave it out (`.git/info/exclude`).
- **`autoVerify`.** It is on by default: after an edit Claude starts a server and looks at the page [docs: desktop]. With our entry as the only one that would be the dashboard, after every edit, at the cost of the subscription [guess]. So in a file that `reins` makes stands `"autoVerify": false`; in a file that is there it stays as it is, with one line about it (Q23).
- **Built (2026-12-27).** Decided while building: "nothing else changes" is meant to the letter, so the entry is put into the text, and spaces, line ends and numbers stay as they are. A file with a key that is there twice is not touched either, nor one with an entry of the name `reins dashboard` that starts something else. The command works only in the folder of a workspace, and in a session copy it names the workspace. When it could not write what it was asked for, it ends with 1.

### What the browser pane gives an agent

- The agent of the chat can read the page in the pane, click, type and run scripts in it [docs: desktop; seen]. Reading gives it nothing new: `reins dashboard --json` says the same. `later` is a command too.
- **New is the page itself.** The agent can change a draft, an `ok` on a file for example, and it can change what a page shows. In the window that signs, the text the human reads could be another one than the text that is signed. The passkey does not help there, since the human confirms what he believes to read. In his own browser an agent has this only with an extension for the browser, or with control of the whole computer.
- **The passkey in the pane.** The page has WebAuthn there and reports an authenticator of the platform [seen]. But the app lacks the right that macOS asks of a browser for the keys of Apple Passwords (`com.apple.developer.web-browser.public-key-credential`), and has a keychain group of its own [seen]. So the key of the owner is probably not found, and a new one made there would lie in a store that FR-026 refuses [guess; only a trial by the owner shows it, and the decision does not hang on it].
- **Decided:** the pane is for reading and for the draft. "Sign" there opens the window in the browser of the human: the page knows the app by `Claude/` in the name the browser gives [seen], and asks the server to open it. This is a help and no guard, since the name can be changed. The page also says in one sentence why. The answer goes along when the window is asked for, so the draft in the pane is not lost by the change of browser. Whether a draft in the pane outlives the end of the app is not known; its storage is not that of the other browser.
- **Built (2026-12-27).** The page asks for the window with `own_browser`; the server opens `http://localhost:<port of the window it just made>/#/sign` with the opener of the system. Nothing of the request goes into the address, and where no window is made no browser opens. When the browser cannot be opened, the page says so and shows the address as text, not as a link, which would open in the pane. **Limit:** an agent that can write to the page, or to its server, can now make such a window appear before the human without a click of his. It shows whose answer it is and what it says, and wants the passkey as before, and there are never more than four at once; but a tired human sees one window more that he did not ask for. So such a window says above the answer: "Asked for from the Claude app. If it was not you, close it: nothing is stored.", and there is one of them at a time: a second request gets the address of the first. One that nobody looked at for 90 seconds makes room. This too is a help and no guard: an agent that asks without `own_browser` gets a window without the sentence, which it has to open itself.
  - **While such a window waits, a second one is refused,** and the message gives the address and says what to do: choose "Close without an answer" there, then sign again. It is not replaced by the new one. That would be easier for the human who changed the draft, but a program could then put another answer in his window's place with one request, while he reads the first.
  - **A window from the app that was closed without an answer is named in the next one** for five minutes, with its answer: `A window for shop / s1 (changes requested) was closed 5 seconds ago without an answer`. A program can close the window of the human and ask for one with another answer, whose tab comes to the front. Between two calls of the browser are at least five seconds.

### Then: the panel

- **A band first, the pane on a click.** One row above the prompt when something waits: `reins: review of 023, round 2, waits · 3 in the queue`, with the buttons `Show` and `Dashboard`. Nothing waits: no row. When a file of the session of this chat cannot be read, the row says that, since a question may be missing. Of another session the pane and `reins queue` say it, not the row: one old file would hold the row in every chat. `Show` opens the pane, and so does `/reins`. So the human clicks and does not type, and the pane does not have to open by itself.
- **The pane is the short view of FR-025:** the session of this chat with its step, its open question, the marks (how many files are marked, a destructive operation, haste), the first five of the queue with the ones of this chat on top, the usage, and when it was read. Each item has a button that opens it in the dashboard at its own address. All words come from `reins`; the plugin holds no rule.
- **It reads by a command, not by the address.** A new `reins panel --json --chat ID` gives the few fields, cut from the hub document. At the address another program can answer (Q14), and there is nothing at all when the dashboard does not run. The mod calls it at the start, after each turn and once a minute; when it fails, the row is not there, and nothing old is kept (decided while building; the pane says why).
- **It opens by a command too.** A new `reins dashboard --open [ITEM]` looks whether a dashboard of `reins` answers at the kept address, starts one that goes on by itself when none does, and opens the page in the browser of the human. For this step the pane of the app is reached by the entry in `launch.json`. When another program has the port, the command says so and opens nothing.
- **What an agent sees of it.** What a mod draws, and what a program started by it prints, is not in the chat [guess from docs: plugins/mods/interface and api]. The text of a command is read by Claude unless it is hidden, which works from 2.1.326 on and not for a command that runs while Claude works (`immediate`) [docs: plugins/mods/api]; so `/reins` returns no text. The agent can run `reins panel --json` itself and gets nothing it cannot read today. The numbers of haste are the human's own (step 4c): `reins panel` leaves them out, and the pane shows only the mark that the dashboard shows.
- **No tokens:** no model is called, no turn is started.

**Built (2026-12-27), the two commands:**

- **How a dashboard of ours is known.** `GET /api/about` says the program, its version and which list of workspaces it reads. `--open` asks at `127.0.0.1` and at `::1`, since a browser may take either for `localhost`; when one of them is held by something else, it opens nothing and names the port. **This is no proof:** a program that means harm can copy the answer. It keeps a page of another program from being opened by mistake, not on purpose. A dashboard of an older `reins` says nothing of itself and counts as another program; the sentence says so.
- **It opens its own address only:** `http://localhost:<port>/` and a page that `reins` makes from the hub document. ITEM is the id of `reins queue`, eight hex digits; an id that does not wait opens and starts nothing. A question that cannot be answered on a page opens its session.
- **What it starts goes on by itself,** in a session of its own (`setsid`), without the pipes of the program that called. Both the first and every later `--open` print `kill <pid>`; the number is kept with the start time of the process, so a number that was given anew is not named. For a dashboard that was started elsewhere it says so and names no process. When the one that runs is of another version, both versions are named.
- **Never two:** a lock in the state folder is held from the look to the answer of the new one, so the second of two at once finds the first.
- **An agent may run it.** The guard of the shell does not stop `--open`: the human may ask for it in the chat, it shows a page and answers nothing, and the same agent can open any address with the opener of the system. A block would protect nothing.
- **`panel --json` writes nothing.** A question in a panel was not shown to the human, so no clock of the pace starts by it. It asks git nothing. Of the pace it has only the mark that the dashboard shows, while the question is open.
- **The session of a chat** is the one whose `reins step next` ran in it last, else that of its card. A new chat, also after `/clear`, has none until then, and the row shows the queue all the same. What is put off is not in the row, but stays in the list.
- **Time:** about 0.19 s with three workspaces, 36 sessions, 360 runs and 3,000 kept answers. The start of .NET takes 0.05 of it, a call with an empty list 0.09 in all, and the reading of the sessions most of the rest. It was 0.52 s before: the words for the kinds of marks lay beside the patterns that find them, and all patterns were made to get at a word. `reins queue` and the page gain the same.
- **What could not be read** in a session stands in `problems` of the panel and of `reins queue`, with the workspace and the session, and the first line of `reins queue` says that there is something. A line of `events.jsonl` that was cut short is named too, but makes no row: it stays for ever and hides no question. The same for a value of another kind where `state.json` names its run or the run lock an open gate. **Limit:** a `state.json` that names a run which is not there looks like a session whose run was cleared away, and nothing says so. By which rules the workspace is checked, when they are gone, incomplete or of another version, stands in `warnings`, so it makes no row either; the dashboard shows it at the workspace.
- **Long names** of a workspace or a session are cut to 24 signs in the row, in the middle, so that what waits still has its place.
- **Limits.** `--open` to a review shows it, and the clock of the pace starts there, also when an agent opened it and nobody looked: opened early, it makes the seconds of the pace longer. A program that copies `/api/about` is taken for the dashboard. The next window names only the last three that were closed. On Windows the start is written and was not tried.

### How the plugin gets to the human

| | A marketplace in the repo of `reins` | **A folder that `reins` writes** (proposed) |
| --- | --- | --- |
| Install, once | `claude plugin install reins --marketplace <owner>/<repo>` | `claude plugin marketplace add <folder>`, then `claude plugin install reins@reins` |
| Update | a copy by version; the update by itself is off for such marketplaces [docs: plugins/host-marketplace] | read from the folder itself at every start of a session, whatever the version says [docs: plugins/loading] |
| In step with the tool | no: the plugin and `reins` are updated apart | yes: `reins update` writes the folder anew |
| In the app without a terminal | yes, by **Add marketplace** | once in the terminal, then the app has it too at user scope |

- **The folder** lies in the state folder of `reins`. The hooks stop there only Bash commands that write to `runs/` and `config.toml` [code], so the folder of the plugin has to come under the same guard, for Bash and for the edit tools: whoever changes a file in it gets code that runs in every chat. `reins verify` compares the folder with what the tool ships; the plan said `reins doctor`, which does not exist.
- **For the user, not for the project** (scope `user`): once per computer, not per workspace and never per repo. Nothing about it goes into the settings of a project, so a person without `reins` sees nothing.
- `reins` prints the two commands and does not run them: they change the settings of the human.
- **In a folder without `reins`** the row is not drawn, and `/reins` says "no workspace of reins here". The workspace is found from the folder of the chat, as the hooks find it. Without the program `reins` the plugin says it once, in the pane only.
- **Versions.** The manifest names what was tried (`engines`, known from 2.1.323 on [docs: plugins/manifest-reference]). `reins panel --json` has a version number; when the plugin does not know it, there is no row, and the pane has only the button for the dashboard.

**Built (2026-12-27), the plugin.** Written from the types and docs of Claude Code 2.1.354. `claude plugin validate` passes and its six tests pass in the test kit of 2.1.354 (`claude plugin test`), and the behaviour was tried against a stand-in (`web/claude-plugin`). **The owner's trial on 2026-12-27 went through, on macOS:** a review with a destructive file and the gate after it, both signed with a passkey and Touch ID and recorded as `passkey` / `human-attested`; the row, the pane and the dashboard in the app, by the owner's word.

- **The first try did not load.** Claude Code follows `$` only into functions of the top of a file and refuses the whole module else, and the file that `types` names may import nothing. The stand-in let both through; `source.test.ts` now checks both.
- **The files** lie in `claude-plugin/`: a marketplace with one plugin, one module (`hooks/register.tsx`) and its logic (`hooks/panel.ts`), which knows nothing of Claude Code. `engines` asks for 2.1.331 or newer: an older Claude Code does not install, update or load the plugin [docs: changelog, 2.1.323]. The module needs nothing newer: its types also check against the published types from before and after the release of 2.1.331. `reins setup plugin` names the version, since the `claude` of the terminal and the one of the desktop app may differ.
- **`reins setup plugin`** writes the folder `claude-plugin/` in the state folder and prints the two commands. `reins update` keeps a folder that is there in step and makes none. `reins verify` says when it is another one than this `reins` ships. It says apart what it wrote and what it took away. What is there and is not of the plugin is taken away, since a folder like `skills/` in it would be read without being asked for. Where a link stands in the way, a folder in place of a file or a file in place of a folder, nothing is written, and the human moves it away. A `.DS_Store` counts nowhere, neither in the folder nor in a build.
- **The files are inside the program,** not beside it: `AI_PIPELINE_HOME` names another catalog for everything else, and an agent could have led the command to code of its own that way. So the command needs no block while a run is open: it can write only what `reins` ships.
- **The guard** counts the folder as one of the places for code (Q25), for Bash and the edit tools, also before it exists. What `reins` wrote there is no change that `step next` names, also when an update writes it while a run is open; anything else there is, by its content, also when the times of the files were kept. **Not seen:** a change that is put back before the next `step next`; the folder itself being a link, while what it leads to is right.
- **When it asks.** At the start of a chat, when a surface attaches, after each turn of the chat (not of its agents), after `/clear`, `/resume` and a fork, by `Show`, `/reins` and `Read again`, and once a minute. Never two questions at once: what is asked for meanwhile is one more, after it. No hook waits for the answer, so a turn does not. The question ends after 5 seconds.
- **What it costs.** One start of `reins`, 0.17 to 0.19 s of one core with three workspaces and 360 runs: about 0.3 % of a core for each open chat, and once more for each turn. The minute starts only after a first answer from a workspace; in another folder it is one question for each turn. While there is no answer it asks after two minutes, then three, and at last every eleven. A run without a surface (`claude -p`, as the cards of `reins` are) asks nothing and starts no timer. No model is called.
- **The row is not there** when nothing waits, outside a workspace, without `reins`, with an older or a newer one, when it was too slow, or when it said no JSON. In all these cases the pane says why, when the human opens it, and shows no old numbers.
- **It speaks for nobody.** `web/claude-plugin/source.test.ts` reads the source: seven calls of the interface are allowed (`process.run`, `ui.open`, `ui.resolve`, `session.id`, `session.surfaces`, `clock.every`, `command.register`), seven hooks by event and what they are for, the two commands of `reins` as they stand, and four words on buttons: `Show`, `Open`, `Dashboard`, `Read again`. A call to send or to fill the message box, another program, another hook or a button that says yes makes it fail; so do the interface under another name than `$`, a hook that gives back anything but what came, nothing or what is drawn, and a start of the chat that waits for `reins`. It is a check on the text: it finds what somebody adds, not what somebody hides.
- **What comes from `reins` is drawn as text:** of one line, without control signs, cut at 300 characters. In the pane names are cut to 40 and the lines above "Waiting for you" to 80, in the middle, so that it stays near the top. An id goes back to `reins` as an argument of its own, never through a shell, and only when it is eight hex digits.
- **Only read, not seen by us** (the trial of the owner went through, and nobody checked these one by one): that the folder is taken as a marketplace and read anew at each start; that `/reins` without a text prints nothing [docs: plugins/mods/api]; that the desktop app draws the band and says that it attached; that Claude Code finds `reins` on its `PATH` in the desktop app; how the row looks in a narrow window. With the login of an organization the guard of Claude Code passes over a hook on `classic.SessionStart` [docs: plugins/mods/admin]: after `/clear` the row is then away until the next turn or minute.
- **Two different versions of `reins`** on one computer each write their own plugin when they are updated; the last one wins, and `reins verify` of the other one says so.

### Order and size

1. **5a-1** `reins dashboard --launch`, and the sentence and the way out for "Sign" in the pane. Small: about 150 lines and their tests, one change in the page. It helps at once in the desktop app. **Built (2026-12-27).**
2. **5a-2** `reins dashboard --open` and `reins panel --json`. Small to middle: about 250 lines. Both are of use without a plugin, also for Copilot (Q9). **Built (2026-12-27).**
3. **5a-3** The plugin: band, pane, `/reins`; the folder, `reins setup plugin`, `reins update`, `reins verify`, the guard of the folder. Middle: about 300 lines of TypeScript and 200 of F#. **Built (2026-12-27), tried by the owner on the same day.** `claude plugin validate` reads the files, and `claude plugin test` runs the tests in `claude-plugin/reins/tests`; it needs no session, no sign-in and no network, and no model runs in it [docs: plugins/cli-reference, plugins/mods/test]. Both pass on 2.1.354.

### To try, with the word of the owner

- ~~What `source` holds for a message a mod sends.~~ Tried on 2026-12-27: it is missing (Q25).
- What the rows of a chat in the terminal look like, and whether a message of the human that a mod changed is marked so.
- Whether his passkey is found in the pane. It changes no decision.
- ~~The plugin of step 5a-3: the two commands of `reins setup plugin` in his own settings and a look at the row and the pane.~~ Done on 2026-12-27.
- Whether `Dev servers` finds `reins` on the `PATH`: the app reads the profile of the shell for it [guess from docs: desktop].

### Limits

- WSL and SSH sessions of the app have no mods, so no panel. In the terminal there is no browser pane.
- Mods are young: the pages name parts that came with 2.1.299, 2.1.319, 2.1.326 and 2.1.331, and more will change. The commands of 5a-2 stay when the interface of Claude Code changes.
- Another plugin of the human can cover our row or take the place of our command.
- A dashboard that was started by `--open` runs until it is stopped or the computer is shut down.

## Step 5b: GitHub Copilot (decisions, 2026-12-28)

The Copilot desktop app comes first. The owner tries it with a private account and an own or local model: that account and the one with the Copilot of the employer are different ones. Copilot CLI is second and loads the same files. An extension for VS Code is only the way back if the app cannot be used; it is not built.

**The owner's trial is the first real run.** The app was not on the computer where this was built, and Copilot ran there only without a sign-in and without a network, against a stand-in for the model.

### What it is

- **A canvas,** a page that Copilot shows beside the chat: what waits for the human, `Open` for each item, `Dashboard` and `Read again`. The files lie in `copilot-extension/reins/`. `panel.mjs`, which reads the answer of `reins`, is made from `panel.ts` of the plugin for Claude Code by a test, so there is one source.
- **The limits of step 5a hold.** It takes no answer, sends and changes no message, and has no action and no tool for the agent. The text of `reins` is drawn as text. It runs `reins panel --json --chat <id>` and `reins dashboard --open [ITEM]` as lists of arguments, without a shell, and an item only by eight hex digits. `web/copilot-extension/source.test.ts` reads the source for this, as the one for Claude Code does.
- **Its page is served to this computer only,** on a port of its own. Other pages and the agent can reach such a port, so the address of each panel holds a secret of 32 bytes, `Host` must be right, and what starts something needs the right `Origin` too. Who has the address can do what the two commands do, and no more.
- **The agent can learn the address:** what opening a canvas gives back may go to it. So the title and the address say nothing of the list.
- **Without `reins`, with another version, outside a workspace or when it is slow** the page says so in a line and stays quiet. It asks once a minute while it is seen, and after failures more seldom, at last every eleven minutes.
- **`/reins`** opens it.

### How it gets to the human

- `reins setup plugin --host copilot` writes it to `extensions/reins/` in the settings folder of Copilot (`COPILOT_HOME`, else `~/.copilot`). Claude stays the default, so what was written about the command stays true. Copilot looks there by itself: there is no command to run after it.
- `reins update` keeps the folder in step and makes none, `reins verify` compares it, and the guard knows it, by the code of the plugin for Claude Code (`ChatPlugin.fs`).
- **Others put extensions there too.** A folder `reins` whose `extension.mjs` does not say that it is ours is left alone by all three, and the setup says so.

### Seen, with Copilot CLI and a stand-in for the model (2026-12-28)

- 1.0.114 and 1.0.115 find the folder with `--experimental` and offer `/reins`. Without it 1.0.114 loads no extension.
- What `reins setup plugin --host copilot` wrote there was loaded by 1.0.114.
- Neither asked for an approval in this setup. **That is no word about the app.**
- 1.0.114: `/reins` says "Canvas opened: reins", the page is shown in a window of its own, and it asked `reins` with the id of the chat and in the folder of the chat.
- 1.0.114 does not know the commands in `extension.json`, warns in its log and starts the extension with each session. 1.0.115 takes the file: the process was not there before `/reins` and was there after it. The window of 1.0.115 was not seen: the sandbox of the trial kept it from the screen.
- With `-p`, as the lanes run, 1.0.115 did not load it. 1.0.114 did, and in both the model was offered no tool for canvases.
- In an ordinary browser the page shows the list, draws markup as text, and `Open` runs the one command.

### Only read, not seen

- Everything about the app: that it loads extensions of the user from the same folder, that a canvas is listed under Customize (Browse with "Canvas" chosen, or Installed) and opens from there with "New session", in the panel at the right, and that a reload of the extensions brings a new one.
- That Copilot asks before an extension runs for the first time, for a session, a place or everywhere. No page says how that looks in the app.
- That canvases need 1.0.71 and extensions 1.0.3 of the CLI. Both are experimental and may change.

### What the owner looks at in the app

1. Is the extension there after `reins setup plugin --host copilot` and a new session? Does the app ask for an approval, and with which words? Must extensions be switched on first?
2. Where does the canvas open, and does `/reins` work there or only the way by Customize?
3. Is the page drawn, with the list? An empty page would mean that the app does not let it ask its own address.
4. Is `reins` found? An app that was not started from a terminal may have another `PATH`. The page then says that `reins` did not answer and that Copilot may not find it.
5. Do `Open` and `Dashboard` open the dashboard in the browser?
6. Does the list follow by itself after a minute, and is "This chat" the right one?

### Limits

- Where extensions are on, Copilot also gives an agent means to write and load extensions of its own [docs]. The guard of `reins` sees the edit tools and Bash, not these.
- Another extension of the human can take the same name for its canvas or its command.
- The app may use another `COPILOT_HOME` than the terminal where the setup ran.
- Two versions of `reins` on one computer each write their own canvas; the last one wins.
- `reins update` removes files that a person puts into our folder, and names them.
- Not tried on Windows. There the extension tells its own process not to look for `reins` in the folder of the chat before the `PATH`, since a repository could bring a `reins.exe`; that this is enough is read and not seen.
- **A forged answer of the human beside a gate (all hosts, not only here):** a file in `review/owner/reasons/` or `prior-work/answer.json` is still accepted when it was written past the check on the text of a command while no card was out, or through a link in place of its folder. The gate itself still needs the human's own approve. Planned next: such a file counts only if no link is on its way and the last state the journal has for it equals the file now.

### Later: more information in the chat (owner, 2026-12-28; nothing to build now)

This is the first beta of the plugin for Claude Code. Later it may show more, over MCP or UTCP (Universal Tool Calling Protocol; that this is the one the owner meant is not confirmed). **One limit goes with it:** over such a way an agent can only read the state of `reins`. Answers, approvals and signatures stay with the human, and what is offered must not hand the agent anything the guard keeps from it today. Open: what information would be of use, what it costs in tokens, and MCP against UTCP.

## Order

1. Partial approval and `reins queue` in the console and the chat (FR-001 to FR-016). Every interface needs it.
2. The passkey tried on a small page: macOS with Safari and Chrome (done), then Windows Hello. Then the keys and the signed answer in a terminal.
3. Answers in the dashboard.
4. An approval without reading (FR-027 to FR-036): the marks, destructive operations and `unread` first, then the rendered Markdown and diagrams on request, then the pattern, then the way back from a fault. In the console and the dashboard.
5. The extension for Claude Code (step 5a, done), then the one for GitHub Copilot (step 5b, built, not yet tried by the owner).
6. Perhaps a desktop app, as an alternative to the dashboard.

## Open questions (owner)

- **Q3** May an extension take an answer? The owner's view (2026-12-24): in the Claude Code extension it is normally the user who clicks. To check: whether a click in a plugin reaches `reins` in a way an agent of the same chat cannot copy. If not, the plugin opens the item in the dashboard, or puts the answer into the message box and the human sends it, which today's proof covers. Checked on 2026-12-27 (step 5a): an agent can copy it. Proposed: the panel takes no answer and opens the item in the dashboard.
- **Q9** Which Copilot: VS Code or Copilot CLI? Lanes run on Copilot CLI only, and its adapter has had no live run yet; usage is read from Copilot CLI only (020). What each of them lets an extension show, and whether a click there can be told from an action of the agent, is not checked. **Answered on 2026-12-28:** the Copilot desktop app first, tried with a private account and an own or local model; Copilot CLI second; VS Code only as the way back (step 5b).
- **Q4** May the approved tasks of a partly approved list start before the rest is approved? Proposed: no, in the first version.
- **Q8** Shall some gates count only with a signature, for example the final one? Proposed: yes for the final gate, once passkeys work.
- **Q12** The first rules for FR-028 (folders and kinds of change). Proposed: `reins` suggests them from the code map, the human accepts or changes them.
- **Q13** Later: how the dashboard draws Mermaid itself. The page is one file without outside requests, and the library is large; the text of a diagram comes from an agent, so it must not be able to run scripts or load anything. To check: the size, a part loaded only when needed, the strict mode of the library.
- **Q22** (was Q11) The numbers of step 4c. Proposed, and built so: nothing is marked before 30 answers; the base is the first 100 approvals; marked is what is faster than 95 of 100 of the base of a like size (a third to three times as large), or of all when fewer than 10 are of that size; never below 30 lines, and never at 20 lines per second or slower; answers in a row are counted over ten minutes.
- **Q23** May `reins dashboard --launch` write `"autoVerify": false` when it makes `.claude/launch.json` itself? Proposed: yes, and say so; in a file that is there it changes nothing. Taken as the working decision on 2026-12-27; the owner has not confirmed it yet.
- **Q24** Shall "Sign" in the browser pane of the app always lead to the human's own browser? Proposed: yes, because an agent of the chat can change the page in the pane; reading and the draft stay in the pane. Taken as the working decision on 2026-12-27; the owner has not confirmed it yet.
- **Q25** May the trial with a small mod be run, to see whether `reins` would take its message for the human's? **Answered by the owner on 2026-12-27: yes, and it ran.** `reins` would have taken it. Since then the file of the chat is asked who sent a message ("Who sent the message" in step 5a): a plugin's is refused, and when the sender is not known, an answer counts only where nothing marked is approved. The word was for that one session.
- **Q26** The plugin as a folder that `reins update` keeps in step, or from a marketplace in the repo? Proposed: the folder; the marketplace later, for people who do not use a terminal. Taken as the working decision on 2026-12-27; the owner has not confirmed it yet.
- **Q27** Shall the panel put an answer into the message box for the human to send? Proposed: not in the first version; it opens the item. Taken as the working decision on 2026-12-27; the owner has not confirmed it yet.
- **Q28** A page "my pace" in the dashboard: the list of the hurried approvals, taking a mark off, and the search of `reins pace back`, opened only with the passkey, like the window that signs. Proposed: yes, after the way back. Asked on 2026-12-27, no answer yet; not built.
- **Q14** Before step 3: what must hold before a page at the kept address may take a signature? The page can be another program's, and what the passkey signs is then not what the human read; a signature cannot tell. Possible: a random port for every answer, opened from the terminal or from the dashboard, as for the keys; or the text to sign shown and confirmed outside the browser too. Proposed: the random port, and the kept port only shows. Taken as the working decision for step 3 on 2026-12-25; built that way; the owner has not confirmed it yet.

Closed on 2026-12-24: Q1 (files of a review first), Q2 (proof: passkey, else an SSH key with a passphrase), Q5 and Q6 (desktop app: not now), Q7 (the dashboard takes answers), Q10 (of the passkeys that can be synced only those in Apple Passwords count, FR-026).

To be tried, not known: passkeys in browsers on Linux without a hardware key or a phone.
