module Agentic.Tool.OverlayPreserve

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.PipelineHome

type ArtifactKind =
    | Skill
    | Agent
    | Hook
    | Rule

type UserArtifact =
    { Kind: ArtifactKind
      Name: string
      RelativePath: string
      AbsolutePath: string
      Collision: bool
      HasHandAdded: bool }

type PreserveMode =
    | Preserve
    | Discard

type PreserveDecision =
    { Mode: PreserveMode
      Source: string
      /// When true with Discard (or force+discard path), catalog wins on collisions.
      TakeCatalogOnCollision: bool }

type PackageOwnedSet =
    { Skills: System.Collections.Generic.HashSet<string>
      Agents: System.Collections.Generic.HashSet<string>
      Rules: System.Collections.Generic.HashSet<string> }

type OverlayCliFlags =
    { /// Some true = --preserve-user; Some false = --discard-user; None = default preserve
      PreserveUser: bool option
      Force: bool }

type OverlayStash =
    { RunId: string
      StashRoot: string
      ManifestPath: string }

let handAddedMarker = ".hand-added"
let stashDirName = ".overlay-stash"
let localOverlayHeading = "## local overlay"

let private ordinal = StringComparer.OrdinalIgnoreCase

let kindLabel =
    function
    | Skill -> "skills"
    | Agent -> "agents"
    | Hook -> "hooks"
    | Rule -> "rules"

let private isHandAddedPath (path: string) =
    if Directory.Exists(path) then
        File.Exists(Path.Combine(path, handAddedMarker))
    elif File.Exists(path) then
        let dir = Path.GetDirectoryName(path)
        let stem = Path.GetFileNameWithoutExtension(path)
        File.Exists(Path.Combine(dir, handAddedMarker))
        || File.Exists(Path.Combine(dir, $"{stem}.hand-added"))
    else
        false

let isHandAddedMarkerPath = isHandAddedPath

let private sha256File (path: string) =
    use fs = File.OpenRead(path)
    use sha = SHA256.Create()
    let hash = sha.ComputeHash(fs)
    "sha256:" + Convert.ToHexString(hash).ToLowerInvariant()

let private sha256Tree (path: string) =
    if File.Exists(path) then
        sha256File path
    elif Directory.Exists(path) then
        let files =
            Directory.GetFiles(path, "*", SearchOption.AllDirectories)
            |> Array.sortBy (fun f -> f.Substring(path.Length).Replace('\\', '/'))
        use sha = SHA256.Create()
        for f in files do
            let rel = f.Substring(path.Length).TrimStart('\\', '/').Replace('\\', '/')
            let nameBytes = Encoding.UTF8.GetBytes(rel)
            sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0) |> ignore
            let bytes = File.ReadAllBytes(f)
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0) |> ignore
        sha.TransformFinalBlock(Array.empty, 0, 0) |> ignore
        "sha256:" + Convert.ToHexString(sha.Hash).ToLowerInvariant()
    else
        "sha256:missing"

let buildPackageOwned
    (pipelineHome: string)
    (coreSkillNames: string list)
    (coreAgents: string list)
    (enabledAgents: string list)
    (packNames: string list)
    : PackageOwnedSet
    =
    let skills = System.Collections.Generic.HashSet<string>(ordinal)
    let agents = System.Collections.Generic.HashSet<string>(ordinal)
    let rules = System.Collections.Generic.HashSet<string>(ordinal)

    for s in coreSkillNames do
        skills.Add(s) |> ignore

    for a in coreAgents do
        agents.Add(a) |> ignore

    for a in enabledAgents do
        agents.Add(a) |> ignore

    let coreRules = Path.Combine(pipelineHome, "core", "rules")
    if Directory.Exists(coreRules) then
        for f in Directory.GetFiles(coreRules) do
            rules.Add(Path.GetFileName(f)) |> ignore

    for packName in packNames do
        let packDir = Path.Combine(pipelineHome, "packs", packName)
        let skillsDir = Path.Combine(packDir, "skills")
        if Directory.Exists(skillsDir) then
            for d in Directory.GetDirectories(skillsDir) do
                skills.Add(Path.GetFileName(d)) |> ignore

        let rulesDir = Path.Combine(packDir, "rules")
        if Directory.Exists(rulesDir) then
            for f in Directory.GetFiles(rulesDir) do
                rules.Add(Path.GetFileName(f)) |> ignore

        let packJson = Path.Combine(packDir, "pack.json")
        if File.Exists(packJson) then
            try
                use doc = JsonDocument.Parse(File.ReadAllText(packJson))
                let root = doc.RootElement
                if root.TryGetProperty("optional_features") |> fst then
                    for feat in root.GetProperty("optional_features").EnumerateObject() do
                        if feat.Value.TryGetProperty("skills") |> fst then
                            for s in feat.Value.GetProperty("skills").EnumerateArray() do
                                match s.GetString() with
                                | null
                                | "" -> ()
                                | name -> skills.Add(name) |> ignore
                        if feat.Value.TryGetProperty("rules") |> fst then
                            for r in feat.Value.GetProperty("rules").EnumerateArray() do
                                match r.GetString() with
                                | null
                                | "" -> ()
                                | name ->
                                    let fileName =
                                        if name.EndsWith(".mdc", StringComparison.OrdinalIgnoreCase) then
                                            name
                                        else
                                            name + ".mdc"
                                    rules.Add(fileName) |> ignore
            with _ ->
                ()

    { Skills = skills; Agents = agents; Rules = rules }

