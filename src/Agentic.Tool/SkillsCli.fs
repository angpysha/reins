module Agentic.Tool.SkillsCli

// `agentic-tool skills ...` (spec 014 increment C, T085 to T088; FR-078, FR-103 to FR-106; decisions Q-C7, Q-C12,
// Q-C14, Q-C15).
//
// User skills live in one project-layer folder, `.agents/custom/skills/<skill>/`; the binding (class and roles)
// lives in `.agents/custom/skills.yml`, never in the skill. The tool never edits a skill's own files. Every
// verb takes its input and output as parameters (`Ctx`) so tests can feed typed answers and read the output.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.PipelineHome
open Agentic.Tool.SkillMeta

/// WARN above this many est. tokens in a skill's SKILL.md (Q-C14). Printed either way, never a refusal.
let skillTokenWarnLimit = 2000

type Ctx =
    { Target: string
      Catalog: string
      Term: Vendored.Terminal
      /// Runs `apply` for the target (injectable: tests do not need a recommendation).
      RunApply: unit -> int
      Out: string -> unit
      Err: string -> unit }

/// A refusal: every line is printed, exit code 1.
exception Refusal of string list

let private refuse (lines: string list) : 'a = raise (Refusal lines)

let projectSkillsFile (target: string) = Path.Combine(target, ".agents", "custom", "skills.yml")
let projectSkillsDir (target: string) = Path.Combine(target, ".agents", "custom", "skills")
let hostSkillsDir (target: string) = Path.Combine(target, ".agents", "skills")

let private usageAdd =
    "usage: agentic-tool skills add <path> [--all-roles | --roles a,b] [--class run_only|user_command]"

// ---------------------------------------------------------------------------
// Small helpers
// ---------------------------------------------------------------------------

/// Split `args` into positionals, `--flag value` pairs and bare flags. Unknown `--x` is an error.
let private parseArgs
    (valueFlags: string list)
    (boolFlags: string list)
    (args: string list)
    : Result<string list * Map<string, string> * Set<string>, string> =
    let rec go rest pos vals bools =
        match rest with
        | [] -> Ok(List.rev pos, vals, bools)
        | f :: v :: tail when List.contains f valueFlags -> go tail pos (Map.add f v vals) bools
        | [ f ] when List.contains f valueFlags -> Error $"missing value for {f}"
        | f :: tail when List.contains f boolFlags -> go tail pos vals (Set.add f bools)
        | f :: _ when f.StartsWith "--" -> Error $"unknown option {f}"
        | p :: tail -> go tail (p :: pos) vals bools
    go args [] Map.empty Set.empty

let private parseRoles (text: string) : string list =
    text.Split([| ','; ' ' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun s -> s.Trim())
    |> Array.filter (fun s -> s <> "")
    |> Array.distinct
    |> Array.toList

/// Top-level scalar keys of a SKILL.md frontmatter; empty when there is none or it does not parse.
let readFrontmatterKeys (skillFile: string) : Map<string, string> =
    try
        let lines = File.ReadAllLines skillFile
        match lines |> Array.tryFindIndex (fun l -> l.Trim() <> "") with
        | Some s when lines[s].Trim() = "---" ->
            match lines |> Array.skip (s + 1) |> Array.tryFindIndex (fun l -> l.Trim() = "---") with
            | None -> Map.empty
            | Some len ->
                let text = String.Join("\n", lines[s + 1 .. s + len])
                let stream = YamlStream()
                use reader = new StringReader(text)
                stream.Load reader
                if stream.Documents.Count = 0 then
                    Map.empty
                else
                    match stream.Documents[0].RootNode with
                    | :? YamlMappingNode as m ->
                        [ for KeyValue(k, v) in m.Children do
                            match k, v with
                            | (:? YamlScalarNode as ks), (:? YamlScalarNode as vs) ->
                                yield (match ks.Value with null -> "" | x -> x), (match vs.Value with null -> "" | x -> x)
                            | _ -> () ]
                        |> Map.ofList
                    | _ -> Map.empty
        | _ -> Map.empty
    with _ ->
        Map.empty

let private copyTree (src: string) (dst: string) =
    PathSafety.SafeDir.CreateDirectory dst |> ignore
    for dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories) do
        let rel = Path.GetRelativePath(src, dir)
        if not (rel.Split(Path.DirectorySeparatorChar) |> Array.contains ".git") then
            PathSafety.SafeDir.CreateDirectory(Path.Combine(dst, rel)) |> ignore
    for file in Directory.GetFiles(src, "*", SearchOption.AllDirectories) do
        let rel = Path.GetRelativePath(src, file)
        if not (rel.Split(Path.DirectorySeparatorChar) |> Array.contains ".git") then
            PathSafety.SafeFile.Copy(file, Path.Combine(dst, rel), true)

