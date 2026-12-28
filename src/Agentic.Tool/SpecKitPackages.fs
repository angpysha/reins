module Agentic.Tool.SpecKitPackages

open System
open System.IO
open System.Text.Json
open Agentic.Tool.PipelineHome

type CatalogRef =
    { Name: string
      Url: string
      InstallAllowed: bool }

type PackageEntry =
    { Id: string
      Kind: string
      Source: string
      Path: string option
      Catalog: CatalogRef option
      Includes: string list
      /// Presets: Spec Kit's resolution priority (a lower number has precedence). Of the presets that append to one
      /// command, the one with the higher number comes first in the installed text.
      Priority: int option
      /// "<manifest.path>=<value>", as in tools.yml: the package is for projects where it holds, and is removed where it does not.
      AppliesIf: (string * string) option }

type EntryStatus =
    | Ok
    | Failed
    | Skipped

type EntryResult =
    { Id: string
      Status: EntryStatus
      Message: string }

let private tryGetString (el: JsonElement) (name: string) =
    match el.TryGetProperty(name) with
    | true, p when p.ValueKind = JsonValueKind.String -> Some(p.GetString())
    | _ -> None

let private tryGetBool (el: JsonElement) (name: string) (defaultValue: bool) =
    match el.TryGetProperty(name) with
    | true, p when p.ValueKind = JsonValueKind.True -> true
    | true, p when p.ValueKind = JsonValueKind.False -> false
    | _ -> defaultValue

let private getStringList (el: JsonElement) (name: string) =
    match el.TryGetProperty(name) with
    | true, p when p.ValueKind = JsonValueKind.Array ->
        p.EnumerateArray()
        |> Seq.choose (fun x ->
            if x.ValueKind = JsonValueKind.String then Some(x.GetString()) else None)
        |> Seq.toList
    | _ -> []

let private parseCatalog (el: JsonElement) =
    match el.TryGetProperty("catalog") with
    | true, c when c.ValueKind = JsonValueKind.Object ->
        match tryGetString c "name", tryGetString c "url" with
        | Some name, Some url when not (String.IsNullOrWhiteSpace name || String.IsNullOrWhiteSpace url) ->
            Some
                { Name = name
                  Url = url
                  InstallAllowed = tryGetBool c "install_allowed" true }
        | _ -> None
    | _ -> None

let private parseEntry (el: JsonElement) =
    let id = tryGetString el "id" |> Option.defaultValue ""
    let kind = tryGetString el "kind" |> Option.defaultValue ""
    let source = tryGetString el "source" |> Option.defaultValue ""
    let path = tryGetString el "path"
    let priority =
        tryGetString el "priority"
        |> Option.bind (fun s -> match Int32.TryParse s with | true, n when n > 0 -> Some n | _ -> None)
    let appliesIf =
        tryGetString el "applies_if"
        |> Option.bind (fun s ->
            match s.IndexOf '=' with
            | i when i > 0 -> Some(s.Substring(0, i).Trim(), s.Substring(i + 1).Trim())
            | _ -> raise (InvalidOperationException($"packages.yml: {id}: applies_if must be '<manifest.path>=<value>'")))
    { Id = id
      Kind = kind.ToLowerInvariant()
      Source = source.ToLowerInvariant()
      Path = path
      Catalog = parseCatalog el
      Includes = getStringList el "includes"
      Priority = priority
      AppliesIf = appliesIf }

/// A YAML file (YamlDotNet) re-serialized as JSON for System.Text.Json; every scalar but true/false is a string.
let private loadYaml (filePath: string) : JsonDocument =
    let yaml =
        try
            use reader = new StreamReader(filePath)
            YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<obj>(reader)
        with ex ->
            raise (InvalidOperationException($"Failed to parse {Path.GetFileName filePath}: {ex.Message}"))

    // YamlDotNet yields Dictionary<object,object>/List<object>/string: JSON-serialize via a normalized tree.
    let rec normalize (v: obj) : obj =
        match v with
        | :? System.Collections.IDictionary as d ->
            let o = System.Collections.Generic.Dictionary<string, obj>()
            for k in d.Keys do o[string k] <- normalize d[k]
            box o
        | :? System.Collections.IList as l when not (v :? string) ->
            box [| for i in l -> normalize i |]
        | :? string as s ->
            match s.ToLowerInvariant() with
            | "true" -> box true
            | "false" -> box false
            | _ -> box s
        | null -> null
        | x -> x

    JsonDocument.Parse(JsonSerializer.Serialize(normalize yaml))