let private hostSkillRoots (target: string) =
    [ Path.Combine(target, ".agents", "skills")
      Path.Combine(target, ".cursor", "skills")
      Path.Combine(target, ".claude", "skills")
      Path.Combine(target, ".windsurf", "skills") ]

let private hostAgentRoots (target: string) =
    [ Path.Combine(target, ".agents", "agents")
      Path.Combine(target, ".cursor", "agents")
      Path.Combine(target, ".claude", "agents")
      Path.Combine(target, ".windsurf", "agents") ]

let private hostRuleRoots (target: string) =
    [ Path.Combine(target, ".agents", "rules")
      Path.Combine(target, ".cursor", "rules")
      Path.Combine(target, ".claude", "rules")
      Path.Combine(target, ".windsurf", "rules") ]

let private hookCandidates (target: string) =
    [ Path.Combine(target, ".cursor", "hooks.json")
      Path.Combine(target, ".cursor", "hooks")
      Path.Combine(target, ".claude", "hooks.json")
      Path.Combine(target, ".claude", "hooks")
      Path.Combine(target, ".windsurf", "hooks.json")
      Path.Combine(target, ".windsurf", "hooks") ]

let private toRelative (target: string) (absolute: string) =
    let t = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    let a = Path.GetFullPath(absolute)
    if a.StartsWith(t, StringComparison.OrdinalIgnoreCase) then
        a.Substring(t.Length).TrimStart('\\', '/').Replace('\\', '/')
    else
        a.Replace('\\', '/')

let private addUnique (acc: ResizeArray<UserArtifact>) (art: UserArtifact) =
    if
        acc
        |> Seq.exists (fun x ->
            ordinal.Equals(x.RelativePath, art.RelativePath)
            || (x.Kind = art.Kind && ordinal.Equals(x.Name, art.Name) && x.Kind <> Hook))
    then
        ()
    else
        acc.Add(art)

/// Host entries that are links into `.agents/` are projections, not user artifacts.
let private isLink (path: string) =
    try
        let info: FileSystemInfo =
            if Directory.Exists(path) then DirectoryInfo(path) :> FileSystemInfo else FileInfo(path) :> FileSystemInfo
        not (isNull info.LinkTarget)
    with _ ->
        false

/// Skill directories Spec Kit (`specify`, its extensions and presets) puts into host skill directories.
let specKitSkillPrefix = "speckit-"