let private samePath (a: string) (b: string) =
    let norm (p: string) = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    String.Equals(norm a, norm b, StringComparison.OrdinalIgnoreCase)

let private packNames (target: string) = Lanes.manifestPacks target

let private loadEntries (ctx: Ctx) : SkillEntry list =
    fst (SkillMeta.load ctx.Catalog (Some ctx.Target) (packNames ctx.Target) Roles.vocabulary)

/// Roles served by the lanes installed in the target (workflow step roles), vocabulary order; the whole
/// vocabulary when no lane resolves.
let installedRoles (ctx: Ctx) : string list =
    try
        let d = Lanes.discover ctx.Catalog (packNames ctx.Target) (Some ctx.Target)
        let used = d.Lanes |> List.collect (fun l -> l.StepRoles |> List.map (fun s -> s.Role)) |> Set.ofList
        match Roles.vocabulary |> List.filter used.Contains with
        | [] -> Roles.vocabulary
        | rs -> rs
    with _ ->
        Roles.vocabulary

let private checkRoles (roles: string list) =
    for r in roles do
        if not (List.contains r Roles.vocabulary) then
            let known = String.Join(", ", Roles.vocabulary)
            refuse [ $"unknown role '{r}' (roles: {known})" ]

// ---------------------------------------------------------------------------
// .agents/custom/skills.yml: one-line entries written by the tool
// ---------------------------------------------------------------------------

let private entryLine (name: string) (cls: string) (binding: RoleBinding) =
    let roles =
        match cls, binding with
        | c, _ when c = classUserCommand -> "[]"
        | _, AllRoles -> "\"*\""
        | _, RoleList rs -> "[" + String.Join(", ", rs) + "]"
    $"  - {{ name: {name}, class: {cls}, roles: {roles} }}"

let private entryRegex (name: string) =
    Regex("^\\s*-\\s*\\{\\s*name:\\s*[\"']?" + Regex.Escape name + "[\"']?\\s*[,}]")

let private skillsFileHeader =
    "# Project skills: bindings only (the skill folders are yours). Managed by agentic-tool skills add|bind|remove.\nversion: 1\nskills:\n"

let private writeText (path: string) (text: string) =
    PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue ".") |> ignore
    PathSafety.SafeFile.WriteAllText(path, text, UTF8Encoding(false))

let private appendEntry (target: string) (line: string) =
    let file = projectSkillsFile target
    let text =
        if File.Exists file then File.ReadAllText(file).Replace("\r\n", "\n") else skillsFileHeader
    let text = Regex.Replace(text, "(?m)^skills:\\s*\\[\\s*\\]\\s*$", "skills:")
    let text = if Regex.IsMatch(text, "(?m)^skills:") then text else text.TrimEnd('\n') + "\nskills:\n"
    let text = if text.EndsWith "\n" then text else text + "\n"
    writeText file (text + line + "\n")