let loadPackageFile (filePath: string) : PackageEntry list =
    if not (File.Exists(filePath)) then
        raise (FileNotFoundException($"Package list not found: {filePath}"))

    use doc = loadYaml filePath
    let root = doc.RootElement
    match root.ValueKind, root.TryGetProperty("packages") with
    | JsonValueKind.Object, (true, arr) when arr.ValueKind = JsonValueKind.Array ->
        arr.EnumerateArray() |> Seq.map parseEntry |> Seq.toList
    | _ -> []

let defaultPackagesFile (pipelineHome: string) =
    Path.Combine(pipelineHome, "speckit-tools", "packages.yml")

let private resolveLocalPath (pipelineHome: string) (relOrAbs: string) =
    if Path.IsPathRooted(relOrAbs) then
        normalizePath relOrAbs
    else
        normalizePath (Path.Combine(pipelineHome, "speckit-tools", relOrAbs))

let private byId (entries: PackageEntry list) =
    entries
    |> List.groupBy (fun e -> e.Id)
    |> List.map (fun (id, xs) -> id, List.head xs)
    |> Map.ofList

/// Expand bundles (includes) in order; dedupe keeping first occurrence.
let expandEntries (all: PackageEntry list) (selected: PackageEntry list) =
    let map = byId all
    let seen = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let acc = ResizeArray<PackageEntry>()

    let rec visit (e: PackageEntry) =
        if seen.Add(e.Id) then
            if e.Kind = "bundle" then
                for childId in e.Includes do
                    match map.TryFind(childId) with
                    | Some child -> visit child
                    | None ->
                        acc.Add(
                            { Id = childId
                              Kind = "missing"
                              Source = "local"
                              Path = None
                              Catalog = None
                              Includes = []
                              Priority = None
                              AppliesIf = None }
                        )
            else
                acc.Add(e)

    for e in selected do
        visit e

    acc |> Seq.toList

// ---------------------------------------------------------------------------
// Presets of the catalog in a project (spec 011)
//
// Spec Kit registers presets for its active integration only, reports "already installed" whatever is installed, has no
// `--force` for presets, and after `preset remove` leaves the text in a command that another preset still extends
// (specify 0.16.4). So the state is read from the files, a preset that differs is removed and added again, and after a
// change `integration use` writes the commands of every installed integration again, the active one last. What these calls
// take from the user is kept by SpecKitBackup.
// ---------------------------------------------------------------------------

type private InstalledPreset = { Priority: int; Enabled: bool }

let private installedPresets (target: string) : Map<string, InstalledPreset> =
    let path = Path.Combine(target, ".specify", "presets", ".registry")
    try
        use doc = JsonDocument.Parse(File.ReadAllText path)
        Map.ofList
            [ for p in doc.RootElement.GetProperty("presets").EnumerateObject() do
                  if p.Value.ValueKind = JsonValueKind.Object then
                      let priority =
                          match p.Value.TryGetProperty "priority" with
                          | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt32()
                          | _ -> 10
                      yield p.Name, { Priority = priority; Enabled = tryGetBool p.Value "enabled" true } ]
    with _ ->
        Map.empty

let private presetDir (target: string) (id: string) = Path.Combine(target, ".specify", "presets", id)

/// Files of a package folder by relative path; names with a leading dot (Spec Kit's `.composed/`, `.DS_Store`) are left out.
let private packageFiles (dir: string) : Map<string, string> =
    if not (Directory.Exists dir) then
        Map.empty
    else
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        |> Array.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'), f)
        |> Array.filter (fun (rel, _) -> not (rel.Split('/') |> Array.exists (fun s -> s.StartsWith '.')))
        |> Map.ofArray

let private samePackage (a: string) (b: string) =
    let x, y = packageFiles a, packageFiles b
    let names (m: Map<string, string>) = m |> Map.toList |> List.map fst
    names x = names y
    && x |> Map.forall (fun rel file -> File.ReadAllBytes(file).AsSpan().SequenceEqual(ReadOnlySpan(File.ReadAllBytes y[rel])))

let private plain (text: string) = text.Replace("\r\n", "\n").Trim()

/// The commands a preset extends, as Spec Kit reads them (`provides.templates` entries of type `command`), and the text
/// it adds to each.
let presetCommands (dir: string) : (string * string) list =
    use doc = loadYaml (Path.Combine(dir, "preset.yml"))
    match doc.RootElement.TryGetProperty "provides" with
    | true, provides when provides.ValueKind = JsonValueKind.Object ->
        match provides.TryGetProperty "templates" with
        | true, items when items.ValueKind = JsonValueKind.Array ->
            [ for i in items.EnumerateArray() do
                  match tryGetString i "type", tryGetString i "name", tryGetString i "file" with
                  | Some "command", Some name, Some file -> yield name, plain (File.ReadAllText(Path.Combine(dir, file)))
                  | _ -> () ]
        | _ -> []
    | _ -> []

