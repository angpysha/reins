module Agentic.Tool.Vendored

// Vendored skills (spec 014 increment C, T084; FR-075 to FR-079, decisions Q-C1, Q-C12).
//
// `core/vendored.yml` lists third-party skills kept verbatim, with the sha256 of each file as LF bytes.
// This module reads the manifest and checks the catalog tree and installed copies against it. Pure
// checks plus file IO; no network. Error strings carry the stable prefix `vendored:` for `verify`.
// The status cache `.agents/vendored.status.json` is written by `skills outdated` (T085) and only read
// by `verify`, so `verify` never needs the network.

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

type VendoredSkill =
    { Name: string
      UpstreamPath: string
      Files: string list
      /// file name → lowercase hex sha256 of its LF bytes.
      Sha256: Map<string, string>
      /// `false` when the skill is vendored in the catalog but not installed by `apply`.
      Install: bool }

type VendoredSource =
    { Id: string
      Url: string
      License: string
      Copyright: string
      Version: string
      Commit: string
      Skills: VendoredSkill list }

type Manifest =
    { Sources: VendoredSource list
      /// File that must sit in every skill folder, catalog and installed (default `LICENSE`).
      LicenseFile: string
      /// A cached pin status older than this is a WARN (default 90).
      MaxPinAgeDays: int
      /// Vendored skills that cannot carry the `disable-model-invocation` marker (WARN, not FAIL; Q-C1).
      MarkerExempt: string list }

let defaultMaxPinAgeDays = 90

let manifestPath (catalog: string) = Path.Combine(catalog, "core", "vendored.yml")

/// `.agents/vendored.status.json` of a project.
let statusPath (project: string) = Path.Combine(project, ".agents", "vendored.status.json")

let private text (n: YamlNode) =
    match n with
    | :? YamlScalarNode as s -> (match s.Value with null -> "" | v -> v)
    | _ -> ""

let private strings (m: YamlMappingNode) (key: string) =
    match tryNode m key with
    | Some(:? YamlSequenceNode as seq) -> seq.Children |> Seq.map text |> Seq.filter (fun s -> s <> "") |> Seq.toList
    | _ -> []

let private flag (m: YamlMappingNode) (key: string) (dflt: bool) =
    match tryScalar m key with
    | Some v when v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) -> false
    | Some v when v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) -> true
    | _ -> dflt

/// Parse `core/vendored.yml`.
let load (path: string) : Result<Manifest, string> =
    match loadYamlRoot path with
    | Error e -> Error $"vendored: {path}: {e}"
    | Ok root ->
        let sources =
            match trySequence root "sources" with
            | None -> []
            | Some seq ->
                [ for s in seq.Children do
                    match s with
                    | :? YamlMappingNode as sm ->
                        let sourceInstall = flag sm "install" true
                        let skills =
                            match trySequence sm "skills" with
                            | None -> []
                            | Some ks ->
                                [ for k in ks.Children do
                                    match k with
                                    | :? YamlMappingNode as km ->
                                        let hashes =
                                            match tryMapping km "sha256" with
                                            | Some hm ->
                                                hm.Children
                                                |> Seq.map (fun kv -> scalarText kv.Key, (text kv.Value).Trim().ToLowerInvariant())
                                                |> Map.ofSeq
                                            | None -> Map.empty
                                        yield
                                            { Name = tryScalar km "name" |> Option.defaultValue ""
                                              UpstreamPath = tryScalar km "upstream_path" |> Option.defaultValue ""
                                              Files = strings km "files"
                                              Sha256 = hashes
                                              Install = flag km "install" sourceInstall }
                                    | _ -> () ]
                        yield
                            { Id = tryScalar sm "id" |> Option.defaultValue ""
                              Url = tryScalar sm "url" |> Option.defaultValue ""
                              License = tryScalar sm "license" |> Option.defaultValue ""
                              Copyright = tryScalar sm "copyright" |> Option.defaultValue ""
                              Version = tryScalar sm "version" |> Option.defaultValue ""
                              Commit = tryScalar sm "commit" |> Option.defaultValue ""
                              Skills = skills }
                    | _ -> () ]
        let age =
            match tryScalar root "max_pin_age_days" with
            | Some v ->
                match Int32.TryParse(v.Trim()) with
                | true, n when n > 0 -> n
                | _ -> defaultMaxPinAgeDays
            | None -> defaultMaxPinAgeDays
        Ok
            { Sources = sources
              LicenseFile = tryScalar root "license_file" |> Option.defaultValue "LICENSE"
              MaxPinAgeDays = age
              MarkerExempt = strings root "marker_exempt" }