/// Replace (`Some line`) or delete (`None`) the one-line entry of `name`. False when no such line exists.
let private editEntry (target: string) (name: string) (replacement: string option) : bool =
    let file = projectSkillsFile target
    if not (File.Exists file) then
        false
    else
        let lines = File.ReadAllText(file).Replace("\r\n", "\n").Split('\n') |> Array.toList
        let rx = entryRegex name
        if not (lines |> List.exists rx.IsMatch) then
            false
        else
            let edited =
                lines
                |> List.collect (fun l ->
                    if rx.IsMatch l then (match replacement with Some r -> [ r ] | None -> []) else [ l ])
            writeText file (String.Join("\n", edited))
            true

// ---------------------------------------------------------------------------
// skills add (T086)
// ---------------------------------------------------------------------------

let private rolesPrompt (ctx: Ctx) : RoleBinding =
    let roles = installedRoles ctx
    ctx.Out "Roles of the installed lanes:"
    for r in roles do ctx.Out $"  {r}"
    ctx.Out "Bind the skill to: type all (every role, also agents added later), or a comma list such as implement,test:"
    match ctx.Term.ReadLine() with
    | None -> refuse [ "no answer read: nothing added" ]
    | Some answer ->
        let a = answer.Trim()
        if a = "" then refuse [ "no roles chosen: nothing added" ]
        elif a.Equals("all", StringComparison.OrdinalIgnoreCase) || a = "*" then AllRoles
        else
            let rs = parseRoles a
            checkRoles rs
            RoleList rs

let private bindingFlags (ctx: Ctx) =
    let roles = String.Join(", ", installedRoles ctx)
    [ "no terminal and no binding flags: bind the skill with one of"
      "  --all-roles          every role (also agents added later)"
      "  --roles a,b          chosen roles"
      $"roles of the installed lanes: {roles}" ]