/// The file that holds a command (`speckit.tasks`) in an installed integration, from Spec Kit's own record of it; without a
/// readable record, the one in the folders of that host.
let commandFile (target: string) (integration: string) (command: string) : string option =
    let stem = Text.RegularExpressions.Regex.Escape(command.Replace("speckit.", ""))
    let pattern = $@"(^|/)speckit[.-]{stem}(/SKILL\.md|(\.agent)?\.[a-z]+)$"
    let inFolders () =
        [ for folder in SpecKitReady.commandFolders integration do
              let dir = Path.Combine(target, folder)
              if Directory.Exists dir then
                  for e in Directory.GetFileSystemEntries dir |> Array.sort do
                      let rel = $"{folder}/{Path.GetFileName e}"
                      yield (if Directory.Exists e then $"{rel}/SKILL.md" else rel) ]
        |> List.filter (fun f -> File.Exists(Path.Combine(target, f)))
    let find = List.tryFind (fun (f: string) -> Text.RegularExpressions.Regex.IsMatch(f, pattern) && not (f.EndsWith(".prompt.md", StringComparison.Ordinal)))
    find (SpecKitReady.integrationFiles target integration) |> Option.orElseWith (fun () -> find (inFolders ()))

/// What replaces a whole command above our presets, as `PresetResolver.collect_all_layers` of Spec Kit looks for it.
type Hider =
    /// An enabled preset that goes before ours, with `strategy: replace` for the command, and its priority.
    | UserPreset of string * int
    /// A file of the project, relative to it.
    | OverrideFile of string

/// One command of one integration that is not what the catalog's presets make of it.
type CommandGap =
    { Integration: string
      Command: string
      /// The file, or None when Spec Kit has no record of one.
      File: string option
      Preset: string
      /// The preset belongs to a tracker (`applies_if`).
      Conditional: bool
      Problem: string
      /// What of the user's hides the text, so that writing the commands again cannot bring it back.
      HiddenBy: Hider option }

let private localPresets (entries: PackageEntry list) =
    entries |> List.filter (fun e -> e.Kind = "preset" && e.Source = "local" && e.Path.IsSome)

let private presetSource (pipelineHome: string) (entry: PackageEntry) = resolveLocalPath pipelineHome (defaultArg entry.Path "")

/// The strategy of a command in a preset: of its entry in `preset.yml`, else of the front matter of its file, else `replace`.
/// None when the preset has nothing for the command.
let private strategyOf (dir: string) (command: string) : string option =
    let frontMatter (file: string) =
        try
            let lines = File.ReadAllLines file
            if lines.Length = 0 || lines[0].TrimEnd() <> "---" then None
            else
                lines
                |> Seq.skip 1
                |> Seq.takeWhile (fun l -> l.TrimEnd() <> "---")
                |> Seq.tryPick (fun l ->
                    let m = Text.RegularExpressions.Regex.Match(l, "^strategy\\s*:\\s*[\"']?([A-Za-z]+)")
                    if m.Success then Some(m.Groups[1].Value.ToLowerInvariant()) else None)
        with _ -> None
    let entry =
        try
            use doc = loadYaml (Path.Combine(dir, "preset.yml"))
            doc.RootElement.GetProperty("provides").GetProperty("templates").EnumerateArray()
            |> Seq.tryFind (fun i -> tryGetString i "type" = Some "command" && tryGetString i "name" = Some command)
            |> Option.map (fun i -> tryGetString i "strategy", tryGetString i "file")
        with _ -> None
    match entry with
    | Some(Some s, Some f) when File.Exists(Path.Combine(dir, f)) -> Some(s.ToLowerInvariant())
    | Some(None, Some f) when File.Exists(Path.Combine(dir, f)) -> Some(defaultArg (frontMatter (Path.Combine(dir, f))) "replace")
    | Some _ -> None
    | None ->
        let file = Path.Combine(dir, "commands", command + ".md")
        if File.Exists file then Some(defaultArg (frontMatter file) "replace") else None

