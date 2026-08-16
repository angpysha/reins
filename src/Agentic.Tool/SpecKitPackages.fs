module Agentic.Tool.SpecKitPackages

open System
open System.Diagnostics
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
      Includes: string list }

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
    { Id = id
      Kind = kind.ToLowerInvariant()
      Source = source.ToLowerInvariant()
      Path = path
      Catalog = parseCatalog el
      Includes = getStringList el "includes" }

/// Load packages.yml via Python 3 + PyYAML; emits JSON for System.Text.Json.
let loadPackageFile (filePath: string) : PackageEntry list =
    if not (File.Exists(filePath)) then
        raise (FileNotFoundException($"Package list not found: {filePath}"))

    let py =
        [ "python3"; "python" ]
        |> List.tryFind (fun c ->
            try
                let psi =
                    ProcessStartInfo(
                        FileName = c,
                        Arguments = "--version",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    )
                match Process.Start(psi) with
                | null -> false
                | proc ->
                    use _ = proc
                    proc.WaitForExit(5000) |> ignore
                    proc.ExitCode = 0
            with _ ->
                false)

    match py with
    | None -> raise (InvalidOperationException("Python 3 is required to parse packages.yml (Spec Kit prerequisite)."))
    | Some python ->
        let psi2 =
            ProcessStartInfo(
                FileName = python,
                Arguments = "-",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            )
        match Process.Start(psi2) with
        | null -> raise (InvalidOperationException("Failed to start Python to parse packages.yml"))
        | proc ->
            use _ = proc
            proc.StandardInput.WriteLine("import json, sys")
            proc.StandardInput.WriteLine("try:")
            proc.StandardInput.WriteLine("    import yaml")
            proc.StandardInput.WriteLine("except ImportError:")
            proc.StandardInput.WriteLine("    print('ERROR: PyYAML required (pip install pyyaml)', file=sys.stderr)")
            proc.StandardInput.WriteLine("    sys.exit(2)")
            proc.StandardInput.WriteLine($"path = {JsonSerializer.Serialize(filePath)}")
            proc.StandardInput.WriteLine("with open(path, encoding='utf-8') as f:")
            proc.StandardInput.WriteLine("    data = yaml.safe_load(f) or {}")
            proc.StandardInput.WriteLine("print(json.dumps(data))")
            proc.StandardInput.Close()
            let stdout = proc.StandardOutput.ReadToEnd()
            let stderr = proc.StandardError.ReadToEnd()
            proc.WaitForExit(60_000) |> ignore
            if proc.ExitCode <> 0 then
                let msg =
                    if String.IsNullOrWhiteSpace(stderr) then stdout else stderr
                raise (InvalidOperationException($"Failed to parse packages.yml: {msg.Trim()}"))
            use doc = JsonDocument.Parse(stdout)
            let root = doc.RootElement
            match root.TryGetProperty("packages") with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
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
                              Includes = [] }
                        )
            else
                acc.Add(e)

    for e in selected do
        visit e

    acc |> Seq.toList

let private runSpecify (target: string) (arguments: string) =
    try
        let psi =
            ProcessStartInfo(
                FileName = "specify",
                Arguments = arguments,
                WorkingDirectory = target,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            )
        match Process.Start(psi) with
        | null -> false, "failed to start specify"
        | proc ->
            use _ = proc
            let stdout = proc.StandardOutput.ReadToEnd()
            let stderr = proc.StandardError.ReadToEnd()
            proc.WaitForExit(180_000) |> ignore
            if not (String.IsNullOrWhiteSpace(stdout)) then printfn "%s" (stdout.TrimEnd())
            if not (String.IsNullOrWhiteSpace(stderr)) then eprintfn "%s" (stderr.TrimEnd())
            let ok = proc.ExitCode = 0
            let msg =
                if ok then "ok"
                else
                    let s = if String.IsNullOrWhiteSpace(stderr) then stdout else stderr
                    if String.IsNullOrWhiteSpace(s) then $"specify exit {proc.ExitCode}" else s.Trim()
            ok, msg
    with ex ->
        false, ex.Message

