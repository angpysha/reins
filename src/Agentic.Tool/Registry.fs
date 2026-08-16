module Agentic.Tool.Registry

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

type WorkspaceHints = { Name: string option }

type WorkspaceEntry =
    { Path: string
      RegisteredAt: string
      Source: string
      Hints: WorkspaceHints }

type WorkspaceRegistry =
    { Version: int
      UpdatedAt: string
      Workspaces: WorkspaceEntry list }

let private jsonOpts =
    JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

let registryDirectory () =
    let fromEnv = Environment.GetEnvironmentVariable("AGENTIC_PIPELINE_HOME")
    if not (String.IsNullOrWhiteSpace(fromEnv)) then
        fromEnv.Trim()
    else
        let xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
        if not (String.IsNullOrWhiteSpace(xdg)) then
            Path.Combine(xdg.Trim(), "agentic-pipeline")
        else
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentic-pipeline")

let registryPath () = Path.Combine(registryDirectory (), "workspace-registry.json")

let private normalizePath (path: string) =
    try
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    with _ ->
        path

let private nowIso () = DateTime.UtcNow.ToString("o")

let emptyRegistry () : WorkspaceRegistry =
    { Version = 1
      UpdatedAt = nowIso ()
      Workspaces = [] }

let load () : WorkspaceRegistry =
    let path = registryPath ()
    if not (File.Exists(path)) then
        emptyRegistry ()
    else
        try
            let root = JsonNode.Parse(File.ReadAllText(path)).AsObject()
            let version =
                if root.ContainsKey("version") && root["version"] <> null then
                    root["version"].GetValue<int>()
                else
                    1
            let updated =
                if root.ContainsKey("updated_at") && root["updated_at"] <> null then
                    root["updated_at"].ToString()
                else
                    nowIso ()
            let entries = ResizeArray<WorkspaceEntry>()
            if root.ContainsKey("workspaces") && root["workspaces"] <> null then
                for node in root["workspaces"].AsArray() do
                    let o = node.AsObject()
                    let p =
                        if o.ContainsKey("path") && o["path"] <> null then
                            o["path"].ToString()
                        else
                            ""
                    if not (String.IsNullOrWhiteSpace(p)) then
                        let registered =
                            if o.ContainsKey("registered_at") && o["registered_at"] <> null then
                                o["registered_at"].ToString()
                            else
                                nowIso ()
                        let source =
                            if o.ContainsKey("source") && o["source"] <> null then
                                o["source"].ToString()
                            else
                                "manual"
                        let name =
                            if o.ContainsKey("hints") && o["hints"] <> null then
                                let h = o["hints"].AsObject()
                                if h.ContainsKey("name") && h["name"] <> null then
                                    Some(h["name"].ToString())
                                else
                                    None
                            else
                                None
                        entries.Add(
                            { Path = normalizePath p
                              RegisteredAt = registered
                              Source = source
                              Hints = { Name = name } }
                        )
            { Version = version; UpdatedAt = updated; Workspaces = entries |> Seq.toList }
        with _ ->
            emptyRegistry ()

let save (reg: WorkspaceRegistry) =
    let dir = registryDirectory ()
    Directory.CreateDirectory(dir) |> ignore
    let root = JsonObject()
    root["version"] <- JsonValue.Create(reg.Version)
    root["updated_at"] <- JsonValue.Create(nowIso ())
    let arr = JsonArray()
    for w in reg.Workspaces do
        let o = JsonObject()
        o["path"] <- JsonValue.Create(w.Path)
        o["registered_at"] <- JsonValue.Create(w.RegisteredAt)
        o["source"] <- JsonValue.Create(w.Source)
        let hints = JsonObject()
        match w.Hints.Name with
        | Some n when not (String.IsNullOrWhiteSpace(n)) -> hints["name"] <- JsonValue.Create(n)
        | _ -> ()
        o["hints"] <- hints
        arr.Add(o)
    root["workspaces"] <- arr
    File.WriteAllText(registryPath (), root.ToJsonString(jsonOpts))

/// Idempotent register: same path updates hints/source; no duplicate rows.
let register (path: string) (source: string) (hintName: string option) =
    let full = normalizePath path
    let name =
        match hintName with
        | Some n when not (String.IsNullOrWhiteSpace(n)) -> Some n
        | _ ->
            try
                Some(DirectoryInfo(full).Name)
            with _ ->
                None
    let reg = load ()
    let updated =
        match reg.Workspaces |> List.tryFindIndex (fun w -> String.Equals(w.Path, full, StringComparison.OrdinalIgnoreCase)) with
        | Some i ->
            let existing = reg.Workspaces.[i]
            let entry =
                { existing with
                    Source = source
                    Hints = { Name = name } }
            { reg with
                Workspaces = reg.Workspaces |> List.mapi (fun idx w -> if idx = i then entry else w)
                UpdatedAt = nowIso () }
        | None ->
            let entry =
                { Path = full
                  RegisteredAt = nowIso ()
                  Source = source
                  Hints = { Name = name } }
            { reg with
                Workspaces = reg.Workspaces @ [ entry ]
                UpdatedAt = nowIso () }
    save updated
    updated
