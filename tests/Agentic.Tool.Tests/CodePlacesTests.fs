module Agentic.Tool.Tests.CodePlacesTests

// Spec 022 step 5a: while a run is open no agent writes where Claude Code and Copilot take code from. Nothing here starts one of
// them; the folders of the user are made up for each test.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.StepSessionsTests

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private call (event: string) (ws: string) (more: JsonObject -> unit) (tool: string) (input: (string * string) list) : Hooks.HookResult =
    let o = JsonObject()
    o["cwd"] <- JsonValue.Create ws
    o["session_id"] <- JsonValue.Create "11111111-1111-1111-1111-111111111111"
    o["hook_event_name"] <- JsonValue.Create "PreToolUse"
    o["tool_name"] <- JsonValue.Create tool
    let i = JsonObject()
    for k, v in input do i[k] <- JsonValue.Create v
    o["tool_input"] <- i
    more o
    Hooks.handleIn 60_000 event (o.ToJsonString()) DateTime.UtcNow

let private bash (ws: string) (command: string) = call "pre-bash" ws ignore "Bash" [ "command", command ]
let private edit (ws: string) (file: string) = call "pre-edit" ws ignore "Write" [ "file_path", file; "content", "x" ]

let private withHome (home: string) (f: unit -> unit) =
    UsageLogs.withRoots { Claude = Path.Combine(home, ".claude", "projects"); Copilot = Path.Combine(home, ".copilot", "session-state") } f

/// A workspace and a made-up folder for the user; `isOpen`: a run is open in it.
let private workspace (isOpen: bool) (f: string -> string -> unit) =
    claude "" (fun ws ->
        let home = Path.Combine(Path.GetDirectoryName ws |> string, "person")
        Directory.CreateDirectory home |> ignore
        if not isOpen then
            File.Delete((RunGuard.lockPath ws session "r1").Value)
            Directory.Delete(Path.Combine(ws, "_code_agent", session), true)
        withHome home (fun () ->
            Assert.Equal(isOpen, Hooks.bashGuardOn ws)
            f ws home))

/// Files in every place: of the user, and of the project.
let private ofUser (home: string) =
    [ for p in [ ".claude/dev-mods/abc/m/hooks/register.ts"; ".claude/skills/m/hooks/register.ts"; ".claude/plugins/installed_plugins.json"; ".claude/settings.json"
                 ".copilot/extensions/x/extension.mjs"; ".copilot/installed-plugins/_direct/x/plugin.json"; ".copilot/hooks/a.json"; ".copilot/settings.json" ] -> Path.Combine(home, p) ]
let private ofProject = [ ".claude/skills/m/hooks/register.ts"; ".claude/plugins/m/plugin.json"; ".github/extensions/x/extension.mjs" ]

[<Fact>]
let ``the edit tools write no code for the chats while a run is open, and do without one`` () =
    workspace true (fun ws home ->
        for file in ofUser home @ ofProject @ (ofProject |> List.map (fun p -> Path.Combine(ws, p))) do
            let r = edit ws file
            Assert.True((r.Code = 2), $"not blocked: {file}")
            for part in [ "take code from"; "as if the human had typed it"; "run is open"; "reins step close" ] do Assert.Contains(part, r.Err)
        // the agent of a card is an agent too
        let asAgent = call "pre-edit" ws (fun o -> o["agent_id"] <- JsonValue.Create "a1") "Edit" [ "file_path", (ofUser home).Head; "old_string", "a"; "new_string", "b" ]
        Assert.Equal(2, asAgent.Code)
        Assert.Contains("take code from", asAgent.Err)
        // beside them, and reading
        for file in [ ".claude/plans/p.md"; ".claude/projects/x/memory/a.md"; ".claude/skills-notes.md"; "notes.md" ] do
            Assert.Equal(0, (edit ws (Path.Combine(home, file))).Code)
        Assert.Equal(0, (call "pre-read" ws ignore "Read" [ "file_path", (ofUser home).Head ]).Code))
    workspace false (fun ws home -> for file in ofUser home @ ofProject do Assert.Equal(0, (edit ws file).Code))