let private ensureEnterpriseCatalog (target: string) (kind: string) (catalog: CatalogRef) =
    let family =
        match kind with
        | "preset" -> "preset"
        | "extension" -> "extension"
        | "workflow" -> "workflow"
        | _ -> "extension"

    let installFlag = if catalog.InstallAllowed then "--install-allowed" else "--no-install-allowed"
    let args =
        $"{family} catalog add {quote catalog.Url} --name {quote catalog.Name} {installFlag}"
    // Best-effort idempotent: failure may mean already registered
    let ok, msg = runSpecify target args
    if ok then Ok
    else
        // Still attempt package install; catalog may already exist
        printfn "WARN catalog add for %s: %s (continuing)" catalog.Name msg
        Ok

let private installOne (pipelineHome: string) (target: string) (entry: PackageEntry) (isUpdate: bool) =
    if entry.Kind = "missing" then
        { Id = entry.Id
          Status = Failed
          Message = $"bundle child '{entry.Id}' not found in packages.yml" }
    elif entry.Kind = "bundle" then
        { Id = entry.Id; Status = Skipped; Message = "bundle expanded to children" }
    else
        let forceFlag =
            if isUpdate && (entry.Kind = "extension" || entry.Kind = "preset") then " --force" else ""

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
                        | "preset" -> runSpecify target $"preset add --dev {quote abs}{forceFlag}"
                        | "extension" -> runSpecify target $"extension add --dev {quote abs}{forceFlag}"
                        | "workflow" -> runSpecify target $"workflow add {quote abs}"
                        | _ -> false, $"unsupported kind for local: {kind}"
                | _ -> false, "local entry requires path"

            | "community", kind ->
                match kind with
                | "preset" -> runSpecify target $"preset add {quote entry.Id}{forceFlag}"
                | "extension" -> runSpecify target $"extension add {quote entry.Id}{forceFlag}"
                | "workflow" -> runSpecify target $"workflow add {quote entry.Id}"
                | _ -> false, $"unsupported kind for community: {kind}"

            | "enterprise", kind ->
                match entry.Catalog with
                | None -> false, "enterprise entry requires catalog.name and catalog.url"
                | Some cat ->
                    ensureEnterpriseCatalog target kind cat |> ignore
                    match kind with
                    | "preset" -> runSpecify target $"preset add {quote entry.Id}{forceFlag}"
                    | "extension" -> runSpecify target $"extension add {quote entry.Id}{forceFlag}"
                    | "workflow" -> runSpecify target $"workflow add {quote entry.Id}"
                    | _ -> false, $"unsupported kind for enterprise: {kind}"

            | src, _ -> false, $"unsupported source: {src}"

        // Idempotent merge: already-installed is success (never remove to reinstall)
        let already =
            message.IndexOf("already installed", StringComparison.OrdinalIgnoreCase) >= 0
        let finalOk = ok || already
        let finalMsg = if already && not ok then "already installed (ok)" else message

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
    if not (String.IsNullOrWhiteSpace(r.Message)) && r.Status <> Ok then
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

let runInstallOrUpdate (pipelineHome: string) (target: string) (filePath: string) (idFilter: string option) (isUpdate: bool) =
    let specifyDir = Path.Combine(target, ".specify")
    if not (Directory.Exists(specifyDir)) then
        eprintfn "ERROR: Spec Kit not initialized at %s (missing .specify/). Run specify init first." target
        1
    else
        let all = loadPackageFile filePath
        let selected = selectEntries all idFilter
        let expanded = expandEntries all selected
        let results =
            expanded
            |> List.map (fun e ->
                let r = installOne pipelineHome target e isUpdate
                printResult r
                r)
        summarize results

/// Best-effort install of all local entries (used by apply). Never throws; never prunes.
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
        printfn "agentic-tool speckit-packages — install/update Spec Kit packages from packages.yml"
        printfn ""
        printfn "Usage:"
        printfn "  agentic-tool speckit-packages list    [--target DIR] [--file PATH]"
        printfn "  agentic-tool speckit-packages install [--target DIR] [--file PATH] [--id ID]"
        printfn "  agentic-tool speckit-packages update  [--target DIR] [--file PATH] [--id ID]"
        printfn ""
        printfn "Default --file: {{pipelineHome}}/speckit-tools/packages.yml"
        printfn "Merge-only: never removes packages absent from the list."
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
