module Agentic.Tool.SkillMeta

// Skill metadata reader (spec 014 increment C, T061; decisions Q-C2, Q-C8).
//
// Sources, merged into one list:
//   core/skills.yml                      catalog layer (names also in core/vendored.yml are the vendored layer)
//   packs/<p>/skills.yml                 catalog layer, enabled packs only
//   .agents/custom/skills.yml            project layer (binding only; the skill folder is the user's)
//   core/skills/*/SKILL.md, packs/<p>/skills/*/SKILL.md frontmatter with `applies_to`: instruction modules
// Error strings carry a stable prefix so `verify` can classify them: `skill_class:`, `skill_roles:`,
// `module:`, `skill_dup:`. Problems are collected, never thrown.

open System
open System.IO
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

/// Which roles a `run_only` skill or module is bound to: every role winner (`"*"`) or a list.
type RoleBinding =
    | AllRoles
    | RoleList of string list

type SkillEntry =
    { Name: string
      /// `catalog` | `vendored` | `project`.
      Layer: string
      /// `run_only` | `user_command`; "" for a support folder or when the declared class is unusable.
      Class: string
      Roles: RoleBinding
      /// Roles from the module frontmatter `applies_to`; empty for a plain skill.
      AppliesTo: string list
      /// Absolute source directory of the skill folder.
      SourceDir: string
      /// Support folder (e.g. `packs/ios-native/skills/lib`): no class, no SKILL.md; follows the skills in `UsedBy`.
      Support: bool
      /// Support folder only: the skills of the same skills.yml that read it (`used_by`). It goes to the host skill
      /// directory when one of them is `user_command`, and into the agent folders that hold a `run_only` one.
      UsedBy: string list
      /// `false` marks skills `apply` never installs.
      Apply: bool
      /// `true` also copies `scripts/` to `.agents/scripts/<skill>/` (T068).
      StableScripts: bool
      /// Module description from frontmatter ("" for a skill).
      Description: string }

let isModule (e: SkillEntry) = not e.AppliesTo.IsEmpty

let classRunOnly = "run_only"
let classUserCommand = "user_command"

/// True when the SKILL.md frontmatter has an `applies_to` key (any value shape: `readFrontmatterKeys` keeps
/// scalar keys only).
let hasAppliesTo (skillFile: string) : bool =
    try
        let t = File.ReadAllText(skillFile).Replace("\r\n", "\n").TrimStart('\uFEFF')
        let t = t.TrimStart('\n', ' ', '\t')
        if t.StartsWith("---\n", StringComparison.Ordinal) then
            let e = t.IndexOf("\n---", 3, StringComparison.Ordinal)
            e > 0 && Text.RegularExpressions.Regex.IsMatch(t.Substring(4, e - 4), @"^applies_to\s*:", Text.RegularExpressions.RegexOptions.Multiline)
        else
            false
    with _ ->
        false

/// D12: the message for a project skill bound in `.agents/custom/skills.yml` whose source folder is missing.
let missingProjectSource (e: SkillEntry) : string option =
    if e.Layer = "project" && not (Directory.Exists e.SourceDir) then
        Some $"project skill '{e.Name}' is bound in .agents/custom/skills.yml but its source .agents/custom/skills/{e.Name}/ is missing; restore the folder, or drop the binding with: agentic-tool skills remove {e.Name}"
    else
        None

/// A support folder belongs in the host skill directory when one of its `used_by` skills is an applied
/// `user_command` skill (data-model.md "Support folder").
let supportInHost (entries: SkillEntry list) (support: SkillEntry) : bool =
    support.Support
    && entries |> List.exists (fun e -> not e.Support && e.Apply && e.Class = classUserCommand && List.contains e.Name support.UsedBy)

// ---------------------------------------------------------------------------
// YAML helpers
// ---------------------------------------------------------------------------

let private scalarValue (n: YamlNode) =
    match n with
    | :? YamlScalarNode as s -> (match s.Value with null -> "" | v -> v)
    | _ -> ""

let private scalarList (n: YamlNode) : string list =
    match n with
    | :? YamlSequenceNode as seq -> seq.Children |> Seq.map (fun c -> (scalarValue c).Trim()) |> Seq.toList
    | :? YamlScalarNode as s when not (String.IsNullOrWhiteSpace s.Value) -> [ s.Value.Trim() ]
    | _ -> []