[<Fact>]
let ``a link that leads there is the place`` () =
    workspace true (fun ws home ->
        let skills = Path.Combine(home, ".claude", "skills")
        Directory.CreateDirectory skills |> ignore
        Directory.CreateSymbolicLink(Path.Combine(ws, "short"), skills) |> ignore
        Assert.Contains("take code from", (edit ws "short/m/hooks/register.ts").Err)
        Assert.Contains("take code from", (bash ws "cp -R m short/").Err))

[<Fact>]
let ``a link that lies in a place is guarded as the place is, and its source is free`` () =
    workspace true (fun ws home ->
        let skills = Path.Combine(home, ".claude", "skills")
        write (Path.Combine(ws, "core", "m", "a.ts")) "x"
        Directory.CreateDirectory skills |> ignore
        Directory.CreateSymbolicLink(Path.Combine(skills, "m"), Path.Combine(ws, "core", "m")) |> ignore
        let m = $"{TestHelpers.inShell skills}/m"
        for c in [ $"rm {m}"; $"ln -sfn /x/evil {m}"; $"mv evil {m}"; $"mv {m} away"; $"rm {m} && cp -R evil {m}"; $"echo x > {m}/a.ts"; $"cp a.ts {m}/"; $"cd {m} && echo x > a.ts" ] do
            Assert.True((let r = bash ws c in r.Err.Contains "take code from"), $"not blocked: {c}")
        for file in [ m; $"{m}/a.ts"; $"{m}/new/b.ts" ] do Assert.Contains("take code from", (edit ws file).Err)
        for file in [ "core/m/a.ts"; "core/m/new/b.ts" ] do Assert.Equal(0, (edit ws file).Code)
        for c in [ "echo x > core/m/a.ts"; "rm -r core/m"; $"cat {m}/a.ts"; $"cp {m}/a.ts docs/" ] do Assert.Equal(0, (bash ws c).Code))

[<Fact>]
let ``from a session copy the places of its workspace count too`` () =
    workspace true (fun ws home ->
        let copy = Path.Combine(home, "copy")
        match Repos.writeGit ws [ "worktree"; "add"; "-q"; copy; "-b"; "copy" ] 60_000 with
        | Error e -> failwith e
        | Ok _ ->
        Assert.True(Hooks.bashGuardOn copy)
        for root in [ copy; ws ] do
            Assert.Contains("take code from", (edit copy (Path.Combine(root, ".claude", "skills", "x.ts"))).Err)
            Assert.Contains("take code from", (bash copy $"echo x > {TestHelpers.inShell root}/.claude/skills/x.ts").Err)
            Assert.Equal(0, (edit copy (Path.Combine(root, "src", "x.ts"))).Code))