let allSkills (m: Manifest) : VendoredSkill list = m.Sources |> List.collect (fun s -> s.Skills)

let skillNames (m: Manifest) : string list = allSkills m |> List.map (fun s -> s.Name)

/// Hash of file bytes, lowercase hex.
let sha256Hex (bytes: byte[]) : string = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()

/// Hash of the bytes with CRLF turned into LF (to name the line-ending cause of a mismatch).
let private lfHash (bytes: byte[]) =
    let t = Text.Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n")
    sha256Hex (Text.Encoding.UTF8.GetBytes t)

/// Errors of one skill folder against its recorded hashes. `label` names the tree in messages.
let private dirErrors (label: string) (dir: string) (skill: VendoredSkill) : string list =
    [ for file in skill.Files do
        let path = Path.Combine(dir, file)
        let shown = $"{label.Replace(Path.DirectorySeparatorChar, '/')}/{file}"
        match Map.tryFind file skill.Sha256 with
        | None -> yield $"vendored: {shown} has no recorded sha256 in core/vendored.yml"
        | Some expected ->
            if not (File.Exists path) then
                yield $"vendored: {shown} is missing"
            else
                let bytes = File.ReadAllBytes path
                let actual = sha256Hex bytes
                if actual <> expected then
                    if lfHash bytes = expected then
                        yield
                            $"vendored: {shown} differs only in line endings (CRLF instead of LF); keep eol=lf for vendored files (see .gitattributes, set core.autocrlf=false)"
                    else
                        yield $"vendored: {shown} sha256 mismatch (expected {expected}, got {actual}); vendored files must stay verbatim" ]

/// Catalog tree against the manifest: every listed file of every skill under `core/skills/<name>/`.
let catalogHashErrors (catalog: string) (m: Manifest) : string list =
    allSkills m
    |> List.collect (fun s -> dirErrors $"core/skills/{s.Name}" (Path.Combine(catalog, "core", "skills", s.Name)) s)

/// Installed copies against the manifest. `copies` = (skill name, absolute folder of the copy).
/// Copies whose name is not vendored are ignored.
let copyHashErrors (m: Manifest) (copies: (string * string) list) : string list =
    let skills = allSkills m |> List.map (fun s -> s.Name, s) |> Map.ofList
    copies
    |> List.collect (fun (name, dir) ->
        match Map.tryFind name skills with
        | Some s -> dirErrors dir dir s
        | None -> [])

/// Copies (or catalog folders) that lack the licence file.
let licenceErrors (m: Manifest) (copies: (string * string) list) : string list =
    let names = skillNames m |> Set.ofList
    copies
    |> List.filter (fun (name, _) -> names.Contains name)
    |> List.choose (fun (name, dir) ->
        if File.Exists(Path.Combine(dir, m.LicenseFile)) then
            None
        else
            Some $"vendored: {dir.Replace(Path.DirectorySeparatorChar, '/')} lacks {m.LicenseFile} (licence file of vendored skill '{name}')")

// ---------------------------------------------------------------------------
// Status cache (.agents/vendored.status.json)
// ---------------------------------------------------------------------------

type SourceStatus =
    { Id: string
      Pinned: string
      /// Newest upstream tag seen by `skills outdated`; None when unknown.
      Latest: string option }

type Status =
    { CheckedAt: DateTimeOffset
      Sources: SourceStatus list }

let private str (n: JsonNode | null) : string option =
    match n with
    | null -> None
    | v ->
        try Some(v.GetValue<string>()) with _ -> None

