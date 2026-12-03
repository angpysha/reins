module Agentic.Tool.OverlayMigrate

// Overlay strip (spec 014 increment C, T079, FR-037, risk R4).
//
// Before C, `apply` appended `## <pack> overlay` sections to installed agent files, often after the user's
// `## local overlay` region, which runs to EOF. C moves that text into pack modules, so installed agents
// must lose those sections without touching user text. Pure string functions plus one small data reader.
//
// Section: the heading line `## <pack> overlay` up to the next level-2 heading (`## `) outside a code fence,
// or EOF. A section inside the local overlay region is removed the same way.
//
// Hash definition (also used to record historical overlay versions in `core/migrations/pack-overlays.yml`):
// sha256, lowercase hex, of the section body with CRLF turned into LF and leading/trailing whitespace trimmed.
// The body of a section is what `appendOverlay` appended, i.e. the overlay file text.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

type SectionKind =
    /// The body hash is a recorded catalog version: nothing of the user's is lost by dropping it.
    | Catalog
    /// The body differs from every recorded catalog version: the text goes to a migrated instruction file.
    | UserEdited

type RemovedSection =
    { Pack: string
      /// Body after the heading line, LF line endings, surrounding blank lines trimmed.
      Body: string
      /// sha256 of `Body` (lowercase hex), see the module header.
      Hash: string }

/// Normalise a section body for hashing and storage: LF endings, trimmed.
let normalizeBody (text: string) : string = text.Replace("\r\n", "\n").Trim()

/// Hash of a section body or of a historical overlay file text.
let hashBody (text: string) : string =
    let bytes = Encoding.UTF8.GetBytes(normalizeBody text)
    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()

let private splitLines (text: string) : string[] =
    Regex.Split(text, "(?<=\n)") |> Array.filter (fun l -> l <> "")

let private lineText (l: string) = l.TrimEnd('\r', '\n')

let private isFence (l: string) =
    let t = (lineText l).TrimStart()
    t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal)

/// Remove every `## <pack> overlay` section for the given packs. Returns the stripped text and the removed
/// sections in file order. Content with no such section is returned unchanged (same bytes).
let private stripCore (smart: bool) (catalogHashes: Set<string>) (packNames: string list) (content: string) : string * RemovedSection list =
    let lines = splitLines content
    let kept = ResizeArray<string>()
    let removed = ResizeArray<RemovedSection>()
    let mutable removedAtTail = false
    let mutable inFence = false
    let mutable i = 0
    let n = lines.Length
    let headingPack (l: string) =
        let t = (lineText l).TrimEnd()
        packNames |> List.tryFind (fun p -> t = $"## {p} overlay")
    while i < n do
        let l = lines[i]
        if not inFence && (headingPack l).IsSome then
            let pack = (headingPack l).Value
            let mutable j = i + 1
            let mutable fence = false
            let mutable stop = false
            // Candidate ends: every `## ` heading outside a fence, then EOF.
            let candidates = ResizeArray<int>()
            while j < n && not stop do
                if isFence lines[j] then
                    fence <- not fence
                    j <- j + 1
                elif not fence && lines[j].StartsWith("## ", StringComparison.Ordinal) then
                    candidates.Add j
                    if not smart then stop <- true else j <- j + 1
                else
                    j <- j + 1
            candidates.Add n
            let first = candidates[0]
            if smart then
                // The appended text was a whole overlay file, which has `## ` headings of its own (R4). End the
                // section at the first boundary whose body is a recorded catalog version; else, for a body that
                // opens with a `# ` title (the overlay file shape), at the next pack overlay heading or EOF.
                let start = i
                let bodyOf (k: int) = String.Concat(lines[start + 1 .. k - 1])
                let matched = candidates |> Seq.tryFind (fun k -> catalogHashes.Contains(hashBody (bodyOf k)))
                let firstNonBlank = lines[start + 1 ..] |> Array.tryFind (fun l -> (lineText l).Trim() <> "")
                let h1 =
                    match firstNonBlank with
                    | Some l -> (lineText l).StartsWith("# ", StringComparison.Ordinal)
                    | None -> false
                let isPackHeading (k: int) = k < n && (headingPack lines[k]).IsSome
                j <-
                    match matched with
                    | Some k -> k
                    | None when h1 -> candidates |> Seq.find (fun k -> k = n || isPackHeading k)
                    | None -> first
            else
                j <- first
            let body = normalizeBody (String.Concat(lines[i + 1 .. j - 1]))
            removed.Add { Pack = pack; Body = body; Hash = hashBody body }
            if j >= n then
                removedAtTail <- true
            i <- j
        else
            if isFence l then
                inFence <- not inFence
            kept.Add l
            i <- i + 1
    if removed.Count = 0 then
        content, []
    else
        let text = String.Concat(kept)
        let result =
            if removedAtTail then
                // The line end the kept text itself ends with (the old append's join), not any CRLF of the file.
                let tail = text.TrimEnd(' ', '\t')
                let eol =
                    if tail.EndsWith("\r\n") then "\r\n"
                    elif tail.EndsWith("\n") then "\n"
                    elif content.Contains("\r\n") then "\r\n"
                    else "\n"
                let trimmed = text.TrimEnd()
                if trimmed = "" then "" else trimmed + eol
            else
                text
        result, List.ofSeq removed