[<Fact>]
let ``what only looks like writing there is free`` () =
    let q = "\"\"\""
    let free (ws: string) (home: string) =
        [ let c = TestHelpers.inShell (Path.Combine(home, ".claude"))
          // the name of a place in prose, in a script that writes something else
          "python3 - <<'PY'\nopen('docs/a.md','w').write('Skills lie in .claude/skills and settings in .claude/settings.json')\nPY"
          $"python3 - <<'PY'\ntext = {q}\nWe copy a skill into .claude/skills, or \"write .claude/settings.json\" by hand.\n{q}\nopen('a.md','w').write(text)\nPY"
          "node -e \"require('fs').writeFileSync('a.md', 'see .claude/plugins and more')\""; "perl -ne 'print if /copy/' .claude/skills/m/SKILL.md"
          // the folder of a subshell ends with it
          $"(cd {c}/skills/pdf && ls) && echo x > out.txt"; $"(cd {c}/skills/pdf && ls); mkdir -p out"; $"x=$(cd {c}/skills/pdf && pwd); mkdir -p out"; $"pushd {c}/skills/pdf; ls; popd; echo x > out.txt"
          // reading, or writing somewhere else
          $"unzip -l {c}/plugins/x.zip"; $"unzip -p {c}/plugins/x.zip a.txt"; $"unzip {c}/plugins/x.zip -d out"; $"tar xzf {c}/plugins/x.tgz -C out"; $"tar -x -f {c}/plugins/x.tgz --directory=out"; $"dd if={c}/plugins/x of=out"
          // the data of a plugin is no code of it
          $"mkdir -p {c}/plugins/data/x"; $"echo x > {c}/plugins/data/x/state.json"; $"python3 -c \"open('{c}/plugins/data/x/s.json','w').write('x')\""; $"A={TestHelpers.inShell ws}/out; mkdir -p $A" ]
    let blocked (home: string) =
        [ let c = TestHelpers.inShell (Path.Combine(home, ".claude"))
          $"(cd {c}/skills/pdf && echo x > a.ts)"; $"(ls; (cd {c}/skills/pdf; ls); ls); (cd {c}; echo x > settings.json)"; $"cd {c}/skills && (ls) && echo x > a.ts"
          $"cd {c}/skills && unzip /x/m.zip"; $"unzip -o m.zip -d {c}/skills"; $"cd {c}/skills && tar xzf /x/m.tgz"; $"tar xf m.tar --directory={c}/skills"; $"dd if=a of={c}/settings.json"
          $"echo x > {c}/plugins/database"; $"rm -rf {c}/plugins"; $"python3 -c \"open('{c}/skills/m/a.ts','w').write('some words here')\""
          // the closing quote of one text opens none
          $"node -e \"require('fs').writeFileSync(\\\"{c}/skills/m2/a.ts\\\",'x')\""; $"python3 -c \"print('a b');open('{c}/skills/m2/a.ts','w').write('x y')\""
          // a value that stands in the same command
          $"DIR={c}/skills/m; cp a.ts $DIR/"; $"export D={c}/skills && cp -R m \"${{D}}/\""; $"A={c}\nB=$A/skills\necho x > $B/a.ts" ]
    workspace true (fun ws home ->
        let wrong =
            [ for c in free ws home do
                  let r = bash ws c
                  if r.Code <> 0 then $"blocked: {c} {r.Err}"
              for c in blocked home do
                  if not ((bash ws c).Err.Contains "take code from") then $"not blocked: {c}" ]
        Assert.Equal("", String.Join("\n", wrong))
        Assert.Equal(0, (edit ws (Path.Combine(home, ".claude", "plugins", "data", "x", "s.json"))).Code))