/// What hides the text of preset `ours` in a command, if anything does. Of two presets the one with the lower number goes
/// first, then the one whose id comes first.
let private hiderOf (target: string) (installed: Map<string, InstalledPreset>) (ours: string) (priority: int) (command: string) : Hider option =
    let file = $".specify/templates/overrides/{command}.md"
    if File.Exists(Path.Combine(target, file)) then
        Some(OverrideFile file)
    else
        let at = installed.TryFind ours |> Option.map (fun p -> p.Priority) |> Option.defaultValue priority
        installed
        |> Map.toList
        |> List.filter (fun (id, p) -> p.Enabled && id <> ours && (p.Priority < at || p.Priority = at && String.CompareOrdinal(id, ours) < 0))
        |> List.sortBy (fun (id, p) -> p.Priority, id)
        |> List.tryPick (fun (id, p) -> if strategyOf (presetDir target id) command = Some "replace" then Some(UserPreset(id, p.Priority)) else None)

/// What is wrong with the commands of `integrations`: a missing, old or misplaced preset text, or the text of a preset
/// that does not apply to this project. Reads files only. A preset the user disabled is not looked at.
let commandGaps (pipelineHome: string) (target: string) (entries: PackageEntry list) (integrations: string list) : CommandGap list =
    let installed = installedPresets target
    let presets =
        localPresets entries
        |> List.filter (fun e -> match installed.TryFind e.Id with Some p -> p.Enabled | None -> true)
        |> List.map (fun e -> e, Tools.conditionHolds target e.AppliesIf, presetCommands (presetSource pipelineHome e))
    let commands = presets |> List.collect (fun (_, _, cs) -> cs |> List.map fst) |> List.distinct
    [ for key in integrations do
          for command in commands do
              let file = commandFile target key command
              let text =
                  file
                  |> Option.map (fun f -> Path.Combine(target, f))
                  |> Option.filter File.Exists
                  |> Option.map (File.ReadAllText >> plain)
              let gap (e: PackageEntry) problem =
                  { Integration = key; Command = command; File = file; Preset = e.Id; Conditional = e.AppliesIf.IsSome; Problem = problem; HiddenBy = None }
              let textGap (e: PackageEntry) problem =
                  { gap e problem with HiddenBy = hiderOf target installed e.Id (defaultArg e.Priority 10) command }
              let texts =
                  presets
                  |> List.choose (fun (e, applies, cs) -> cs |> List.tryFind (fun (c, _) -> c = command) |> Option.map (fun (_, t) -> e, applies, t))
                  |> List.sortByDescending (fun (e, _, _) -> defaultArg e.Priority 10)
              match text with
              | None -> for (e, applies, _) in texts do if applies then yield gap e "the command file is missing"
              | Some body ->
                  let mutable from = 0
                  for (e, applies, wanted) in texts do
                      let at = body.IndexOf(wanted, StringComparison.Ordinal)
                      let heading = wanted.Split('\n').[0]
                      let present = body.Contains(heading, StringComparison.Ordinal)
                      if applies then
                          if at < 0 then yield textGap e (if present then "it has another version of the preset text" else "it lacks the preset text")
                          elif at < from then yield gap e "the preset texts are in the wrong order"
                          from <- max from at
                      elif present then
                          yield gap e "it still has the text of a preset that does not apply to this project" ]

/// Presets of the list that apply to this project and are installed, but that the user disabled (`specify preset disable`).
let disabledPresets (target: string) (entries: PackageEntry list) : PackageEntry list =
    let installed = installedPresets target
    localPresets entries
    |> List.filter (fun e -> Tools.conditionHolds target e.AppliesIf && (match installed.TryFind e.Id with Some p -> not p.Enabled | None -> false))

let gapText (g: CommandGap) =
    let file = defaultArg g.File "no command file"
    $"{g.Integration}: {g.Command} ({file}), preset {g.Preset}: {g.Problem}"

/// One text per command for the gaps the user made by a preset or a file of their own, and what they can do.
let hiddenTexts (entries: PackageEntry list) (gaps: CommandGap list) : string list =
    // A preset goes after ours with a number above every one of them.
    let after = (localPresets entries |> List.map (fun e -> defaultArg e.Priority 10) |> List.fold max 10) + 1
    gaps
    |> List.filter (fun g -> g.HiddenBy.IsSome)
    |> List.groupBy (fun g -> g.Command, g.HiddenBy)
    |> List.map (fun ((command, hider), gs) ->
        let presets = csv (gs |> List.map (fun g -> g.Preset) |> List.distinct)
        let files = csv (gs |> List.map (fun g -> defaultArg g.File g.Integration) |> List.distinct)
        let why, way =
            match hider with
            | Some(UserPreset(id, priority)) ->
                $"your preset {id} (priority {priority}) replaces the whole command",
                $"let it go under ours (specify preset set-priority {id} {after}) or switch it off (specify preset disable {id}), then run reins update; or put the text of these presets into it"
            | Some(OverrideFile f) -> $"your file {f} replaces the whole command", "put the text of these presets into it, or delete it and run reins update"
            | None -> "", ""
        $"{command} ({files}) does not have the text of {presets}, because {why}. reins update leaves it so. If you want the text: {way}")