/// Strip with the exact rule of the contract: a section ends at the next `## ` heading or EOF.
let strip (packNames: string list) (content: string) : string * RemovedSection list =
    stripCore false Set.empty packNames content

/// Strip installed agent text produced by the removed `appendOverlay`: the appended overlay file carried `## `
/// headings of its own, so the section end is found by the catalog hashes (see `stripCore`).
let stripInstalled (catalogHashes: Set<string>) (packNames: string list) (content: string) : string * RemovedSection list =
    stripCore true catalogHashes packNames content

/// Hashes recorded in `core/migrations/pack-overlays.yml`:
/// `overlays: [{pack, agent, sha256: [<hex>, ...]}]`, one entry per overlay, every historical version listed.
/// A missing or unreadable file gives the empty set (every section is then `UserEdited`, the safe side).
let loadCatalogHashes (path: string) : Set<string> =
    if not (File.Exists path) then
        Set.empty
    else
        match loadYamlRoot path with
        | Error _ -> Set.empty
        | Ok root ->
            match trySequence root "overlays" with
            | None -> Set.empty
            | Some seq ->
                [ for n in seq.Children do
                    match n with
                    | :? YamlMappingNode as m ->
                        match tryNode m "sha256" with
                        | Some(:? YamlSequenceNode as hs) ->
                            for h in hs.Children do
                                match h with
                                | :? YamlScalarNode as s when not (String.IsNullOrWhiteSpace s.Value) ->
                                    yield s.Value.Trim().ToLowerInvariant()
                                | _ -> ()
                        | Some(:? YamlScalarNode as s) when not (String.IsNullOrWhiteSpace s.Value) ->
                            yield s.Value.Trim().ToLowerInvariant()
                        | _ -> ()
                    | _ -> () ]
                |> Set.ofList

/// `catalog` when the section hash is a recorded catalog version, else `user_edited`.
let classify (catalogHashes: Set<string>) (section: RemovedSection) : SectionKind =
    if catalogHashes.Contains section.Hash then Catalog else UserEdited

/// Project-relative path of the instruction file that receives a user-edited section, and its row for
/// `.agents/instructions/INDEX.md` (the table of the agent-reconcile template: File | Audience | Summary).
let migratedFile (pack: string) (agent: string) : string * string =
    let file = $"migrated-{pack}-{agent}.md"
    let row = $"| {file} | {agent} | Migrated edits of the {pack} overlay (user-edited text, review and merge) |"
    $".agents/instructions/{file}", row