let private boolKey (m: YamlMappingNode) (key: string) (dflt: bool) =
    match tryScalar m key with
    | Some v when v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) -> true
    | Some v when v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) -> false
    | _ -> dflt

/// Frontmatter mapping (text between the first two `---` lines), None when absent or unparsable.
let private readFrontmatter (path: string) : YamlMappingNode option =
    try
        let lines = File.ReadAllLines(path)
        match lines |> Array.tryFindIndex (fun l -> l.Trim() = "---") with
        | Some s when lines[0 .. s] |> Array.forall (fun l -> l.Trim() = "" || l.Trim() = "---") ->
            match lines |> Array.skip (s + 1) |> Array.tryFindIndex (fun l -> l.Trim() = "---") with
            | None -> None
            | Some len ->
                let text = String.Join("\n", lines[s + 1 .. s + len])
                let stream = YamlStream()
                use reader = new StringReader(text)
                stream.Load(reader)
                if stream.Documents.Count = 0 then
                    None
                else
                    match stream.Documents[0].RootNode with
                    | :? YamlMappingNode as m -> Some m
                    | _ -> None
        | _ -> None
    with _ ->
        None

// ---------------------------------------------------------------------------
// Declarations (skills.yml)
// ---------------------------------------------------------------------------

let private catalogLayer = "catalog"
let private vendoredLayer = "vendored"
let private projectLayer = "project"

let private checkRoles (vocabulary: string list) (name: string) (layer: string) (roles: string list) (errors: ResizeArray<string>) =
    for r in roles do
        if r <> "*" && not (List.contains r vocabulary) then
            errors.Add($"skill_roles: skill '{name}' ({layer}) binds unknown role '{r}'")

/// Parse one `skills.yml`. `dirFor name` is the source directory of a skill declared there.
let private readDeclarations
    (file: string)
    (layer: string -> string)
    (dirFor: string -> string)
    (vocabulary: string list)
    (errors: ResizeArray<string>)
    : SkillEntry list =
    if not (File.Exists file) then
        []
    else
        match loadYamlRoot file with
        | Error e ->
            errors.Add($"skill_class: {file}: {e}")
            []
        | Ok root ->
            match trySequence root "skills" with
            | None -> []
            | Some seq ->
                seq.Children
                |> Seq.choose (fun n ->
                    match n with
                    | :? YamlMappingNode as m ->
                        match tryScalar m "name" with
                        | None
                        | Some "" ->
                            errors.Add($"skill_class: {file}: an entry has no name")
                            None
                        | Some name ->
                            let name = name.Trim()
                            let lay = layer name
                            let support = boolKey m "support" false
                            let classes = tryNode m "class" |> Option.map scalarList |> Option.defaultValue []
                            let cls =
                                match classes with
                                | [] ->
                                    if not support then
                                        errors.Add($"skill_class: skill '{name}' ({lay}) has no class")
                                    ""
                                | [ c ] when c = classRunOnly || c = classUserCommand -> c
                                | [ c ] ->
                                    errors.Add($"skill_class: skill '{name}' ({lay}) has unknown class '{c}'")
                                    ""
                                | many ->
                                    let joined = String.Join(", ", many)
                                    errors.Add($"skill_class: skill '{name}' ({lay}) declares two classes ({joined})")
                                    ""
                            let rolesNode = tryNode m "roles"
                            let roleItems = rolesNode |> Option.map scalarList |> Option.defaultValue []
                            let binding =
                                if List.contains "*" roleItems then AllRoles else RoleList roleItems
                            if cls = classRunOnly && roleItems.IsEmpty then
                                errors.Add($"skill_roles: run_only skill '{name}' ({lay}) has no roles")
                            if cls = classUserCommand && not roleItems.IsEmpty then
                                errors.Add($"skill_roles: user_command skill '{name}' ({lay}) must not declare roles")
                            checkRoles vocabulary name lay roleItems errors
                            let usedBy = tryNode m "used_by" |> Option.map scalarList |> Option.defaultValue []
                            if support && usedBy.IsEmpty then
                                errors.Add($"skill_class: support folder '{name}' ({lay}) has no used_by (the skills that read it)")
                            if not support && not usedBy.IsEmpty then
                                errors.Add($"skill_class: skill '{name}' ({lay}) has used_by, which only a support folder takes")
                            Some
                                { Name = name
                                  Layer = lay
                                  Class = cls
                                  Roles = binding
                                  AppliesTo = []
                                  SourceDir = dirFor name
                                  Support = support
                                  Apply = boolKey m "apply" true
                                  StableScripts = boolKey m "stable_scripts" false
                                  UsedBy = usedBy
                                  Description = "" }
                    | _ ->
                        errors.Add($"skill_class: {file}: an entry is not a mapping")
                        None)
                |> Seq.toList
                |> fun entries ->
                    let names = entries |> List.filter (fun e -> not e.Support) |> List.map (fun e -> e.Name) |> Set.ofList
                    for e in entries do
                        for u in e.UsedBy do
                            if e.Support && not (names.Contains u) then
                                errors.Add($"skill_class: support folder '{e.Name}' ({e.Layer}) used_by names '{u}', which is not a skill of the same skills.yml")
                    entries