/// Read the status cache; None when absent or unreadable.
let readStatus (path: string) : Status option =
    if not (File.Exists path) then
        None
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o ->
                let checkedAt =
                    match str o["checked_at"] with
                    | Some s ->
                        match DateTimeOffset.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
                        | true, d -> Some d
                        | _ -> None
                    | None -> None
                match checkedAt with
                | None -> None
                | Some at ->
                    let sources =
                        match o["sources"] with
                        | :? JsonArray as arr ->
                            [ for item in arr do
                                match item with
                                | :? JsonObject as so ->
                                    yield
                                        { Id = str so["id"] |> Option.defaultValue ""
                                          Pinned = str so["pinned"] |> Option.defaultValue ""
                                          Latest = str so["latest"] }
                                | _ -> () ]
                        | _ -> []
                    Some { CheckedAt = at; Sources = sources }
            | _ -> None
        with _ ->
            None

/// Write the status cache (LF, indented, sorted as given).
let writeStatus (path: string) (status: Status) : unit =
    let sources = JsonArray()
    for s in status.Sources do
        let o = JsonObject()
        o["id"] <- JsonValue.Create(s.Id)
        o["pinned"] <- JsonValue.Create(s.Pinned)
        o["latest"] <- (match s.Latest with Some l -> JsonValue.Create(l) :> JsonNode | None -> null)
        sources.Add(o)
    let root = JsonObject()
    root["checked_at"] <- JsonValue.Create(status.CheckedAt.ToString("o", Globalization.CultureInfo.InvariantCulture))
    root["sources"] <- sources
    PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName(path)) |> ignore
    let json = root.ToJsonString(JsonSerializerOptions(WriteIndented = true)).Replace("\r\n", "\n")
    PathSafety.SafeFile.WriteAllText(path, json + "\n")

/// WARN lines for `verify`: status older than `max_pin_age_days`, or a source behind upstream.
/// A missing cache gives no warning (`verify` never uses the network).
let statusWarnings (m: Manifest) (status: Status option) (now: DateTimeOffset) : string list =
    match status with
    | None -> []
    | Some st ->
        [ let ageDays = (now - st.CheckedAt).TotalDays
          if ageDays > float m.MaxPinAgeDays then
              yield
                  $"vendored: pin status is {int ageDays} days old (max {m.MaxPinAgeDays}); run reins skills outdated"
          for s in st.Sources do
              match s.Latest with
              | Some l when l <> s.Pinned ->
                  yield $"vendored: source '{s.Id}' is pinned at {s.Pinned}, upstream has {l}; run reins skills update {s.Id}"
              | _ -> () ]

// ---------------------------------------------------------------------------
// Upstream check and update (T085; FR-078, decision Q-C12)
// ---------------------------------------------------------------------------
// The version-control client is called by argument list, never through a shell. Nothing from a fetched tree
// is ever run: files are only read, hashed and copied. `verify` never calls any of this.

/// Console abstraction so a typed confirmation can be fed by tests. `Interactive` is false without a terminal.
type Terminal =
    { Interactive: bool
      ReadLine: unit -> string option }

/// The real console: interactive unless stdin is redirected.
let consoleTerminal () : Terminal =
    { Interactive = not Console.IsInputRedirected
      ReadLine = fun () -> match Console.ReadLine() with | null -> None | s -> Some s }

type GitOutput = { Exit: int; Out: string; Err: string }

/// Run `git` with an argument list (no shell). Never prompts for credentials. Not in the repository of a hook that started
/// `reins`; the settings of the person stay, since a server can need them.
let runGit (cwd: string option) (args: string list) : GitOutput =
    try
        let psi = Diagnostics.ProcessStartInfo("git")
        for a in args do psi.ArgumentList.Add a
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false
        GitEnv.cleanGit psi
        for k, v in GitEnv.gitConfigVariables (GitEnv.givenGitConfig ()) do psi.Environment[k] <- v
        psi.Environment["GIT_TERMINAL_PROMPT"] <- "0"
        match cwd with
        | Some d -> psi.WorkingDirectory <- d
        | None -> ()
        match Diagnostics.Process.Start psi with
        | null -> { Exit = -1; Out = ""; Err = "could not start git" }
        | p ->
            use p = p
            let errTask = p.StandardError.ReadToEndAsync()
            let out = p.StandardOutput.ReadToEnd()
            p.WaitForExit()
            { Exit = p.ExitCode; Out = out; Err = errTask.Result }
    with ex ->
        { Exit = -1; Out = ""; Err = ex.Message }