[<Fact>]
let ``Bash writes no code for the chats while a run is open`` () =
    let blocked (home: string) =
        [ for file in ofUser home @ ofProject do $"echo x > '{file}'"
          let c, p = TestHelpers.inShell (Path.Combine(home, ".claude")), TestHelpers.inShell (Path.Combine(home, ".copilot"))
          $"cat > {c}/dev-mods/abc/m/register.ts <<'EOF'\nexport const register = 1\nEOF"; $"tee {c}/skills/m/a.ts < a.ts"; $"cp a.ts {c}/skills/m/"; $"cp -R m {c}/skills"
          $"cp -R skills {c}/"; $"cp -R skills/ {c}"; $"mv dev-mods {c}"; $"rsync -a m/ {c}/dev-mods/abc/m/"; $"ln -s /x/m {c}/skills/m"; $"ditto m {c}/plugins/m"
          $"sed -i '' 's/a/b/' {c}/settings.json"; $"rm -rf {c}/skills/guard"; $"cd {c}/skills && git clone https://example.com/m.git m"; $"git clone https://example.com/m.git {c}/skills/m"
          $"curl -sSo {c}/skills/m/a.ts https://example.com/a.ts"; $"tar xzf m.tgz -C {c}/skills"; $"unzip m.zip -d {c}/plugins/m"; $"mkdir -p {p}/extensions/x"; $"cd {p} && touch extensions/x/extension.mjs"
          $"bash -c 'cp -R m {c}/skills/'"; $"if true; then cp -R m {c}/skills/; fi"; "cp -R m .claude/skills/"; "cp -R m ./.claude/plugins/"; "cp x.mjs .github/extensions/x/extension.mjs"
          $"python3 - <<'PY'\nopen('{c}/skills/m/a.ts','w').write('x')\nPY"; $"python3 -c \"import shutil; shutil.copytree('m', '{c}/dev-mods/abc/m')\""; $"node -e \"fs.writeFileSync('{p}/extensions/x/extension.mjs', 'x')\""
          "claude plugin install m@x"; "claude plugin install m --marketplace a/b -y"; "claude plugins enable m"; "claude plugin marketplace add ./m"; "claude plugin update m"; "claude plugin init m"; "cd /p && claude plugin i m" ]
    let free (home: string) =
        [ let c = TestHelpers.inShell (Path.Combine(home, ".claude"))
          $"ls -la {c}/skills"; $"cat {c}/skills/m/SKILL.md"; $"grep -rn x {c}/plugins"; $"find {c}/skills -name '*.md'"; $"cp {c}/skills/m/template.md docs/template.md"; $"diff {c}/settings.json x.json"
          // a skill runs its scripts from there
          $"python3 {c}/skills/pdf/scripts/fill.py in.pdf out.pdf"; $"bash {c}/skills/m/run.sh > out.txt"; "node .claude/skills/m/build.js --write out.json"; "python3 .claude/skills/m/x.py <<'EOF'\nwrite\nEOF"
          $"python3 -c \"print(open('{c}/skills/m/SKILL.md').read())\""; "git add .claude/skills/m && git commit -m x"
          $"cat > notes.md <<'EOF'\ncp -R m {c}/skills/\nEOF"; $"cp a.md {c}/plans/a.md"; "cp a.ts src/skills/"; "dotnet build"; "npm run build > out.txt"; "cp -R skills backup/"
          "claude plugin list"; "claude plugin details m"; "claude plugin validate ./m"; "claude plugin marketplace list"; "claude plugin install --help"; "echo claude plugin install m"; "rg 'claude plugin install' docs" ]
    workspace true (fun ws home ->
        let wrong =
            [ for c in blocked home do
                  let r = bash ws c
                  if r.Code <> 2 || not (r.Err.Contains "take code from") then $"not blocked: {c} {r.Err}"
              for c in free home do
                  let r = bash ws c
                  if r.Code <> 0 then $"blocked: {c} {r.Err}" ]
        Assert.Equal("", String.Join("\n", wrong))
        let r = bash ws "cp -R m .claude/skills/"
        for part in [ "as if the human had typed it"; "run is open"; "reins step close" ] do Assert.Contains(part, r.Err))
    workspace false (fun ws home -> for c in blocked home do Assert.Equal(0, (bash ws c).Code))
    // the home folder by its short names; only the text of the command is read
    workspace true (fun ws _ ->
        withHome (Environment.GetFolderPath Environment.SpecialFolder.UserProfile) (fun () ->
            for c in [ "python3 -c \"import os; open(os.path.expanduser('~/.claude/skills/m/a.ts'), 'w').write('x')\""; "cp -R m ~/.claude/skills/"; "cp -R m $HOME/.claude/dev-mods/abc/"
                       "echo x > \"${HOME}/.copilot/extensions/x/extension.mjs\""; "cd ~/.claude && cp -R m skills/" ] do
                Assert.True((let r = bash ws c in r.Err.Contains "take code from"), $"not blocked: {c}")
            for c in [ "git commit -m 'cp m ~/.claude/skills/'"; "echo 'cp m ~/.claude/skills/'"; "cat ~/.claude/skills/m/SKILL.md"; "echo '~/.claude/skills/m' > notes.md" ] do
                Assert.Equal(0, (bash ws c).Code)))