/// Names listed in `core/vendored.yml` (`sources[].skills[].name`).
let vendoredNames (catalog: string) : string list =
    let file = Path.Combine(catalog, "core", "vendored.yml")
    if not (File.Exists file) then
        []
    else
        match loadYamlRoot file with
        | Error _ -> []
        | Ok root ->
            match trySequence root "sources" with
            | None -> []
            | Some sources ->
                [ for s in sources.Children do
                    match s with
                    | :? YamlMappingNode as sm ->
                        match trySequence sm "skills" with
                        | Some skills ->
                            for k in skills.Children do
                                match k with
                                | :? YamlMappingNode as km ->
                                    match tryScalar km "name" with
                                    | Some n when n <> "" -> yield n
                                    | _ -> ()
                                | _ -> ()
                        | None -> ()
                    | _ -> () ]

// ---------------------------------------------------------------------------
// Modules (frontmatter)
// ---------------------------------------------------------------------------

/// Modules found under one `skills/` directory: every `<dir>/SKILL.md` whose frontmatter has `applies_to`.
let private readModules
    (skillsDir: string)
    (vocabulary: string list)
    (errors: ResizeArray<string>)
    : SkillEntry list =
    if not (Directory.Exists skillsDir) then
        []
    else
        Directory.GetDirectories(skillsDir)
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.choose (fun dir ->
            let dirName = Path.GetFileName dir
            let skillFile = Path.Combine(dir, "SKILL.md")
            if not (File.Exists skillFile) then
                None
            else
                match readFrontmatter skillFile with
                | None -> None
                | Some fm ->
                    match tryNode fm "applies_to" with
                    | None -> None
                    | Some node ->
                        let appliesTo = scalarList node
                        let name = tryScalar fm "name" |> Option.map (fun s -> s.Trim()) |> Option.defaultValue ""
                        let desc = tryScalar fm "description" |> Option.map (fun s -> s.Trim()) |> Option.defaultValue ""
                        if appliesTo.IsEmpty then
                            errors.Add($"module: '{dirName}' has an empty applies_to")
                        // D10: a module error (V10, names the module file), not a skill binding error.
                        let known = String.Join(", ", vocabulary)
                        for r in appliesTo do
                            if not (List.contains r vocabulary) then
                                errors.Add($"module: '{dirName}' applies_to names unknown role '{r}' (roles: {known})")
                        if name <> dirName then
                            errors.Add($"module: name '{name}' does not equal its directory '{dirName}'")
                        if desc.Contains('\n') || desc.Contains('\r') then
                            errors.Add($"module: '{dirName}' description must be one line")
                        elif desc.Length < 20 || desc.Length > 200 then
                            errors.Add($"module: '{dirName}' description must be 20 to 200 chars (is {desc.Length})")
                        Some
                            { Name = dirName
                              Layer = catalogLayer
                              Class = classRunOnly
                              Roles = RoleList appliesTo
                              AppliesTo = appliesTo
                              SourceDir = dir
                              Support = false
                              Apply = true
                              StableScripts = false
                              UsedBy = []
                              Description = desc })
        |> Array.toList

// ---------------------------------------------------------------------------
// Load
// ---------------------------------------------------------------------------

