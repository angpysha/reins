module Agentic.Tool.InstructionsIndex

// Spec 008 FR-019, FR-022: link a generated file from `.agents/instructions/INDEX.md` (the file `project-instructions`
// starts with). The row is added once; INDEX.md is created only when the caller says the human agreed.

open System
open System.IO

type Linked =
    | Added
    | AlreadyLinked
    /// INDEX.md is absent and the human did not agree to create it.
    | NoIndex
    | Created

let instructionsDir (root: string) = Path.Combine(root, ".agents", "instructions")
let indexPath (root: string) = Path.Combine(instructionsDir root, "INDEX.md")

let private header = "# Project instructions\n\n| File | Audience | Summary |\n|------|----------|---------|\n"

/// Pure: the INDEX text with `row` added after the last table row (or a new table when there is none).
let withRow (text: string) (row: string) : string =
    let eol = if text.Contains "\r\n" then "\r\n" else "\n"
    let lines = text.Replace("\r\n", "\n").Split('\n') |> Array.filter (fun l -> not (l.StartsWith "| _(add rows"))
    match lines |> Array.tryFindIndexBack (fun l -> l.StartsWith "|") with
    | Some i -> String.Join(eol, Array.concat [ lines[0..i]; [| row |]; lines[i + 1 ..] ])
    | None -> text.TrimEnd() + eol + eol + (header.Replace("\n", eol)) + row + eol

/// Adds a row for `file` (a name under `.agents/instructions/`) unless INDEX.md already names it.
let link (root: string) (file: string) (audience: string) (summary: string) (createIfAbsent: bool) : Linked =
    let path = indexPath root
    let row = $"| {file} | {audience} | {summary} |"
    if File.Exists path then
        let text = File.ReadAllText path
        if text.Contains file then AlreadyLinked
        else
            PathSafety.writeAllText path (withRow text row)
            Added
    elif createIfAbsent then
        PathSafety.createDir (instructionsDir root)
        PathSafety.writeAllText path (header + row + "\n")
        Created
    else NoIndex

let describe (file: string) (r: Linked) : string =
    match r with
    | Added -> $"INDEX.md: linked {file}"
    | AlreadyLinked -> $"INDEX.md: {file} already linked"
    | Created -> $"INDEX.md: created, linked {file}"
    | NoIndex -> $"INDEX.md: absent, {file} not linked; with the human's yes run again with --create-index"