/// `skills add <path>`. Exit 0 after apply, 1 on any refusal (nothing written before the checks pass).
let add (ctx: Ctx) (args: string list) : int =
    try
        let pos, vals, bools =
            match parseArgs [ "--roles"; "--class" ] [ "--all-roles" ] args with
            | Ok x -> x
            | Error e -> refuse [ e; usageAdd ]
        let source =
            match pos with
            | [ p ] -> Path.GetFullPath p
            | _ -> refuse [ usageAdd ]
        let cls = vals |> Map.tryFind "--class" |> Option.defaultValue classRunOnly
        if cls <> classRunOnly && cls <> classUserCommand then
            refuse [ $"unknown class '{cls}' (run_only | user_command)" ]
        let allRoles = bools.Contains "--all-roles"
        let rolesFlag = Map.tryFind "--roles" vals
        if allRoles && rolesFlag.IsSome then refuse [ "--all-roles and --roles exclude each other" ]
        if cls = classUserCommand && (allRoles || rolesFlag.IsSome) then
            refuse [ "--class user_command installs only to the host skill directory and takes no role binding: drop --roles / --all-roles" ]
        let flagRoles = rolesFlag |> Option.map parseRoles
        match flagRoles with
        | Some [] -> refuse [ "--roles needs at least one role" ]
        | Some rs -> checkRoles rs
        | None -> ()
        // The skill itself: read only, never edited.
        if not (Directory.Exists source) then refuse [ $"not a skill folder: {source}" ]
        let skillFile = Path.Combine(source, "SKILL.md")
        if not (File.Exists skillFile) then refuse [ $"{skillFile} not found: a skill folder holds a SKILL.md" ]
        let fm = readFrontmatterKeys skillFile
        let field (k: string) = fm |> Map.tryFind k |> Option.map (fun s -> s.Trim()) |> Option.defaultValue ""
        let name = field "name"
        if name = "" then refuse [ $"{skillFile}: frontmatter has no name" ]
        if cls = classUserCommand && hasAppliesTo skillFile then
            refuse [ $"{skillFile} has applies_to, which makes it an instruction module (run_only, per agent); a user_command skill takes none (FR-084). Remove applies_to, or add it without --class user_command" ]
        if field "description" = "" then refuse [ $"{skillFile}: frontmatter has no description" ]
        if not (Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._-]*$")) || name.Contains ".." then
            refuse [ $"skill name '{name}' is not usable as a folder name (letters, digits, '.', '_', '-')" ]
        // No silent override of a catalog, vendored or already added skill.
        let entries = loadEntries ctx
        match entries |> List.tryFind (fun e -> e.Name = name) with
        | Some e when e.Layer = "project" ->
            refuse [ $"a project skill named '{name}' already exists; change it with: agentic-tool skills bind {name} ..., or remove it first" ]
        | Some e -> refuse [ $"name collision: '{name}' is a {e.Layer} skill; rename your skill (no silent override)" ]
        | None -> ()
        let catalogDirs =
            [ yield Path.Combine(ctx.Catalog, "core", "skills", name)
              let packsDir = Path.Combine(ctx.Catalog, "packs")
              if Directory.Exists packsDir then
                  for p in Directory.GetDirectories packsDir do
                      yield Path.Combine(p, "skills", name) ]
        if catalogDirs |> List.exists Directory.Exists then
            refuse [ $"name collision: the catalog ships a skill folder named '{name}'; rename your skill (no silent override)" ]
        let dest = Path.Combine(projectSkillsDir ctx.Target, name)
        if Directory.Exists dest && not (samePath source dest) then
            refuse [ $"{dest} already exists; remove it or pick another skill name" ]
        let hostDest = Path.Combine(hostSkillsDir ctx.Target, name)
        if cls = classUserCommand then
            let hosts =
                try HostDetect.resolveHosts ctx.Target None |> List.map HostDetect.hostToString with _ -> []
            if List.contains "claude" hosts then
                match Map.tryFind "disable-model-invocation" fm with
                | Some v when v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) -> ()
                | _ ->
                    refuse [ $"a user_command skill on a claude host needs the marker; the tool never edits your skill. Add this line to the frontmatter of {skillFile}, then run the command again:"
                             "disable-model-invocation: true" ]
            if Directory.Exists hostDest && Placement.hashFiles hostDest <> Placement.hashFiles source then
                refuse [ $"{hostDest} already exists and differs from the skill; remove it or pick another name" ]
        // Size in est. tokens (SKILL.md, LF bytes), WARN above the limit.
        let bytes = Encoding.UTF8.GetByteCount(File.ReadAllText(skillFile).Replace("\r\n", "\n"))
        let tokens = Budget.estTokens bytes
        ctx.Out $"skill '{name}': {tokens} est. tokens (SKILL.md)"
        if tokens > skillTokenWarnLimit then
            ctx.Err $"WARN skill '{name}' is {tokens} est. tokens, above {skillTokenWarnLimit}: every agent bound to it loads it when needed; consider splitting it"
        // The binding.
        let binding =
            if cls = classUserCommand then RoleList []
            elif allRoles then AllRoles
            else
                match flagRoles with
                | Some rs -> RoleList rs
                | None when ctx.Term.Interactive -> rolesPrompt ctx
                | None -> refuse (bindingFlags ctx @ [ usageAdd ])
        // Nothing was refused: write.
        if not (samePath source dest) then copyTree source dest
        appendEntry ctx.Target (entryLine name cls binding)
        if cls = classUserCommand then
            if not (Directory.Exists hostDest) then copyTree dest hostDest
        let shown =
            match binding with
            | AllRoles -> "all roles (*)"
            | RoleList [] -> "host skill directory"
            | RoleList rs -> String.Join(",", rs)
        ctx.Out $"OK added skill '{name}' (class {cls}, {shown}) at .agents/custom/skills/{name}"
        // RunApply ends with the host sync, so the host skill directories already list the skill (D9).
        ctx.RunApply()
    with Refusal lines ->
        for l in lines do ctx.Err l
        1