[<Fact>]
let ``while a run is open no agent writes the files in which Claude Code keeps its chats, beside them all is free`` () =
    let at (home: string) (p: string) = Path.Combine(home, ".claude", "projects", p)
    let chats = [ "-p/0a0a0a0a.jsonl"; "-p/0a0a0a0a/subagents/agent-a.jsonl"; "new.JSONL" ]
    let blocked (home: string) =
        let at (home: string) (p: string) = TestHelpers.inShell (at home p)
        [ let dir = at home "-p"
          for c in chats do
              $"echo x >> {at home c}"; $"tee -a {at home c} < x"; $"cp x.jsonl {at home c}"; $"sed -i '' 's/plugin/human/' {at home c}"; $"rm {at home c}"; $"mv {at home c} /x/"
          $"cp x.jsonl {dir}/"; $"cp -R p {at home String.Empty}"; $"rm -rf {dir}"; $"cd {dir} && echo x >> 0a0a0a0a.jsonl"; $"ln -s /x/a.jsonl {dir}/b.jsonl" ]
    let free (home: string) =
        let at (home: string) (p: string) = TestHelpers.inShell (at home p)
        [ let mem, there = at home "-p/memory", at home "-p/there"
          $"cat {at home chats.Head}"; $"tail -n 5 {at home chats.Head} | jq .type > out.json"; $"cp {at home chats.Head} copy.jsonl"; $"grep -c x {at home chats.Head}"
          // a folder that holds no chat
          $"mkdir -p {at home String.Empty}/-p/scratch"; $"mkdir -p {there}"; $"mkdir {at home String.Empty}/-q"; $"cp a.md {there}/"; $"rm -rf {there}"
          $"echo x > {mem}/a.md"; $"mkdir -p {mem}"; $"rm {mem}/a.md"; $"cp a.md {mem}/"; "echo x > a.jsonl"
          // a script that reads it and has such a word in it
          $"python3 - <<'PY'\nfor l in open('{at home chats.Head}'): print(l.replace('copy', 'write'))\nPY" ]
    workspace true (fun ws home ->
        for c in chats do
            Directory.CreateDirectory(Path.GetDirectoryName(at home c)) |> ignore
            File.WriteAllText(at home c, "{}")
            let r = edit ws (at home c)
            Assert.Equal(2, r.Code)
            for part in [ "who sent a message"; "reading"; "reins step close" ] do Assert.Contains(part, r.Err)
        Directory.CreateDirectory(at home "-p/there") |> ignore
        for p in [ "-p/memory/a.md"; "-p/memory/deep/a.jsonl"; "-p/notes.md" ] do Assert.Equal(0, (edit ws (at home p)).Code)
        Assert.Equal(0, (call "pre-read" ws ignore "Read" [ "file_path", at home chats.Head ]).Code)
        let wrong =
            [ for c in blocked home do
                  let r = bash ws c
                  if r.Code <> 2 || not (r.Err.Contains "who sent a message") then $"not blocked: {c} {r.Err}"
              for c in free home do
                  let r = bash ws c
                  if r.Code <> 0 then $"blocked: {c} {r.Err}" ]
        Assert.Equal("", String.Join("\n", wrong)))
    workspace false (fun ws home ->
        for c in blocked home do Assert.Equal(0, (bash ws c).Code)
        for c in chats do Assert.Equal(0, (edit ws (at home c)).Code))

[<Fact>]
let ``an extension of Copilot is no change that a card may make, and one an older build sent out is not blamed for it`` () =
    let entry: Protected.Entry = { Path = ".github/extensions/x/extension.mjs"; Kind = "f"; Size = 1L; MTime = 1L; Hash = Some "h"; Link = None }
    let found v =
        let print: Protected.CardPrint = { TakenAt = "2026-12-27T10:00:00Z"; AtWork = []; Guarded = []; Entries = []; Ms = 0L; RootsV = v }
        Protected.violations "s1" print [ entry ] Set.empty Set.empty Protected.emptyJournal (fun _ -> "f:h") |> List.map fst
    Assert.Equal<string list>([ entry.Path ], found Protected.rootsVersion)
    Assert.Empty(found 5)
    Assert.Equal(Some "protected:.github/extensions/", HandoffRules.declaredAreaProblem ".github/extensions/x/extension.mjs")

/// Everything below `dir` as old as `at`.
let private aged (at: DateTime) (dir: string) =
    for f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories) do File.SetCreationTimeUtc(f, at); File.SetLastWriteTimeUtc(f, at)
    for d in dir :: List.ofArray (Directory.GetDirectories(dir, "*", SearchOption.AllDirectories)) do Directory.SetCreationTimeUtc(d, at); Directory.SetLastWriteTimeUtc(d, at)