let detectUserArtifacts (target: string) (owned: PackageOwnedSet) : UserArtifact list =
    let acc = ResizeArray<UserArtifact>()
    let excludeNames = System.Collections.Generic.HashSet<string>(ordinal)
    excludeNames.Add("available") |> ignore
    excludeNames.Add("archive") |> ignore
    excludeNames.Add(stashDirName) |> ignore

    for root in hostSkillRoots target do
        if Directory.Exists(root) then
            for d in Directory.GetDirectories(root) do
                let name = Path.GetFileName(d)
                if not (excludeNames.Contains(name)) && not (isLink d) then
                    let hand = isHandAddedPath d
                    // Spec Kit installs its own `speckit-*` skills into the host skill directories: not user content.
                    let collision = owned.Skills.Contains(name) || name.StartsWith(specKitSkillPrefix, StringComparison.Ordinal)
                    if hand || not collision then
                        addUnique
                            acc
                            { Kind = Skill
                              Name = name
                              RelativePath = toRelative target d
                              AbsolutePath = d
                              Collision = collision
                              HasHandAdded = hand }

    for root in hostAgentRoots target do
        if Directory.Exists(root) then
            for f in Directory.GetFiles(root, "*.md") |> Array.filter (isLink >> not) do
                let name = Path.GetFileNameWithoutExtension(f)
                let hand = isHandAddedPath f
                let collision = owned.Agents.Contains(name)
                if hand || not collision then
                    addUnique
                        acc
                        { Kind = Agent
                          Name = name
                          RelativePath = toRelative target f
                          AbsolutePath = f
                          Collision = collision
                          HasHandAdded = hand }

    for root in hostRuleRoots target do
        if Directory.Exists(root) then
            for f in Directory.GetFiles(root) |> Array.filter (isLink >> not) do
                let name = Path.GetFileName(f)
                if name <> handAddedMarker && not (name.EndsWith(".hand-added", StringComparison.OrdinalIgnoreCase)) then
                    let hand = isHandAddedPath f
                    let collision = owned.Rules.Contains(name)
                    if hand || not collision then
                        addUnique
                            acc
                            { Kind = Rule
                              Name = name
                              RelativePath = toRelative target f
                              AbsolutePath = f
                              Collision = collision
                              HasHandAdded = hand }

    for hookPath in hookCandidates target do
        if File.Exists(hookPath) || Directory.Exists(hookPath) then
            let name = Path.GetFileName(hookPath)
            addUnique
                acc
                { Kind = Hook
                  Name = name
                  RelativePath = toRelative target hookPath
                  AbsolutePath = hookPath
                  Collision = false
                  HasHandAdded = false }

    acc |> Seq.toList

let private stdinIsTty () =
    try
        not Console.IsInputRedirected
    with _ ->
        false

let printDetectedList (artifacts: UserArtifact list) =
    printfn "User-created overlays detected (will be preserved by default):"
    printfn ""
    for kind in [ Skill; Agent; Hook; Rule ] do
        let items = artifacts |> List.filter (fun a -> a.Kind = kind)
        if not items.IsEmpty then
            printfn "  %s:" (kindLabel kind)
            for a in items do
                let mark = if a.Collision then " [collision]" else ""
                printfn "    - %s  (%s)%s" a.Name a.RelativePath mark
            printfn ""

let resolveDecision (flags: OverlayCliFlags) (artifacts: UserArtifact list) : PreserveDecision =
    match flags.PreserveUser with
    | Some true ->
        { Mode = Preserve
          Source = "flag"
          TakeCatalogOnCollision = false }
    | Some false ->
        { Mode = Discard
          Source = "flag"
          TakeCatalogOnCollision = true }
    | None ->
        if artifacts.IsEmpty then
            { Mode = Preserve
              Source = "default"
              TakeCatalogOnCollision = false }
        elif stdinIsTty () then
            printDetectedList artifacts
            printf "Preserve these overlays? [Y/n]: "
            let line =
                try
                    Console.ReadLine()
                with _ ->
                    null
            let answer =
                if isNull line then ""
                else line.Trim()
            if answer = "" || answer.Equals("y", StringComparison.OrdinalIgnoreCase)
               || answer.Equals("yes", StringComparison.OrdinalIgnoreCase) then
                { Mode = Preserve
                  Source = "prompt"
                  TakeCatalogOnCollision = false }
            elif answer.Equals("n", StringComparison.OrdinalIgnoreCase)
                 || answer.Equals("no", StringComparison.OrdinalIgnoreCase) then
                { Mode = Discard
                  Source = "prompt"
                  TakeCatalogOnCollision = true }
            else
                printfn "Unrecognized answer — defaulting to preserve."
                { Mode = Preserve
                  Source = "default"
                  TakeCatalogOnCollision = false }
        else
            { Mode = Preserve
              Source = "default"
              TakeCatalogOnCollision = false }

/// True when catalog must not overwrite this artifact path.
let shouldPreserveArtifact (decision: PreserveDecision) (art: UserArtifact) =
    match decision.Mode with
    | Preserve ->
        if art.Collision && decision.TakeCatalogOnCollision then false
        else true
    | Discard ->
        // User-only names: leave in place (do not delete). Collisions: catalog may overwrite.
        not art.Collision