// ---------------------------------------------------------------------------
// skills bind, remove, list (T087)
// ---------------------------------------------------------------------------

/// The project-layer entry `name`; a catalog or vendored skill (binding comes from the catalog) or an unknown
/// name is a refusal.
let private projectEntryOrRefuse (ctx: Ctx) (name: string) : SkillEntry =
    let entries = loadEntries ctx
    match entries |> List.tryFind (fun e -> e.Name = name && e.Layer = "project") with
    | Some e -> e
    | None ->
        match entries |> List.tryFind (fun e -> e.Name = name) with
        | Some e ->
            refuse [ $"'{name}' is a {e.Layer} skill: its class and roles come from the catalog; only project skills (agentic-tool skills add) can be changed here" ]
        | None -> refuse [ $"unknown skill '{name}' (see: agentic-tool skills list)" ]

/// `skills bind <skill> --roles a,b | --all-roles`: rewrite the binding, then apply.
let bind (ctx: Ctx) (args: string list) : int =
    try
        let pos, vals, bools =
            match parseArgs [ "--roles" ] [ "--all-roles" ] args with
            | Ok x -> x
            | Error e -> refuse [ e; "usage: agentic-tool skills bind <skill> --roles a,b | --all-roles" ]
        let name =
            match pos with
            | [ n ] -> n
            | _ -> refuse [ "usage: agentic-tool skills bind <skill> --roles a,b | --all-roles" ]
        let e = projectEntryOrRefuse ctx name
        if e.Class = classUserCommand then
            refuse [ $"'{name}' is a user_command skill: it takes no role binding (it lives in the host skill directory)" ]
        let rolesFlag = Map.tryFind "--roles" vals |> Option.map parseRoles
        let binding =
            match bools.Contains "--all-roles", rolesFlag with
            | true, Some _ -> refuse [ "--all-roles and --roles exclude each other" ]
            | true, None -> AllRoles
            | false, Some [] -> refuse [ "--roles needs at least one role" ]
            | false, Some rs ->
                checkRoles rs
                RoleList rs
            | false, None -> refuse (bindingFlags ctx)
        if not (editEntry ctx.Target name (Some(entryLine name classRunOnly binding))) then
            refuse [ $"the entry of '{name}' in .agents/custom/skills.yml is not in the one-line form the tool writes; edit that file by hand" ]
        let shown =
            match binding with
            | AllRoles -> "all roles (*)"
            | RoleList rs -> String.Join(",", rs)
        ctx.Out $"OK bound skill '{name}' to {shown}"
        ctx.RunApply()
    with Refusal lines ->
        for l in lines do ctx.Err l
        1

/// `skills remove <skill> [--delete-source]`: drop the binding (and the source only on request), then apply,
/// which removes the tool-owned copies.
let remove (ctx: Ctx) (args: string list) : int =
    try
        let pos, _, bools =
            match parseArgs [] [ "--delete-source" ] args with
            | Ok x -> x
            | Error e -> refuse [ e; "usage: agentic-tool skills remove <skill> [--delete-source]" ]
        let name =
            match pos with
            | [ n ] -> n
            | _ -> refuse [ "usage: agentic-tool skills remove <skill> [--delete-source]" ]
        let e = projectEntryOrRefuse ctx name
        let source = Path.Combine(projectSkillsDir ctx.Target, name)
        if not (editEntry ctx.Target name None) then
            refuse [ $"the entry of '{name}' in .agents/custom/skills.yml is not in the one-line form the tool writes; edit that file by hand" ]
        // The host copy of a user_command skill is tool-owned only while it equals the source.
        let hostCopy = Path.Combine(hostSkillsDir ctx.Target, name)
        if e.Class = classUserCommand && Directory.Exists hostCopy then
            if not (Directory.Exists source) || Placement.hashFiles source = Placement.hashFiles hostCopy then
                PathSafety.SafeDir.Delete(hostCopy, true)
                ctx.Out $"removed .agents/skills/{name}"
            else
                ctx.Err $"WARN .agents/skills/{name} differs from the source; kept"
        ctx.Out $"OK removed the binding of skill '{name}'"
        if bools.Contains "--delete-source" then
            if Directory.Exists source then
                PathSafety.SafeDir.Delete(source, true)
                ctx.Out $"deleted the source .agents/custom/skills/{name}"
        else
            ctx.Out $"the source .agents/custom/skills/{name} is kept (--delete-source removes it)"
        ctx.RunApply()
    with Refusal lines ->
        for l in lines do ctx.Err l
        1