/// Parse `ls-remote --tags` output: tag -> commit (the peeled `^{}` commit wins for an annotated tag).
let parseLsRemote (output: string) : (string * string) list =
    let tags = Collections.Generic.Dictionary<string, string>()
    let peeled = Collections.Generic.Dictionary<string, string>()
    for line in output.Replace("\r\n", "\n").Split('\n') do
        let parts = line.Split('\t')
        if parts.Length = 2 && parts[1].StartsWith "refs/tags/" then
            let name = parts[1].Substring("refs/tags/".Length)
            if name.EndsWith "^{}" then peeled[name.Substring(0, name.Length - 3)] <- parts[0].Trim()
            else tags[name] <- parts[0].Trim()
    [ for KeyValue(t, c) in tags -> t, (match peeled.TryGetValue t with | true, p -> p | _ -> c) ]
    |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))

/// `v1.2.3` / `1.2` -> [1;2;3]; None for anything that is not a plain dotted version (pre-releases are skipped).
let tryParseVersion (tag: string) : int list option =
    let t = if tag.StartsWith "v" || tag.StartsWith "V" then tag.Substring 1 else tag
    if Text.RegularExpressions.Regex.IsMatch(t, @"^\d{1,9}(\.\d{1,9})*$") then
        Some(t.Split('.') |> Array.map int |> Array.toList)
    else
        None

let compareVersions (a: int list) (b: int list) : int =
    let n = max a.Length b.Length
    let pad (x: int list) = x @ List.replicate (n - x.Length) 0
    compare (pad a) (pad b)

/// Newest plain-version tag, None when no tag parses.
let newestTag (tags: string list) : string option =
    tags
    |> List.choose (fun t -> tryParseVersion t |> Option.map (fun v -> t, v))
    |> List.sortWith (fun (_, a) (_, b) -> compareVersions b a)
    |> List.tryHead
    |> Option.map fst

/// Is `latest` newer than `pinned`? An unparsable pinned label counts as older than any parsable tag.
let isNewerTag (pinned: string) (latest: string) : bool =
    match tryParseVersion latest, tryParseVersion pinned with
    | Some l, Some p -> compareVersions l p > 0
    | Some _, None -> latest <> pinned
    | _ -> false

/// Unified diff of two texts (LCS, 3 lines of context). Empty when the texts are equal after LF normalisation.
let unifiedDiff (oldLabel: string) (newLabel: string) (oldText: string) (newText: string) : string list =
    let lines (t: string) =
        let t = t.Replace("\r\n", "\n")
        if t = "" then [||]
        else
            let a = t.Split('\n')
            if t.EndsWith "\n" then a[0 .. a.Length - 2] else a
    let a = lines oldText
    let b = lines newText
    let n, m = a.Length, b.Length
    let dp = Array2D.zeroCreate<int> (n + 1) (m + 1)
    for i in n - 1 .. -1 .. 0 do
        for j in m - 1 .. -1 .. 0 do
            dp[i, j] <- if a[i] = b[j] then dp[i + 1, j + 1] + 1 else max dp[i + 1, j] dp[i, j + 1]
    let ops = ResizeArray<char * string>()
    let mutable i = 0
    let mutable j = 0
    while i < n || j < m do
        if i < n && j < m && a[i] = b[j] then
            ops.Add((' ', a[i]))
            i <- i + 1
            j <- j + 1
        elif j < m && (i = n || dp[i, j + 1] > dp[i + 1, j]) then
            ops.Add(('+', b[j]))
            j <- j + 1
        else
            ops.Add(('-', a[i]))
            i <- i + 1
    let changes = [ for k in 0 .. ops.Count - 1 do if fst ops[k] <> ' ' then yield k ]
    if changes.IsEmpty then
        []
    else
        let ctx = 3
        let groups = ResizeArray<int * int>()
        let mutable first = changes.Head
        let mutable last = changes.Head
        for c in changes.Tail do
            if c - last <= 2 * ctx + 1 then
                last <- c
            else
                groups.Add((first, last))
                first <- c
                last <- c
        groups.Add((first, last))
        [ yield $"--- {oldLabel}"
          yield $"+++ {newLabel}"
          for (f, l) in groups do
              let lo = max 0 (f - ctx)
              let hi = min (ops.Count - 1) (l + ctx)
              let before = [ for k in 0 .. lo - 1 -> fst ops[k] ]
              let oldStart = before |> List.filter (fun c -> c <> '+') |> List.length
              let newStart = before |> List.filter (fun c -> c <> '-') |> List.length
              let slice = [ for k in lo..hi -> ops[k] ]
              let oldCount = slice |> List.filter (fun (c, _) -> c <> '+') |> List.length
              let newCount = slice |> List.filter (fun (c, _) -> c <> '-') |> List.length
              let os = if oldCount = 0 then oldStart else oldStart + 1
              let ns = if newCount = 0 then newStart else newStart + 1
              yield $"@@ -{os},{oldCount} +{ns},{newCount} @@"
              for (c, text) in slice do
                  yield $"{c}{text}" ]