/// Identifies gaps and everything that decides whether writing the commands again can close them: the command files, the
/// installed presets, the texts wanted and the version of `specify`.
let private gapFingerprint (pipelineHome: string) (target: string) (entries: PackageEntry list) (gaps: CommandGap list) : string =
    let content (path: string) = if File.Exists path then Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes path)) else "-"
    let parts =
        [ yield defaultArg (SpecKitReady.cliVersion ()) "-"
          yield content (Path.Combine(target, ".specify", "presets", ".registry"))
          for e in localPresets entries do
              for (command, text) in presetCommands (presetSource pipelineHome e) do yield $"{e.Id} {command} {text}"
          for g in gaps do
              yield gapText g
              match g.File with
              | Some f -> yield content (Path.Combine(target, f))
              | None -> () ]
    Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(String.Join("\n", parts))))

/// The commands were written again for exactly these gaps, and they stayed.
let rewriteDidNotHelp (pipelineHome: string) (target: string) (entries: PackageEntry list) (gaps: CommandGap list) : bool =
    match (SpecKitBackup.readState target).Unrepaired with
    | Some known -> known = gapFingerprint pipelineHome target entries (gaps |> List.filter (fun g -> g.HiddenBy.IsNone))
    | None -> false

let notHelpedText (g: CommandGap) =
    $"writing the commands again was tried and did not help, and nothing changed since, so reins update does not repeat it; see what Spec Kit says: specify integration use {g.Integration}, then specify preset list"