/// Load every skill and module visible to a project.
/// `catalog` = catalog root, `project` = project root (None for catalog-only checks), `packs` = enabled packs,
/// `vocabulary` = the role vocabulary (`Roles.vocabulary`, passed in because Roles.fs compiles later).
let load (catalog: string) (project: string option) (packs: string list) (vocabulary: string list) : SkillEntry list * string list =
    let errors = ResizeArray<string>()
    let vendored = Collections.Generic.HashSet<string>(vendoredNames catalog, StringComparer.Ordinal)
    let coreSkills = Path.Combine(catalog, "core", "skills")
    let coreFile = Path.Combine(catalog, "core", "skills.yml")
    let core =
        readDeclarations
            coreFile
            (fun n -> if vendored.Contains n then vendoredLayer else catalogLayer)
            (fun n -> Path.Combine(coreSkills, n))
            vocabulary
            errors
    if File.Exists coreFile then
        let declared = core |> List.map (fun e -> e.Name) |> Set.ofList
        for v in vendored do
            if not (declared.Contains v) then
                errors.Add($"skill_class: vendored skill '{v}' has no class (not declared in core/skills.yml)")
    let packEntries =
        packs
        |> List.collect (fun p ->
            let skillsDir = Path.Combine(catalog, "packs", p, "skills")
            readDeclarations
                (Path.Combine(catalog, "packs", p, "skills.yml"))
                (fun _ -> catalogLayer)
                (fun n -> Path.Combine(skillsDir, n))
                vocabulary
                errors)
    let modules =
        readModules coreSkills vocabulary errors
        @ (packs |> List.collect (fun p -> readModules (Path.Combine(catalog, "packs", p, "skills")) vocabulary errors))
    let projectEntries =
        match project with
        | None -> []
        | Some root ->
            readDeclarations
                (Path.Combine(root, ".agents", "custom", "skills.yml"))
                (fun _ -> projectLayer)
                (fun n -> Path.Combine(root, ".agents", "custom", "skills", n))
                vocabulary
                errors
    // A module that is also declared in a skills.yml: `user_command` contradicts applies_to, anything else is a duplicate.
    let declared = core @ packEntries @ projectEntries
    let moduleNames = modules |> List.map (fun m -> m.Name) |> Set.ofList
    for d in declared do
        if moduleNames.Contains d.Name then
            if d.Class = classUserCommand then
                errors.Add($"module: '{d.Name}' has applies_to but is declared user_command")
            else
                errors.Add($"skill_dup: '{d.Name}' is a module (applies_to) and is also declared in a skills.yml")
    // D10: a catalog skill folder that is neither declared nor a readable module (e.g. a module whose frontmatter
    // does not parse) has no class; apply installs only declared skills, so it never reaches a host directory.
    if File.Exists coreFile then
        let known = (core @ packEntries @ modules) |> List.map (fun e -> e.Name) |> Set.ofList
        let folders =
            [ yield coreSkills
              for p in packs do yield Path.Combine(catalog, "packs", p, "skills") ]
        for root in folders do
            if Directory.Exists root then
                for d in Directory.GetDirectories root |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
                    let n = Path.GetFileName d
                    if not (known.Contains n) && File.Exists(Path.Combine(d, "SKILL.md")) then
                        let rel = Path.GetRelativePath(catalog, d).Replace('\\', '/')
                        errors.Add($"skill_class: skill folder '{n}' ({rel}) is not declared in a skills.yml and is not a module (no readable applies_to frontmatter); it is not installed")
    let all = core @ packEntries @ modules @ projectEntries
    // Duplicates: same name twice anywhere. A project skill named like a catalog or vendored one is called out.
    for g in all |> List.groupBy (fun e -> e.Name) do
        let name, items = g
        if items.Length > 1 then
            let projectHit = items |> List.exists (fun e -> e.Layer = projectLayer)
            let others = items |> List.filter (fun e -> e.Layer <> projectLayer)
            let msg =
                if projectHit && not others.IsEmpty then
                    $"skill_dup: project skill '{name}' has the name of a {others.Head.Layer} skill"
                else
                    let layers = String.Join(", ", items |> List.map (fun e -> e.Layer))
                    $"skill_dup: skill '{name}' is declared more than once ({layers})"
            // The module-vs-declaration case was reported above; do not repeat it.
            if not (errors.Contains msg) && not (moduleNames.Contains name) then
                errors.Add msg
    all, errors |> Seq.distinct |> Seq.toList