/// Rewrite `version`, `commit` and the sha256 lines of one source in the manifest text, keeping every comment
/// and every other line as is. None when the source id is not found.
let rewriteManifest
    (text: string)
    (sourceId: string)
    (version: string)
    (commit: string)
    (hashes: Map<string, Map<string, string>>)
    : string option =
    let rx (p: string) = Text.RegularExpressions.Regex(p)
    let idRx = rx "^\\s*(?:-\\s*)?id:\\s*[\"']?([^\\s\"']+)"
    let verRx = rx "^(\\s*)version:\\s*[^\\r]*(\\r?)$"
    let comRx = rx "^(\\s*)commit:\\s*[^\\r]*(\\r?)$"
    let nameRx = rx "^(\\s*-\\s*)name:\\s*[\"']?([^\\s\"']+)"
    let shaRx = rx "^\\s*sha256:\\s*\\r?$"
    let hashRx = rx "^(\\s+)([^\\s:]+):\\s*[\"']?[0-9a-fA-F]{64}[\"']?\\s*(\\r?)$"
    let mutable current = ""
    let mutable skill = ""
    let mutable inHashes = false
    let mutable found = false
    let lines = text.Split('\n')
    let result =
        lines
        |> Array.map (fun line ->
            let idm = idRx.Match line
            if idm.Success then
                current <- idm.Groups[1].Value
                skill <- ""
                inHashes <- false
                if current = sourceId then found <- true
                line
            elif current <> sourceId then
                line
            else
                let nm = nameRx.Match line
                if nm.Success then
                    skill <- nm.Groups[2].Value
                    inHashes <- false
                    line
                elif skill = "" && verRx.IsMatch line then
                    verRx.Replace(line, $"$1version: {version}$2")
                elif skill = "" && comRx.IsMatch line then
                    comRx.Replace(line, $"$1commit: {commit}$2")
                elif shaRx.IsMatch line then
                    inHashes <- true
                    line
                elif inHashes && hashRx.IsMatch line then
                    let m = hashRx.Match line
                    match Map.tryFind skill hashes |> Option.bind (Map.tryFind m.Groups[2].Value) with
                    | Some h -> $"{m.Groups[1].Value}{m.Groups[2].Value}: \"{h}\"{m.Groups[3].Value}"
                    | None -> line
                else
                    line)
    if found then Some(String.Join("\n", result)) else None

let private lfBytes (bytes: byte[]) : byte[] =
    Text.UTF8Encoding(false).GetBytes(Text.Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n"))

let private safeRel (p: string) =
    p <> "" && not (Path.IsPathRooted p) && not (p.Replace('\\', '/').Split('/') |> Array.contains "..")

let private deleteTree (dir: string) =
    try
        if Directory.Exists dir then
            for f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories) do
                PathSafety.SafeFile.SetAttributes(f, FileAttributes.Normal)
            PathSafety.SafeDir.Delete(dir, true)
    with _ ->
        ()