type Row =
    { Name: string
      Layer: string
      Class: string
      /// `-` for a user_command skill, `*` for every role, else the roles joined by `,`.
      Roles: string
      /// `host` for a user_command skill, else the agent folders holding copies (`-` when none).
      Location: string }

/// Rows of `skills list`: every skill (not modules, not support folders), by name.
let rows (ctx: Ctx) : Row list =
    let lock = Placement.readLock (Placement.lockPath ctx.Target)
    loadEntries ctx
    |> List.filter (fun e -> not (isModule e) && not e.Support)
    |> List.sortWith (fun a b ->
        match String.CompareOrdinal(a.Name, b.Name) with
        | 0 -> String.CompareOrdinal(a.Layer, b.Layer)
        | c -> c)
    |> List.map (fun e ->
        let roles, location =
            if e.Class = classUserCommand then
                "-", "host"
            else
                let roles =
                    match e.Roles with
                    | AllRoles -> "*"
                    | RoleList rs -> String.Join(",", rs)
                let agents =
                    lock.Entries
                    |> List.filter (fun i -> i.Kind = Placement.kindSkill && i.Name = e.Name)
                    |> List.map (fun i -> i.Agent)
                    |> List.distinct
                    |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                roles, (if agents.IsEmpty then "-" else String.Join(",", agents))
        { Name = e.Name
          Layer = e.Layer
          Class = (if e.Class = "" then "-" else e.Class)
          Roles = roles
          Location = location })

/// `skills list [--json]`.
let list (ctx: Ctx) (args: string list) : int =
    match parseArgs [] [ "--json" ] args with
    | Error e ->
        ctx.Err e
        1
    | Ok(extra, _, _) when not extra.IsEmpty ->
        ctx.Err "usage: agentic-tool skills list [--json]"
        1
    | Ok(_, _, bools) ->
        let rs = rows ctx
        if bools.Contains "--json" then
            let arr = JsonArray()
            for r in rs do
                let o = JsonObject()
                o["name"] <- JsonValue.Create(r.Name)
                o["layer"] <- JsonValue.Create(r.Layer)
                o["class"] <- JsonValue.Create(r.Class)
                o["roles"] <- JsonValue.Create(r.Roles)
                o["location"] <- JsonValue.Create(r.Location)
                arr.Add(o)
            ctx.Out(arr.ToJsonString(JsonSerializerOptions(WriteIndented = true, NewLine = "\n")))
        else
            let w (f: Row -> string) (head: string) = max head.Length (rs |> List.map (f >> String.length) |> List.fold max 0)
            let wn, wl, wc, wr = w (fun r -> r.Name) "NAME", w (fun r -> r.Layer) "LAYER", w (fun r -> r.Class) "CLASS", w (fun r -> r.Roles) "ROLES"
            let line (a: string) (b: string) (c: string) (d: string) (e: string) =
                $"{a.PadRight wn}  {b.PadRight wl}  {c.PadRight wc}  {d.PadRight wr}  {e}".TrimEnd()
            ctx.Out(line "NAME" "LAYER" "CLASS" "ROLES" "LOCATION")
            for r in rs do ctx.Out(line r.Name r.Layer r.Class r.Roles r.Location)
        0

// ---------------------------------------------------------------------------
// Entry
// ---------------------------------------------------------------------------