let private runSync (specify: SpecKitReady.Runner) (pipelineHome: string) (target: string) (entries: PackageEntry list) : EntryResult list =
    SpecKitBackup.guarded target specify
    <| fun run ->
    let result id status message = { Id = id; Status = status; Message = message }
    let integrations = SpecKitReady.installedIntegrations target
    let hostProblems = ResizeArray<string>()
    let updateState = SpecKitBackup.updateState target

    // A run that was killed, or whose last switch failed, left the integration of another host active.
    let active =
        let now = SpecKitReady.activeIntegration target
        let state = SpecKitBackup.readState target
        match state.Active with
        | Some before when now <> Some before && List.contains before integrations && (now.IsNone || List.contains now.Value state.Switched) ->
            match run [ "integration"; "use"; before ] with
            | true, _ ->
                printfn "OK the active Spec Kit integration is %s again; an earlier run that did not finish had left %s" before (defaultArg now "none")
                updateState (fun s -> { s with Active = None; Switched = [] })
                Some before
            | false, message ->
                let left = defaultArg now "none"
                hostProblems.Add $"an earlier run left the wrong Spec Kit integration active ({left}, not {before}), and `specify integration use {before}` failed: {SpecKitReady.oneLine message}"
                Some before
        | Some _ ->
            // It is back, or the user chose another one since.
            updateState (fun s -> { s with Active = None; Switched = [] })
            now
        | None -> now

    let installed = installedPresets target
    let mutable changed = false
    let remove (id: string) =
        let ok, message = run [ "preset"; "remove"; id ]
        if ok then changed <- true
        ok, SpecKitReady.oneLine message
    let add (dir: string) (priority: int) =
        let ok, message = run [ "preset"; "add"; "--dev"; dir; "--priority"; string priority ]
        if ok then changed <- true
        ok, SpecKitReady.oneLine message

    let one (e: PackageEntry) : EntryResult =
        let source = presetSource pipelineHome e
        let priority = defaultArg e.Priority 10
        match installed.TryFind e.Id, Tools.conditionHolds target e.AppliesIf with
        | None, false ->
            let path, value = e.AppliesIf.Value
            result e.Id Skipped $"only for projects with {path} = {value}"
        | Some _, false ->
            let path, value = e.AppliesIf.Value
            match remove e.Id with
            | true, _ -> result e.Id Skipped $"removed: only for projects with {path} = {value}"
            | false, message -> result e.Id Failed $"could not be removed (it is only for projects with {path} = {value}): {message}"
        | _, true when not (File.Exists(Path.Combine(source, "preset.yml"))) -> result e.Id Failed $"local path not found: {source}"
        | None, true ->
            match add source priority with
            | true, _ -> result e.Id Ok "installed"
            | false, message -> result e.Id Failed message
        | Some old, true when not old.Enabled -> result e.Id Skipped "disabled in this project; left as it is (specify preset enable)"
        | Some old, true when old.Priority = priority && samePackage source (presetDir target e.Id) -> result e.Id Ok "up to date"
        | Some old, true ->
            match remove e.Id with
            | false, message -> result e.Id Failed $"the installed version differs from the catalog and could not be removed: {message}"
            | true, _ ->
                match add source priority with
                | true, _ -> result e.Id Ok "replaced: the installed version differed from the catalog"
                | false, message ->
                    match SpecKitBackup.copyOf target $".specify/presets/{e.Id}" with
                    | None -> result e.Id Failed $"not installed any more. The catalog version failed: {message}"
                    | Some kept ->
                        match add kept old.Priority with
                        | true, _ -> result e.Id Failed $"the catalog version could not be installed, the old one was put back: {message}"
                        | false, again ->
                            result
                                e.Id
                                Failed
                                $"not installed any more. The catalog version failed: {message}. The old one failed too: {again}. It is kept in {Path.GetRelativePath(target, kept)}; add it with: specify preset add --dev {Path.GetRelativePath(target, kept)} --priority {old.Priority}"
    let results = localPresets entries |> List.map one

    // Every host gets the commands, not only the active one. A command that a preset or file of the user replaces is left
    // as it is, and gaps that writing again did not close are not written again until something changes.
    let isHidden (g: CommandGap) = g.HiddenBy.IsSome
    let gapsBefore = commandGaps pipelineHome target entries integrations |> List.filter (isHidden >> not)
    let known = not changed && not gapsBefore.IsEmpty && rewriteDidNotHelp pipelineHome target entries gapsBefore
    let stale key = changed || gapsBefore |> List.exists (fun g -> g.Integration = key)
    let toRefresh = if known then [] else integrations |> List.filter stale
    match active with
    | _ when toRefresh.IsEmpty -> ()
    | None -> hostProblems.Add "Spec Kit has no active integration; choose one with: specify integration use <host>, then run: reins update"
    | Some active ->
        let mutable failed = false
        let useIntegration key =
            match run [ "integration"; "use"; key ] with
            | true, _ -> ()
            | false, message ->
                failed <- true
                hostProblems.Add $"`specify integration use {key}` failed, so its commands were not written: {SpecKitReady.oneLine message}"
        let others = toRefresh |> List.filter (fun key -> key <> active)
        if not others.IsEmpty then updateState (fun s -> { s with Active = Some active; Switched = others })
        try
            for key in others do useIntegration key
        finally
            useIntegration active
        if SpecKitReady.activeIntegration target = Some active then
            updateState (fun s -> { s with Active = None; Switched = [] })
        else
            hostProblems.Add $"the active Spec Kit integration was {active} and is not any more; the next reins update puts it back, or run: specify integration use {active}"
        let left = commandGaps pipelineHome target entries integrations |> List.filter (isHidden >> not)
        let mark = if failed || left.IsEmpty then None else Some(gapFingerprint pipelineHome target entries left)
        updateState (fun s -> { s with Unrepaired = mark })
    if gapsBefore.IsEmpty && toRefresh.IsEmpty then updateState (fun s -> { s with Unrepaired = None })
    let left = commandGaps pipelineHome target entries integrations
    let open' = left |> List.filter (isHidden >> not)
    for g in open' do hostProblems.Add(if known then $"{gapText g}; {notHelpedText g}" else gapText g)
    if not toRefresh.IsEmpty && hostProblems.Count = 0 then
        printfn "OK Spec Kit commands written again for: %s" (csv toRefresh)
    results
    @ [ for p in hostProblems do yield result "host-commands" Failed p ]
    @ [ for text in hiddenTexts entries left do yield result "host-commands" Skipped text ]

/// Bring the catalog's presets among `entries`, and the commands of every installed integration, to the catalog's state.
let syncPresets (run: SpecKitReady.Runner) (pipelineHome: string) (target: string) (entries: PackageEntry list) : EntryResult list =
    if (localPresets entries).IsEmpty then [] else runSync run pipelineHome target entries

let private ensureEnterpriseCatalog (run: SpecKitReady.Runner) (kind: string) (catalog: CatalogRef) =
    let family =
        match kind with
        | "preset" -> "preset"
        | "extension" -> "extension"
        | "workflow" -> "workflow"
        | _ -> "extension"

    let installFlag = if catalog.InstallAllowed then "--install-allowed" else "--no-install-allowed"
    // Best-effort idempotent: failure may mean already registered
    let ok, msg = run [ family; "catalog"; "add"; catalog.Url; "--name"; catalog.Name; installFlag ]
    if ok then Ok
    else
        // Still attempt package install; catalog may already exist
        printfn "WARN catalog add for %s: %s (continuing)" catalog.Name msg
        Ok