/// Skip writing catalog content for this owned skill/agent/rule name.
let shouldSkipCatalogWrite
    (decision: PreserveDecision)
    (artifacts: UserArtifact list)
    (kind: ArtifactKind)
    (name: string)
    (force: bool)
    =
    match
        artifacts
        |> List.tryFind (fun a -> a.Kind = kind && ordinal.Equals(a.Name, name))
    with
    | None ->
        false
    | Some art ->
        match decision.Mode with
        | Preserve ->
            // Preserve always skips catalog overwrite for listed user artifacts (incl. .hand-added collisions).
            // --force alone does not discard; need discard mode / TakeCatalogOnCollision.
            if force && decision.TakeCatalogOnCollision then false
            else shouldPreserveArtifact decision art
        | Discard ->
            // Discard: allow overwrite of collisions; never "skip" for collisions.
            not art.Collision

let private copyPathToStash (target: string) (stashFilesRoot: string) (absolute: string) (relative: string) =
    let dest = Path.Combine(stashFilesRoot, relative.Replace('/', Path.DirectorySeparatorChar))
    if File.Exists(absolute) then
        ensureDir (Path.GetDirectoryName(dest))
        PathSafety.SafeFile.Copy(absolute, dest, true)
    elif Directory.Exists(absolute) then
        recCopyDirectory absolute dest

let createStash (target: string) (artifacts: UserArtifact list) : OverlayStash option =
    let toSave = artifacts
    if toSave.IsEmpty then
        None
    else
        let runId = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'")
        let stashRoot = Path.Combine(target, ".agents", stashDirName, runId)
        let filesRoot = Path.Combine(stashRoot, "files")
        ensureDir filesRoot
        let arr = JsonArray()
        for a in toSave do
            copyPathToStash target filesRoot a.AbsolutePath a.RelativePath
            let hash = sha256Tree a.AbsolutePath
            let obj = JsonObject()
            obj["kind"] <- kindLabel a.Kind
            obj["name"] <- a.Name
            obj["relativePath"] <- a.RelativePath
            obj["contentHash"] <- hash
            obj["collision"] <- a.Collision
            arr.Add(obj)
        let manifest = JsonObject()
        manifest["runId"] <- runId
        manifest["createdAt"] <- DateTime.UtcNow.ToString("o")
        manifest["status"] <- "open"
        manifest["artifacts"] <- arr
        let manifestPath = Path.Combine(stashRoot, "manifest.json")
        PathSafety.SafeFile.WriteAllText(manifestPath, manifest.ToJsonString(JsonSerializerOptions(WriteIndented = true)))
        Some
            { RunId = runId
              StashRoot = stashRoot
              ManifestPath = manifestPath }

let private restoreOne (target: string) (filesRoot: string) (relative: string) =
    let src = Path.Combine(filesRoot, relative.Replace('/', Path.DirectorySeparatorChar))
    let dest = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar))
    if File.Exists(src) then
        ensureDir (Path.GetDirectoryName(dest))
        PathSafety.SafeFile.Copy(src, dest, true)
    elif Directory.Exists(src) then
        if Directory.Exists(dest) then
            PathSafety.SafeDir.Delete(dest, true)
        recCopyDirectory src dest
    else
        raise (FileNotFoundException($"Stash missing entry: {relative}"))

let restoreStash (target: string) (stash: OverlayStash) (artifacts: UserArtifact list) =
    let filesRoot = Path.Combine(stash.StashRoot, "files")
    for a in artifacts do
        restoreOne target filesRoot a.RelativePath

let verifyStash (artifacts: UserArtifact list) (stash: OverlayStash) =
    let json = File.ReadAllText(stash.ManifestPath)
    use doc = JsonDocument.Parse(json)
    let byPath =
        doc.RootElement.GetProperty("artifacts").EnumerateArray()
        |> Seq.map (fun el ->
            el.GetProperty("relativePath").GetString(), el.GetProperty("contentHash").GetString())
        |> dict
    let mismatches = ResizeArray<string>()
    for a in artifacts do
        match byPath.TryGetValue(a.RelativePath) with
        | true, expected ->
            let actual = sha256Tree a.AbsolutePath
            if not (ordinal.Equals(expected, actual)) then
                mismatches.Add($"{a.RelativePath}: expected {expected}, got {actual}")
        | false, _ -> mismatches.Add($"{a.RelativePath}: missing from manifest")
    mismatches |> Seq.toList

let markStashRestored (stash: OverlayStash) =
    try
        let json = File.ReadAllText(stash.ManifestPath)
        let node = JsonNode.Parse(json)
        node.["status"] <- "restored"
        PathSafety.SafeFile.WriteAllText(stash.ManifestPath, node.ToJsonString(JsonSerializerOptions(WriteIndented = true)))
    with _ ->
        ()