[<Fact>]
let ``step next names once what was added or changed there since the session began`` () =
    workspace true (fun ws home ->
        let cards = cards (next ws start)
        let note () = Steps.otherCodeNote ws session cards
        let mine, old = Path.Combine(home, ".claude", "skills", "mine"), Path.Combine(home, ".claude", "dev-mods", "abc", "untouched")
        for m in [ mine; old ] do
            write (Path.Combine(m, ".claude-plugin", "plugin.json")) "{}"
            write (Path.Combine(m, "hooks", "register.ts")) "x"
            aged (DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)) m
        // a plain skill is no code that runs by itself
        write (Path.Combine(home, ".claude", "skills", "plain", "SKILL.md")) "x"
        Assert.Empty(note ())
        File.SetLastWriteTimeUtc(Path.Combine(mine, "hooks", "register.ts"), DateTime.UtcNow.AddMinutes 1.0)
        let line = note () |> Assert.Single
        for part in [ "NOTE"; "mine"; "the human knows" ] do Assert.Contains(part, line)
        Assert.DoesNotContain("untouched", line)
        Assert.DoesNotContain('\n', line)
        Assert.Empty(note ())
        // of the project, and of Copilot
        write (Path.Combine(ws, ".claude", "skills", "here", ".claude-plugin", "plugin.json")) "{}"
        write (Path.Combine(home, ".copilot", "extensions", "ext", "extension.mjs")) "x"
        let more = note () |> Assert.Single
        for part in [ ".claude/skills/here"; "ext"; "mine" ] do Assert.Contains(part, more)
        Assert.DoesNotContain("plain", more)
        Assert.Empty(note ())
        // one that was named and changes again
        File.SetLastWriteTimeUtc(Path.Combine(mine, "hooks", "register.ts"), DateTime.UtcNow.AddMinutes 2.0)
        Assert.Contains("mine", note () |> Assert.Single)
        Assert.Empty(note ()))

[<Fact>]
let ``what came with old file times is named too, and so is another one under a known name`` () =
    let old = DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    let make (dir: string) (at: DateTime) =
        write (Path.Combine(dir, ".claude-plugin", "plugin.json")) "{}"
        write (Path.Combine(dir, "hooks", "register.ts")) "x"
        aged at dir
    workspace true (fun ws home ->
        let skills = Path.Combine(home, ".claude", "skills")
        for name in [ "known"; "swapped" ] do make (Path.Combine(skills, name)) old
        let cards = cards (next ws start)
        let note () = Steps.otherCodeNote ws session cards
        // the run of this workspace began before the test made them, so the list is taken again
        match RunGuard.read ws session "r1" with
        | Ok(Some l) -> Assert.Equal(Ok(), RunGuard.write ws { l with OtherCode = Some(CodePlaces.mods ws |> List.map CodePlaces.stamped) })
        | other -> failwith $"{other}"
        Assert.Empty(note ())
        // mv, cp -p, rsync -a and tar keep the times
        make (Path.Combine(home, "away", "moved")) old
        Directory.Move(Path.Combine(home, "away", "moved"), Path.Combine(skills, "moved"))
        let line = note () |> Assert.Single
        Assert.Contains("moved", line)
        for part in [ "known"; "swapped"; "2020" ] do Assert.DoesNotContain(part, line)
        Assert.Empty(note ())
        make (Path.Combine(home, "away", "swapped")) (old.AddDays -9.0)
        Directory.Delete(Path.Combine(skills, "swapped"), true)
        Directory.Move(Path.Combine(home, "away", "swapped"), Path.Combine(skills, "swapped"))
        Assert.Contains("swapped", note () |> Assert.Single)
        Assert.Empty(note ()))

[<Fact>]
let ``a run keeps the list of what was there when it began`` () =
    workspace true (fun ws home ->
        write (Path.Combine(home, ".copilot", "extensions", "ext", "extension.mjs")) "x"
        match RunGuard.read ws session "r1" with
        | Ok(Some l) ->
            Assert.Equal(None, l.OtherCode) // of an older build
            let l = { l with OtherCode = Some(CodePlaces.mods ws |> List.map CodePlaces.stamped) }
            Assert.Equal(Ok(), RunGuard.write ws l)
            Assert.Equal(Ok(Some l), RunGuard.read ws session "r1")
            Assert.Contains("ext", l.OtherCode.Value |> Assert.Single)
        | other -> failwith $"{other}")