let private installOne (run: SpecKitReady.Runner) (pipelineHome: string) (target: string) (entry: PackageEntry) (isUpdate: bool) =
    if entry.Kind = "missing" then
        { Id = entry.Id
          Status = Failed
          Message = $"bundle child '{entry.Id}' not found in packages.yml" }
    elif entry.Kind = "bundle" then
        { Id = entry.Id; Status = Skipped; Message = "bundle expanded to children" }
    else
        // Extensions only: `specify preset add` has no `--force`.
        let force = if isUpdate && entry.Kind = "extension" then [ "--force" ] else []

        let ok, message =
            match entry.Source, entry.Kind with
            | "local", kind ->
                match entry.Path with
                | Some rel when not (String.IsNullOrWhiteSpace(rel)) ->
                    let abs = resolveLocalPath pipelineHome rel
                    if not (Directory.Exists(abs)) && not (File.Exists(abs)) then
                        false, $"local path not found: {abs}"
                    else
                        match kind with
                        | "extension" -> run ([ "extension"; "add"; "--dev"; abs ] @ force)
                        | "workflow" -> run [ "workflow"; "add"; abs ]
                        | _ -> false, $"unsupported kind for local: {kind}"
                | _ -> false, "local entry requires path"

            | "community", kind ->
                match kind with
                | "preset" -> run [ "preset"; "add"; entry.Id ]
                | "extension" -> run ([ "extension"; "add"; entry.Id ] @ force)
                | "workflow" -> run [ "workflow"; "add"; entry.Id ]
                | _ -> false, $"unsupported kind for community: {kind}"

            | "enterprise", kind ->
                match entry.Catalog with
                | None -> false, "enterprise entry requires catalog.name and catalog.url"
                | Some cat ->
                    ensureEnterpriseCatalog run kind cat |> ignore
                    match kind with
                    | "preset" -> run [ "preset"; "add"; entry.Id ]
                    | "extension" -> run ([ "extension"; "add"; entry.Id ] @ force)
                    | "workflow" -> run [ "workflow"; "add"; entry.Id ]
                    | _ -> false, $"unsupported kind for enterprise: {kind}"

            | src, _ -> false, $"unsupported source: {src}"

        // Merge-only: an installed extension or workflow is kept, but a local one that differs from the catalog is named.
        let already =
            message.IndexOf("already installed", StringComparison.OrdinalIgnoreCase) >= 0
        let finalOk = ok || already
        let finalMsg =
            if ok then "installed"
            elif already then
                match entry.Source, entry.Path with
                | "local", Some rel when
                    entry.Kind = "extension"
                    && not (samePackage (resolveLocalPath pipelineHome rel) (Path.Combine(target, ".specify", "extensions", entry.Id))) ->
                    $"already installed, but it differs from the catalog; replace it with: reins speckit-packages update --id {entry.Id}"
                | _ -> "already installed"
            else SpecKitReady.oneLine message

        { Id = entry.Id
          Status = if finalOk then Ok else Failed
          Message = finalMsg }

let private printResult (r: EntryResult) =
    let status =
        match r.Status with
        | Ok -> "ok"
        | Failed -> "failed"
        | Skipped -> "skipped"
    printfn "PACKAGE: %s" r.Id
    printfn "STATUS: %s" status
    if not (String.IsNullOrWhiteSpace(r.Message)) then
        printfn "DETAIL: %s" r.Message

let private summarize (results: EntryResult list) =
    let ok = results |> List.filter (fun r -> r.Status = Ok) |> List.length
    let failed = results |> List.filter (fun r -> r.Status = Failed) |> List.length
    let skipped = results |> List.filter (fun r -> r.Status = Skipped) |> List.length
    printfn "SUMMARY: ok=%d failed=%d skipped=%d" ok failed skipped
    if failed > 0 then 1 else 0

let private selectEntries (all: PackageEntry list) (idFilter: string option) =
    match idFilter with
    | None -> all
    | Some id ->
        match all |> List.tryFind (fun e -> e.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) with
        | Some e -> [ e ]
        | None -> raise (ArgumentException($"Package id not found in list: {id}"))

let runList (filePath: string) =
    let entries = loadPackageFile filePath
    for e in entries do
        let extra =
            match e.Source with
            | "local" -> e.Path |> Option.defaultValue ""
            | "enterprise" ->
                e.Catalog
                |> Option.map (fun c -> $"{c.Name} {c.Url}")
                |> Option.defaultValue ""
            | _ -> ""
        printfn "PACKAGE: %s kind=%s source=%s %s" e.Id e.Kind e.Source extra
    printfn "SUMMARY: count=%d" entries.Length
    0