let deleteStash (stash: OverlayStash) =
    try
        if Directory.Exists(stash.StashRoot) then
            PathSafety.SafeDir.Delete(stash.StashRoot, true)
    with _ ->
        ()

let failPreserveMessage (stash: OverlayStash) (details: string list) =
    let detail =
        if details.IsEmpty then ""
        else Environment.NewLine + String.Join(Environment.NewLine, details |> List.map (fun d -> "  - " + d))
    $"ERROR overlay preserve incomplete. Stash kept at:{Environment.NewLine}  {stash.StashRoot}{detail}{Environment.NewLine}Re-run apply after inspecting paths listed in manifest.json, or copy files/ back into the target."

/// Extract the `## local overlay` region: from the heading to EOF, byte for byte (FR-037: line endings and a
/// missing final newline are the user's and are kept).
let extractLocalOverlay (content: string) : string option =
    let marker = localOverlayHeading
    let idx = content.IndexOf(marker, StringComparison.Ordinal)
    if idx < 0 then
        None
    else
        Some(content.Substring(idx))

/// Catalog text, one blank line, then the previous file's local overlay region verbatim. The joining newlines
/// follow the catalog file (LF), never the platform (`Environment.NewLine` is CRLF on Windows).
let mergeLocalOverlay (catalogContent: string) (previousContent: string) =
    match extractLocalOverlay previousContent with
    | None -> catalogContent
    | Some local ->
        let eol = if catalogContent.Contains("\r\n") then "\r\n" else "\n"
        let stripped =
            match catalogContent.IndexOf(localOverlayHeading, StringComparison.Ordinal) with
            | idx when idx >= 0 -> catalogContent.Substring(0, idx).TrimEnd() + eol
            | _ -> catalogContent.TrimEnd() + eol
        stripped + eol + local

let copyAgentPreservingLocal (src: string) (dst: string) (preserveLocal: bool) =
    if not (File.Exists(src)) then
        ()
    else
        ensureDir (Path.GetDirectoryName(dst))
        if preserveLocal && File.Exists(dst) then
            let prev = File.ReadAllText(dst)
            let catalog = File.ReadAllText(src)
            PathSafety.SafeFile.WriteAllText(dst, mergeLocalOverlay catalog prev)
        else
            PathSafety.SafeFile.Copy(src, dst, true)

/// Copy rules directory file-by-file, skipping preserved user rule basenames.
let copyRulesMerging
    (srcDir: string)
    (dstDir: string)
    (decision: PreserveDecision)
    (artifacts: UserArtifact list)
    (force: bool)
    =
    if not (Directory.Exists(srcDir)) then
        ()
    else
        ensureDir dstDir
        for file in Directory.GetFiles(srcDir) do
            let name = Path.GetFileName(file)
            let skip = shouldSkipCatalogWrite decision artifacts Rule name force
            if not skip then
                PathSafety.SafeFile.Copy(file, Path.Combine(dstDir, name), true)

let runPreApply
    (target: string)
    (owned: PackageOwnedSet)
    (flags: OverlayCliFlags)
    : UserArtifact list * PreserveDecision * OverlayStash option
    =
    let detected = detectUserArtifacts target owned
    let decision = resolveDecision flags detected

    match decision.Mode with
    | Preserve when not detected.IsEmpty ->
        printfn "OK preserve mode (%s) — %d user overlay(s)" decision.Source detected.Length
        let toStash = detected |> List.filter (shouldPreserveArtifact decision)
        let stash = createStash target toStash
        (detected, decision, stash)
    | Preserve ->
        (detected, decision, None)
    | Discard ->
        printfn "OK discard mode (%s) — user collision overlays may be overwritten" decision.Source
        (detected, decision, None)

let runPostApplyRestore
    (target: string)
    (decision: PreserveDecision)
    (artifacts: UserArtifact list)
    (stash: OverlayStash option)
    =
    match decision.Mode, stash with
    | Preserve, Some s ->
        let preserved = artifacts |> List.filter (shouldPreserveArtifact decision)
        try
            restoreStash target s preserved
            match verifyStash preserved s with
            | [] ->
                markStashRestored s
                deleteStash s
                printfn "OK restored %d preserved overlay(s)" preserved.Length
                None
            | mismatches ->
                Some(failPreserveMessage s mismatches)
        with ex ->
            Some(failPreserveMessage s [ ex.Message ])
    | _ -> None