let private usage =
    [ "usage: agentic-tool skills <add|bind|remove|list|outdated|update> ..."
      usageAdd
      "       agentic-tool skills bind <skill> --roles a,b | --all-roles"
      "       agentic-tool skills remove <skill> [--delete-source]"
      "       agentic-tool skills list [--json]"
      "       agentic-tool skills outdated [--source ID]"
      "       agentic-tool skills update <source> [--accept <commit>]" ]

/// Dispatch `skills <verb> ...`. `--target DIR` is taken out first; default is the current directory.
let runWith
    (term: Vendored.Terminal)
    (applyFor: string -> string -> int)
    (out: string -> unit)
    (err: string -> unit)
    (catalogFor: string -> string)
    (now: DateTimeOffset)
    (args: string list)
    : int =
    let rec takeTarget (rest: string list) (kept: string list) (target: string option) =
        match rest with
        | [] -> Ok(List.rev kept, target)
        | "--target" :: v :: tail -> takeTarget tail kept (Some(Path.GetFullPath v))
        | [ "--target" ] -> Error "missing value for --target"
        | x :: tail -> takeTarget tail (x :: kept) target
    match takeTarget args [] None with
    | Error e ->
        err e
        1
    | Ok(rest, target) ->
        let target = target |> Option.defaultValue (Directory.GetCurrentDirectory())
        let catalog = catalogFor target
        let ctx =
            { Target = target
              Catalog = catalog
              Term = term
              RunApply = fun () -> applyFor target catalog
              Out = out
              Err = err }
        match rest with
        | "add" :: a -> add ctx a
        | "bind" :: a -> bind ctx a
        | "remove" :: a -> remove ctx a
        | "list" :: a -> list ctx a
        | "outdated" :: a ->
            match parseArgs [ "--source" ] [] a with
            | Ok([], vals, _) -> Vendored.outdated catalog target (Map.tryFind "--source" vals) now out err
            | Ok _ -> err "usage: agentic-tool skills outdated [--source ID]"; 1
            | Error e -> err e; 1
        | "update" :: a ->
            if List.contains "--yes" a then
                err "there is no --yes: review the diff, then type yes in a terminal, or pass --accept <commit> (the commit the diff names)"
                1
            else
                match parseArgs [ "--accept" ] [] a with
                | Ok([ id ], vals, _) -> Vendored.update catalog target id (Map.tryFind "--accept" vals) term now out err
                | Ok _ -> err "usage: agentic-tool skills update <source> [--accept <commit>]"; 1
                | Error e -> err e; 1
        | _ ->
            for l in usage do err l
            1

/// Apply, then the host sync apply's own command runs (D9): a `user_command` skill reaches `.claude/skills/` and
/// `.cursor/skills/` in the same command. A failed sync names the command to run.
let applyThenSync (apply: unit -> int) (sync: unit -> int) (err: string -> unit) (target: string) : int =
    match apply () with
    | 0 ->
        match sync () with
        | 0 -> 0
        | _ ->
            err $"WARN the host sync after apply failed; the host skill directories are not updated yet; run: agentic-tool sync --target {quote target}"
            1
    | code -> code

/// The real console entry (Program.fs). `sync target` runs the host sync (`agentic-tool sync`) after apply (D9).
let runCli (sync: string -> int) (args: string list) : int =
    let applyFor (target: string) (catalog: string) =
        applyThenSync
            (fun () -> Apply.runApply target catalog None false ({ PreserveUser = None; Force = false }: OverlayPreserve.OverlayCliFlags) None)
            (fun () -> sync target)
            (fun s -> eprintfn "%s" s)
            target
    runWith
        (Vendored.consoleTerminal ())
        applyFor
        (fun s -> printfn "%s" s)
        (fun s -> eprintfn "%s" s)
        resolveTargetHome
        DateTimeOffset.UtcNow
        args