/// `skills outdated`: list upstream tags per source, print the newest, write `.agents/vendored.status.json`.
/// Exit 0 (informational even when behind), 1 when the manifest is unusable, a source is unknown or the remote
/// cannot be read (the cache is then left alone so a failed check never refreshes its age).
let outdated
    (catalog: string)
    (project: string)
    (only: string option)
    (now: DateTimeOffset)
    (out: string -> unit)
    (err: string -> unit)
    : int =
    match load (manifestPath catalog) with
    | Error e ->
        err e
        1
    | Ok m ->
        let sources = m.Sources |> List.filter (fun s -> only.IsNone || Some s.Id = only)
        if sources.IsEmpty then
            err (match only with
                 | Some id -> $"unknown vendored source '{id}'"
                 | None -> "no vendored sources in core/vendored.yml")
            1
        else
            let mutable failed = false
            let statuses =
                [ for s in sources do
                    let r = runGit None [ "ls-remote"; "--tags"; "--"; s.Url ]
                    if r.Exit <> 0 then
                        failed <- true
                        err $"{s.Id}: reading tags of {s.Url} failed: {r.Err.Trim()}"
                    else
                        match newestTag (parseLsRemote r.Out |> List.map fst) with
                        | None ->
                            out $"{s.Id}: pinned {s.Version}, no version tags upstream"
                            yield { Id = s.Id; Pinned = s.Version; Latest = Some s.Version }
                        | Some latest ->
                            if isNewerTag s.Version latest then
                                out $"{s.Id}: pinned {s.Version}, newer upstream tag {latest}; review and apply with: reins skills update {s.Id}"
                                yield { Id = s.Id; Pinned = s.Version; Latest = Some latest }
                            else
                                out $"{s.Id}: pinned {s.Version}, up to date (newest tag {latest})"
                                yield { Id = s.Id; Pinned = s.Version; Latest = Some s.Version } ]
            if failed then
                1
            else
                // Sources not checked in this run keep their old entry.
                let old = readStatus (statusPath project) |> Option.map (fun st -> st.Sources) |> Option.defaultValue []
                let kept = old |> List.filter (fun o -> not (statuses |> List.exists (fun s -> s.Id = o.Id)))
                writeStatus (statusPath project) { CheckedAt = now; Sources = kept @ statuses }
                out $"wrote {Path.GetRelativePath(project, statusPath project)}"
                0