let runInstallOrUpdateWith (specify: SpecKitReady.Runner) (pipelineHome: string) (target: string) (filePath: string) (idFilter: string option) (isUpdate: bool) =
    let specifyDir = Path.Combine(target, ".specify")
    if not (Directory.Exists(specifyDir)) then
        eprintfn "ERROR: Spec Kit not initialized at %s (missing .specify/). Run specify init first." target
        1
    else
        let all = loadPackageFile filePath
        let selected = selectEntries all idFilter
        let expanded = expandEntries all selected
        let isLocalPreset (e: PackageEntry) = e.Kind = "preset" && e.Source = "local" && e.Path.IsSome
        SpecKitBackup.guarded target specify
        <| fun run ->
        let presets = syncPresets run pipelineHome target expanded
        presets |> List.iter printResult
        let others =
            expanded
            |> List.filter (isLocalPreset >> not)
            |> List.map (fun e ->
                let r = installOne run pipelineHome target e isUpdate
                printResult r
                r)
        summarize (presets @ others)

let runInstallOrUpdate (pipelineHome: string) (target: string) (filePath: string) (idFilter: string option) (isUpdate: bool) =
    runInstallOrUpdateWith (SpecKitReady.specifyRunner target) pipelineHome target filePath idFilter isUpdate

/// Best-effort install of all entries (used by install, apply and update). Never throws; packages not on the list are kept.
let installFromListBestEffort (target: string) (pipelineHome: string) =
    let specifyDir = Path.Combine(target, ".specify")
    if not (Directory.Exists(specifyDir)) then
        ()
    else
        let file = defaultPackagesFile pipelineHome
        if not (File.Exists(file)) then
            printfn "WARN packages.yml missing at %s — skip Spec Kit package sync" file
        else
            try
                let code = runInstallOrUpdate pipelineHome target file None false
                if code = 0 then
                    printfn "OK speckit-packages install from packages.yml"
                else
                    printfn "WARN speckit-packages install completed with failures (merge-only; unlisted packages kept)"
            with ex ->
                printfn "WARN speckit-packages install failed: %s" ex.Message

/// Every host first, then the presets and their text in each host's commands (install, apply and update).
let syncProject (target: string) (pipelineHome: string) (hosts: string list) : unit =
    SpecKitBackup.guarded target (SpecKitReady.specifyRunner target) (fun _ ->
        SpecKitReady.ensureIntegrations target hosts
        installFromListBestEffort target pipelineHome)

let parseArgs (args: string list) =
    let mutable target = "."
    let mutable file: string option = None
    let mutable id: string option = None
    let mutable rest = args
    while not rest.IsEmpty do
        match rest with
        | "--target" :: v :: tail ->
            target <- v
            rest <- tail
        | "--file" :: v :: tail ->
            file <- Some v
            rest <- tail
        | "--id" :: v :: tail ->
            id <- Some v
            rest <- tail
        | unknown :: _ ->
            raise (ArgumentException($"Unknown option: {unknown}"))
        | [] -> ()
    normalizePath target, file, id

let run (pipelineHome: string) (argv: string list) =
    match argv with
    | []
    | ("-h" | "--help" | "help") :: _ ->
        printfn "reins speckit-packages — install/update Spec Kit packages from packages.yml"
        printfn ""
        printfn "Usage:"
        printfn "  reins speckit-packages list    [--target DIR] [--file PATH]"
        printfn "  reins speckit-packages install [--target DIR] [--file PATH] [--id ID]"
        printfn "  reins speckit-packages update  [--target DIR] [--file PATH] [--id ID]"
        printfn ""
        printfn "Default --file: <tool catalog>/speckit-tools/packages.yml"
        printfn "Merge-only: never removes packages absent from the list. A preset of the list that differs from the catalog is"
        printfn "removed and added again; one whose applies_if does not hold for the project (another tracker) is removed."
        0
    | cmd :: rest ->
        let target, fileOpt, idOpt = parseArgs rest
        let file = fileOpt |> Option.defaultValue (defaultPackagesFile pipelineHome)
        match cmd.ToLowerInvariant() with
        | "list" -> runList file
        | "install" -> runInstallOrUpdate pipelineHome target file idOpt false
        | "update" -> runInstallOrUpdate pipelineHome target file idOpt true
        | other ->
            eprintfn "ERROR: unknown speckit-packages command: %s (list|install|update)" other
            1
