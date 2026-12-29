module Agentic.Tool.GitEnv

// The variables of git (spec 022 FR-004): what a git call of `reins` may take from the program that started it.

open System
open System.Diagnostics

/// What git takes from its surroundings and no call of `reins` may: the variables git sets for its hooks (`git rev-parse
/// --local-env-vars`), which would point a call made from a hook at the hook's repository, those that change how paths are
/// read, and those that change what a difference shows or where it goes. A human or a check reads what comes out, so it must
/// not depend on who started `reins`. A call that needs one of them sets it itself.
let gitVariables =
    [ "GIT_DIR"; "GIT_WORK_TREE"; "GIT_INDEX_FILE"; "GIT_PREFIX"; "GIT_COMMON_DIR"; "GIT_OBJECT_DIRECTORY"; "GIT_NAMESPACE"
      "GIT_ALTERNATE_OBJECT_DIRECTORIES"; "GIT_IMPLICIT_WORK_TREE"; "GIT_GRAFT_FILE"; "GIT_SHALLOW_FILE"; "GIT_REPLACE_REF_BASE"
      "GIT_CONFIG"; "GIT_CONFIG_PARAMETERS"
      "GIT_LITERAL_PATHSPECS"; "GIT_GLOB_PATHSPECS"; "GIT_NOGLOB_PATHSPECS"; "GIT_ICASE_PATHSPECS"
      "GIT_DIFF_OPTS"; "GIT_EXTERNAL_DIFF"; "GIT_ATTR_SOURCE"
      "GIT_REDIRECT_STDIN"; "GIT_REDIRECT_STDOUT"; "GIT_REDIRECT_STDERR" ]

/// The settings given to git with `GIT_CONFIG_COUNT`, `GIT_CONFIG_KEY_<n>` and `GIT_CONFIG_VALUE_<n>`.
let givenGitConfig () : (string * string) list =
    let value (name: string) = match Environment.GetEnvironmentVariable name with null -> "" | v -> v
    match Int32.TryParse(value "GIT_CONFIG_COUNT") with
    | true, n -> [ for i in 0 .. min n 1000 - 1 do if value $"GIT_CONFIG_KEY_{i}" <> "" then value $"GIT_CONFIG_KEY_{i}", value $"GIT_CONFIG_VALUE_{i}" ]
    | _ -> []

let private oneOf (names: string list) (key: string, _: string) : bool = names |> List.exists (fun n -> n.Equals(key, StringComparison.OrdinalIgnoreCase))

/// Of these only what cannot hide a line stays: `safe.directory`, which a container needs to read a repository of another owner,
/// and how line ends are read. Without the last two every file on a disk with other line ends would count as changed.
let keptOf (given: (string * string) list) : (string * string) list = given |> List.filter (oneOf [ "safe.directory"; "core.autocrlf"; "core.eol" ])

let keptGitConfig () : (string * string) list = keptOf (givenGitConfig ())

/// Those a person can need, and that can hide a changed mode or a whole new file: they are left out, and named where that
/// stops the person. "" for none.
let leftOutOf (given: (string * string) list) : string =
    match given |> List.filter (oneOf [ "core.fileMode"; "core.excludesFile" ]) |> List.map fst |> List.distinct with
    | [] -> ""
    | names ->
        let all = String.Join(", ", names)
        $"Given to git with GIT_CONFIG_COUNT and not used here, since it can hide a change: {all}. If that is why, the human sets it in a config file of git"

/// Settings as the variables git reads them from.
let gitConfigVariables (settings: (string * string) list) : (string * string) list =
    [ if not settings.IsEmpty then "GIT_CONFIG_COUNT", string settings.Length
      for i, (key, value) in List.indexed settings do
          $"GIT_CONFIG_KEY_{i}", key
          $"GIT_CONFIG_VALUE_{i}", value ]

/// The environment of a git call without all that.
let cleanGit (psi: ProcessStartInfo) : unit =
    for v in gitVariables @ [ for k in psi.Environment.Keys do if k.StartsWith("GIT_CONFIG_COUNT", StringComparison.Ordinal) || k.StartsWith("GIT_CONFIG_KEY_", StringComparison.Ordinal) || k.StartsWith("GIT_CONFIG_VALUE_", StringComparison.Ordinal) then k ] do
        psi.Environment.Remove v |> ignore
    for k, v in gitConfigVariables (keptGitConfig ()) do psi.Environment[k] <- v