/// `skills update <source>`: fetch the newest tag shallow into a temp dir, print a unified diff of the listed
/// files, and change the catalog files, pin, commit and hashes only after a typed `yes` in a terminal, or with
/// `--accept <commit>` equal to the fetched commit when not interactive. A bare `--yes` does not exist.
let update
    (catalog: string)
    (project: string)
    (sourceId: string)
    (accept: string option)
    (term: Terminal)
    (now: DateTimeOffset)
    (out: string -> unit)
    (err: string -> unit)
    : int =
    match load (manifestPath catalog) with
    | Error e ->
        err e
        1
    | Ok m ->
        match m.Sources |> List.tryFind (fun s -> s.Id = sourceId) with
        | None ->
            let known = String.Join(", ", m.Sources |> List.map (fun s -> s.Id))
            err $"unknown vendored source '{sourceId}' (known: {known})"
            1
        | Some src ->
            let ls = runGit None [ "ls-remote"; "--tags"; "--"; src.Url ]
            if ls.Exit <> 0 then
                err $"reading tags of {src.Url} failed: {ls.Err.Trim()}"
                1
            else
                match newestTag (parseLsRemote ls.Out |> List.map fst) with
                | None ->
                    err $"{src.Id}: no version tags upstream at {src.Url}"
                    1
                | Some tag when not (isNewerTag src.Version tag) ->
                    out $"{src.Id}: pinned {src.Version} is up to date (newest tag {tag})"
                    0
                | Some tag ->
                    let tmp = Path.Combine(Path.GetTempPath(), "agentic-vendored-fetch-" + Guid.NewGuid().ToString("N"))
                    try
                        let clone = runGit None [ "clone"; "--quiet"; "--depth"; "1"; "--branch"; tag; "--"; src.Url; tmp ]
                        let head = if clone.Exit = 0 then runGit (Some tmp) [ "rev-parse"; "HEAD" ] else clone
                        if clone.Exit <> 0 || head.Exit <> 0 then
                            err $"fetching {src.Url} at {tag} failed: {(if clone.Exit <> 0 then clone.Err else head.Err).Trim()}"
                            1
                        else
                            let commit = head.Out.Trim()
                            // New content per skill: file -> LF bytes (read only, never executed).
                            let problems = ResizeArray<string>()
                            let fetched =
                                [ for sk in src.Skills do
                                    for file in sk.Files do
                                        if not (safeRel sk.UpstreamPath) || not (safeRel file) then
                                            problems.Add $"{sk.Name}: unsafe path in manifest ({sk.UpstreamPath}, {file})"
                                        else
                                            let p = Path.Combine(tmp, sk.UpstreamPath, file)
                                            if File.Exists p then
                                                yield sk.Name, file, lfBytes (File.ReadAllBytes p)
                                            else
                                                problems.Add $"{sk.Name}: {sk.UpstreamPath}/{file} does not exist upstream at {tag}" ]
                            if problems.Count > 0 then
                                for p in problems do err $"vendored: {p}"
                                1
                            else
                                out $"{src.Id}: pinned {src.Version} ({src.Commit}) -> {tag} ({commit})"
                                let mutable changed = 0
                                for (name, file, bytes) in fetched do
                                    let cur = Path.Combine(catalog, "core", "skills", name, file)
                                    let oldText = if File.Exists cur then Text.Encoding.UTF8.GetString(File.ReadAllBytes cur) else ""
                                    let diff =
                                        unifiedDiff
                                            $"a/core/skills/{name}/{file}"
                                            $"b/core/skills/{name}/{file}"
                                            oldText
                                            (Text.Encoding.UTF8.GetString bytes)
                                    if not diff.IsEmpty then
                                        changed <- changed + 1
                                        for l in diff do out l
                                out $"{changed} of {fetched.Length} listed file(s) change; new pin {tag} at commit {commit}"
                                let confirmed =
                                    match accept with
                                    | Some a when String.Equals(a.Trim(), commit, StringComparison.OrdinalIgnoreCase) -> true
                                    | Some a ->
                                        err $"--accept {a} does not equal the fetched commit {commit}; nothing changed"
                                        false
                                    | None when term.Interactive ->
                                        out "Type yes to apply this update (anything else cancels):"
                                        match term.ReadLine() with
                                        | Some a when a.Trim() = "yes" -> true
                                        | _ ->
                                            err "update cancelled; nothing changed"
                                            false
                                    | None ->
                                        err $"no terminal: review the diff above, then re-run with: reins skills update {src.Id} --accept {commit}"
                                        false
                                if not confirmed then
                                    1
                                else
                                    let mf = manifestPath catalog
                                    let hashes =
                                        fetched
                                        |> List.groupBy (fun (n, _, _) -> n)
                                        |> List.map (fun (n, items) -> n, items |> List.map (fun (_, f, b) -> f, sha256Hex b) |> Map.ofList)
                                        |> Map.ofList
                                    match rewriteManifest (File.ReadAllText mf) src.Id tag commit hashes with
                                    | None ->
                                        err $"could not rewrite {mf}: source '{src.Id}' not found"
                                        1
                                    | Some text ->
                                        // `skills update` writes the catalog checkout, not the project: guarded with the catalog as root.
                                        PathSafety.withRoot catalog (fun () ->
                                            for (name, file, bytes) in fetched do
                                                let dst = Path.Combine(catalog, "core", "skills", name, file)
                                                PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName dst |> Option.ofObj |> Option.defaultValue ".") |> ignore
                                                PathSafety.SafeFile.WriteAllBytes(dst, bytes)
                                            PathSafety.SafeFile.WriteAllText(mf, text, Text.UTF8Encoding(false)))
                                        match readStatus (statusPath project) with
                                        | Some st ->
                                            let sources =
                                                st.Sources
                                                |> List.map (fun s -> if s.Id = src.Id then { s with Pinned = tag; Latest = Some tag } else s)
                                            writeStatus (statusPath project) { CheckedAt = now; Sources = sources }
                                        | None -> ()
                                        out $"OK {src.Id} pinned at {tag} ({commit}); {changed} file(s) and the hashes rewritten in the catalog"
                                        out "run reins update to install the new copies"
                                        0
                    finally
                        PathSafety.withRoot tmp (fun () -> deleteTree tmp) // temp clone: guarded with its own root