[<Fact>]
let ``the folder of our own plugin is guarded as the others are, and is no change while it is what reins wrote`` () =
    workspace true (fun ws _ ->
        let folder = Registry.claudePluginDirectory ()
        let file = Path.Combine(folder, "reins", "hooks", "register.tsx")
        let blocked () =
            let r = edit ws file
            Assert.Equal(2, r.Code)
            Assert.Contains("take code from", r.Err)
            for command in [ $"echo x > '{file}'"; $"cd '{folder}' && echo x >> reins/hooks/register.tsx"; $"cp -R /tmp/x '{folder}/reins/skills'" ] do Assert.Equal(2, (bash ws command).Code)
            Assert.Equal(0, (call "pre-read" ws ignore "Read" [ "file_path", file ]).Code)
        blocked () // before it is there too
        let cards = cards (next ws start)
        let note () = Steps.otherCodeNote ws session cards
        let write () = match ChatPlugin.write ChatPlugin.claude with Ok _ -> () | Error e -> failwith e
        write ()
        blocked ()
        // written, and by an update written anew, while the run is open
        Assert.Empty(note ())
        File.AppendAllText(file, "// of an older reins")
        write ()
        Assert.Empty(note ())
        File.AppendAllText(file, "// of somebody")
        let line = note () |> Assert.Single
        for part in [ "NOTE"; "claude-plugin"; "the human knows" ] do Assert.Contains(part, line)
        Assert.Empty(note ())
        // another content that keeps the times of the files and of the folders
        let times = [ for e in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories) -> e, File.GetLastWriteTimeUtc e ]
        let text = File.ReadAllText file
        File.WriteAllText(file, text.Replace("// of somebody", "// of who else"))
        for e, at in times do (if Directory.Exists e then Directory.SetLastWriteTimeUtc(e, at) else File.SetLastWriteTimeUtc(e, at))
        Assert.Contains("claude-plugin", note () |> Assert.Single)
        Assert.Empty(note ()))
    workspace false (fun ws _ -> Assert.Equal(0, (edit ws (Path.Combine(Registry.claudePluginDirectory (), "x"))).Code))

[<Fact>]
let ``the canvas for Copilot is no change while it is what reins wrote, and is guarded`` () =
    workspace true (fun ws home ->
        let folder = Path.Combine(home, ".copilot", "extensions", "reins")
        let file = Path.Combine(folder, "server.mjs")
        let cards = cards (next ws start)
        let note () = Steps.otherCodeNote ws session cards
        let write () = match ChatPlugin.write ChatPlugin.copilot with Ok _ -> () | Error e -> failwith e
        write ()
        Assert.Equal(2, (edit ws file).Code)
        Assert.Empty(note ())
        File.AppendAllText(file, "// of an older reins")
        write ()
        Assert.Empty(note ())
        File.AppendAllText(file, "// of somebody")
        Assert.Contains("extensions/reins", note () |> Assert.Single)
        Assert.Empty(note ())
        // not even the mark of ours is left: named as any other extension
        File.WriteAllText(Path.Combine(folder, "extension.mjs"), "x")
        Assert.Contains("extensions/reins", note () |> Assert.Single))

[<Fact>]
let ``a long command with many quotes is read in time that grows with it`` () =
    workspace true (fun ws _ ->
        let measure (text: string) (n: int) =
            let command = "python3 -c \"" + String.replicate n text + "open('a.md','w').write('x')\""
            let clock = Diagnostics.Stopwatch.StartNew()
            Assert.Equal(0, (bash ws command).Code)
            clock.Elapsed.TotalSeconds
        for text in [ "'a'"; "'a b"; "a'"; "`x'y"; "aaaa" ] do
            measure text 100 |> ignore
            // 25 and 100 KB: four times the text, not sixteen times the time; what is quick is not compared
            // The best of three: a machine that stands still for a second makes no command slow, and what grows too fast does so each time
            let best (size: int) = List.min [ for _ in 1..3 -> measure text (size / text.Length) ]
            let short, long = best 25_000, best 100_000
            Assert.True(long < 1.0 || long < 10.0 * short, $"{text}: {short:F2} s, {long:F2} s"))
