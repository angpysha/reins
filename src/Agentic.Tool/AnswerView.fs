module Agentic.Tool.AnswerView

// Spec 022 step 3: what the dashboard gives out for a review and for a gate, so that it is read where it is answered. It only reads.
//
// A client names a workspace, a session, a round and a number, never a path. Given out is only what was recorded as shown, and
// only while it is still the same: the change of a file from the diff of its round, and a file of a gate by its hash.

open System
open System.Text
open System.Text.Json.Nodes

/// One hash over all that is shown for an answer. The page sends it back when it asks for a window, so an answer to something
/// else than what was on screen is refused before anybody signs.
let private digest (lines: string list) : string =
    (Convert.ToHexString(Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("\n", lines))))).ToLowerInvariant()

let private sawLines (saw: GateRecords.Saw list) : string list = [ for s in saw -> $"{s.Sha256}  {s.Ref}" ]

let private seenWith (r: ReviewStore.Round) (parts: ReviewParts.Part list) (saw: GateRecords.Saw list) : string = digest (ReviewParts.listHash r parts :: sawLines saw)

/// Stands for the changes and their numbers alone, and not for what was answered: an answer that is stored makes none of them another
/// one, so a page that shows them has nothing to ask again. The package names the comparison with the last answer by its hash.
let private changesOf (r: ReviewStore.Round) (parts: ReviewParts.Part list) (saw: GateRecords.Saw list) : string =
    digest ($"{r.ReviewId} {r.Round}" :: [ for p in parts -> $"{p.Number}\t{p.Repo}\t{p.Path}" ] @ sawLines saw)

let seenOfReview (project: string) (session: string) (r: ReviewStore.Round) (parts: ReviewParts.Part list) : string = seenWith r parts (ReviewParts.sawOf project session r)

let seenOfGate (view: Steps.GateView) : string = digest (view.Question :: sawLines view.Shown)

/// More than a person reads in a page, and than a browser draws at once.
let private maxText = 400_000

let private node (s: string) : JsonNode = JsonValue.Create s

let private notHere (why: string) = Error(404, why)
let private otherNow = Error(409, "what is shown for this answer changed since you loaded the page; load it again")

let private newest (project: string) (session: string) = ReviewStore.rounds project session |> List.fold max 0

let private roundOf (project: string) (session: string) (round: int) : Result<ReviewStore.Round * ReviewParts.Part list, int * string> =
    match ReviewStore.readRound project session round with
    | Error e -> notHere (if List.contains round (ReviewStore.rounds project session) then e else $"session {session} has no review round {round}")
    | Ok r -> ReviewParts.listOf project session r |> Result.map (fun parts -> r, parts) |> Result.mapError (fun e -> 409, e)

/// The files of the comparison with the last answer, each with its number in the round. Those that are not in the round any more
/// follow after its last number.
let private sinceFiles (parts: ReviewParts.Part list) (v: ReviewSince.View) : (int * ReviewSince.File) list =
    let numbers = dict [ for p in parts -> (p.Repo, p.Path), p.Number ]
    let here, gone = v.Files |> List.partition (fun f -> numbers.ContainsKey((f.Repo, f.Path)))
    [ for f in here -> numbers[(f.Repo, f.Path)], f ] @ (gone |> List.mapi (fun i f -> parts.Length + i + 1, f))

/// The files of a review round and all that was said about them. None: the newest round.
let review (project: string) (session: string) (round: int option) : Result<JsonObject, int * string> =
    roundOf project session (defaultArg round (newest project session))
    |> Result.map (fun (r, parts) ->
        let list (items: string list) = JsonArray([| for i in items -> node i |])
        let o = ReviewParts.toJson project session r (Some parts)
        let closed = ReviewCli.takesNone project session r
        o["open"] <- JsonValue.Create closed.IsNone
        o["closed"] <- node (defaultArg closed "")
        o["seen"] <- node (seenOfReview project session r parts)
        o["changes"] <- node (changesOf r parts (ReviewParts.sawOf project session r))
        // the page compares it with its draft: is that the answer that was stored?
        o["by_rest"] <- JsonArray([| for p in ReviewStore.readAnswer project session r.Round |> Option.map (fun a -> a.Parts) |> Option.defaultValue [] do if p.Rest then JsonValue.Create p.Number :> JsonNode | null |])
        // such an answer holds what the one before it said too
        o["went_on"] <- JsonValue.Create(ReviewStore.wentOnFrom project session r.Round <> "")
        let repos = [ for x in r.Repos do if x.Id <> "" then x.Id, x.Path ] @ [ "", "" ]
        o["repos"] <-
            JsonArray(
                [| for id, path in repos ->
                       let x = JsonObject()
                       x["id"] <- node id
                       x["path"] <- node path
                       x :> JsonNode | null |])
        o["earlier"] <-
            match ReviewStore.answeredBefore project session r.Round with
            | Some(before, _) when closed.IsNone ->
                let said = ReviewParts.toJson project session before None
                let x = JsonObject()
                x["round"] <- JsonValue.Create before.Round
                x["comments"] <- said["comments"].DeepClone()
                x :> JsonNode
            | _ -> null
        let know, otherwise = if closed.IsNone then RepoDiff.toKnow project session r else [], []
        let since = if closed.IsNone then ReviewSince.read project session r |> Option.map (ReviewSince.committedOtherwise otherwise) else None
        o["since"] <-
            match since with
            | Some v ->
                let x = JsonObject()
                x["round"] <- JsonValue.Create v.Round
                x["answered"] <- node v.Answered
                x["problems"] <- list v.Problems
                x["files"] <-
                    JsonArray(
                        [| for number, f in sinceFiles parts v ->
                               let y = JsonObject()
                               y["number"] <- JsonValue.Create number
                               y["shown"] <- JsonValue.Create f.Shown
                               y["whole"] <- JsonValue.Create f.Whole
                               for key, value in [ "path", f.Path; "repo", f.Repo; "state", f.State; "note", f.Note; "other", f.Other; "said", f.Said ] do y[key] <- node value
                               y :> JsonNode | null |])
                x :> JsonNode
            | None -> null
        let notes = since |> Option.map (fun v -> v.Notes) |> Option.defaultValue []
        o["notes"] <- list (if closed.IsSome then [] else know @ notes @ Option.toList (RepoDiff.besideLine project session) @ Pace.hurriedBefore project session [ for p in parts -> p.Path ])
        o)

let private folderOf (r: ReviewStore.Round) (repo: string) : string =
    r.Repos |> List.tryFind (fun x -> x.Id = repo) |> Option.map (fun x -> x.Path) |> Option.defaultValue ""

/// The change of file `number` of a round, as its package showed it. `changes`: that of the list the number comes from. `sinceAnswer`: only
/// what changed since the last answer, also of a file that is not in the round any more.
let change (project: string) (session: string) (round: int) (number: int) (sinceAnswer: bool) (changes: string) : Result<JsonObject, int * string> =
    match roundOf project session round with
    | Error e -> Error e
    | Ok(r, parts) ->
        let named =
            if sinceAnswer then
                ReviewSince.read project session r |> Option.map (sinceFiles parts) |> Option.defaultValue [] |> List.tryFind (fst >> (=) number) |> Option.map (fun (_, f) -> f.Repo, f.Path)
            else parts |> List.tryFind (fun p -> p.Number = number) |> Option.map (fun p -> p.Repo, p.Path)
        // read once: the change is cut from the very bytes whose hash is compared
        match named, (try Ok(IO.File.ReadAllBytes(ReviewStore.diffPath project session round)) with ex -> Error ex.Message) with
        | None, _ -> notHere $"there is no file number {number}"
        | Some _, Error e -> Error(409, $"the diff of round {round} cannot be read: {e}")
        | Some _, Ok diff when changesOf r parts (ReviewParts.sawWith project session r diff) <> changes -> otherNow
        | Some(repo, path), Ok diff ->
            match ReviewShown.since false project session r (folderOf r repo) path with
            | ReviewShown.Changed -> Error(409, $"{HandoffRules.oneLine path} is not what the package of round {round} showed: it changed since")
            | ReviewShown.NotKnown why -> Error(409, $"{HandoffRules.oneLine path}: whether it is still what the package showed is not known: {why}")
            | ReviewShown.Same | ReviewShown.NotCompared ->
                let file = if sinceAnswer then ReviewSince.patchPath project session round else ReviewStore.diffPath project session round
                let where = IO.Path.GetRelativePath(project, file).Replace('\\', '/')
                let sections = if sinceAnswer then ReviewSince.patchOf project session r else Ok(ReviewStore.sectionsOf (Encoding.UTF8.GetString diff))
                match sections |> Result.map (Map.tryFind path) with
                | Error e -> Error(409, e)
                | Ok section ->
                    let kind, patch, why =
                        match section with
                        | None -> "none", null, $"the diff of the round says nothing about it ({where})"
                        | Some s when s.Length > maxText -> "too_large", null, $"its change has {s.Length / 1000} KB; read it in {where}"
                        | Some s when ReviewSince.isBinary s -> "binary", null, "git shows no line of it: it is not text, or an attribute (-diff) says so; look at the file itself"
                        | Some s -> "text", node s, ""
                    let o = JsonObject()
                    o["number"] <- JsonValue.Create number
                    o["path"] <- node path
                    o["kind"] <- node kind
                    o["patch"] <- patch
                    o["why"] <- node why
                    Ok o

let private tooLarge (bytes: int64) = $"it has {bytes / 1000L} KB; open the file itself"

/// The answer with the text of a file, or why there is none.
let private contentOf (number: int) (path: string) (bytes: byte[]) : JsonObject =
    let kind, content, why =
        if bytes.AsSpan(0, min bytes.Length 8000).IndexOf 0uy >= 0 then "binary", null, "it is no text; open the file itself"
        elif bytes.Length > maxText then "too_large", null, tooLarge bytes.Length
        else "text", node (Encoding.UTF8.GetString bytes), ""
    let o = JsonObject()
    o["number"] <- JsonValue.Create number
    o["path"] <- node path
    o["kind"] <- node kind
    o["content"] <- content
    o["why"] <- node why
    o

/// The whole of file `number`, for its rendered view. The bytes are read once, and given out only when git's hash of them is the
/// one in the diff that was shown; no link is followed, and nothing outside the workspace is read.
let whole (project: string) (session: string) (round: int) (number: int) (changes: string) : Result<JsonObject, int * string> =
    match roundOf project session round with
    | Error e -> Error e
    | Ok(r, parts) ->
        match parts |> List.tryFind (fun p -> p.Number = number), (try Ok(IO.File.ReadAllBytes(ReviewStore.diffPath project session round)) with ex -> Error ex.Message) with
        | None, _ -> notHere $"there is no file number {number}"
        | Some _, Error e -> Error(409, $"the diff of round {round} cannot be read: {e}")
        | Some _, Ok diff when changesOf r parts (ReviewParts.sawWith project session r diff) <> changes -> otherNow
        | Some part, Ok diff ->
            let name = HandoffRules.oneLine part.Path
            let no (why: string) = Error(409, $"{name} {why}")
            let above = ReviewShown.above project r
            let isHere = part.Path.StartsWith(above, StringComparison.Ordinal)
            match ReviewStore.sectionsOf (Encoding.UTF8.GetString diff) |> Map.tryFind part.Path, (if isHere then PathSafety.plainPlace project (part.Path.Substring above.Length) else None) with
            | None, _ -> no "is not in the diff of the round"
            | Some _, _ when not isHere -> no "lies outside this workspace"
            | Some _, None -> no "is a link, or lies behind one or outside this workspace"
            | Some section, Some file ->
                match ReviewShown.since false project session r (folderOf r part.Repo) part.Path with
                | ReviewShown.Changed -> no $"is not what the package of round {round} showed: it changed since"
                | ReviewShown.NotKnown why -> no $"may be another one than the package showed: {why}"
                | ReviewShown.Same | ReviewShown.NotCompared ->
                    match (try Some(IO.FileInfo(file).Length) with _ -> None) with
                    | None -> no "is not there any more"
                    // with Windows line ends there are more bytes than in the diff, but never twice as many
                    | Some length when length > 2L * int64 maxText ->
                        let o = contentOf number part.Path [||]
                        o["kind"] <- node "too_large"
                        o["content"] <- null
                        o["why"] <- node (tooLarge length)
                        Ok o
                    | Some _ ->
                        match (try ReviewSince.shownBytes section (IO.File.ReadAllBytes file) with ex -> Error $"cannot be read: {ex.Message}") with
                        | Ok bytes -> Ok(contentOf number part.Path bytes)
                        | Error why -> no why

let private gateOf (project: string) (session: string) (gate: string) : Result<Steps.GateView, int * string> =
    Steps.gateView project session gate |> Result.mapError (fun e -> 404, e)

/// A gate: its question, its options and the files a signature will name as shown.
let gate (project: string) (session: string) (gate: string) : Result<JsonObject, int * string> =
    gateOf project session gate
    |> Result.map (fun g ->
        let o = JsonObject()
        o["gate"] <- node gate
        o["question"] <- node g.Question
        o["options"] <- JsonArray([| for x in g.Options -> node x |])
        o["answered"] <- (match g.Answered with Some v -> node v | None -> null)
        o["seen"] <- node (seenOfGate g)
        o["files"] <-
            JsonArray(
                [| for i, s in List.indexed g.Shown ->
                       let x = JsonObject()
                       x["number"] <- JsonValue.Create(i + 1)
                       x["path"] <- node s.Ref
                       x :> JsonNode | null |])
        o["not_listed"] <-
            JsonArray(
                [| for step, path in g.NotListed ->
                       let x = JsonObject()
                       x["step"] <- node step
                       x["path"] <- node path
                       x :> JsonNode | null |])
        o["not_read"] <- JsonArray([| for key in g.NotRead -> node key |])
        o)

/// File `number` of a gate. The bytes that are given out are the ones the hash was compared with.
let file (project: string) (session: string) (gate: string) (number: int) (seen: string) : Result<JsonObject, int * string> =
    match gateOf project session gate with
    | Error e -> Error e
    | Ok g ->
        match List.tryItem (number - 1) g.Shown with
        | None -> notHere $"there is no file number {number}"
        | Some _ when seenOfGate g <> seen -> otherNow
        | Some s ->
            match (try Some(IO.File.ReadAllBytes(IO.Path.Combine(project, s.Ref))) with _ -> None) with
            | Some bytes when (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes)).ToLowerInvariant() = s.Sha256 ->
                Ok(contentOf number s.Ref bytes)
            | _ -> otherNow

/// The diagrams of a session (spec 022 FR-035), with the words the terminal has for them. An answer of its own: a diagram that comes,
/// changes or goes makes nothing another one that a page shows or that is signed. The source is text and nothing else.
let diagrams (project: string) (session: string) : Result<JsonObject, int * string> =
    ReviewDiagrams.read project session
    |> Result.mapError (fun e -> 409, e)
    |> Result.map (fun items ->
        let list (items: string list) = JsonArray([| for i in items -> node i |])
        let o = JsonObject()
        o["diagrams"] <-
            JsonArray(
                [| for i in items ->
                       let x = JsonObject()
                       x["number"] <- JsonValue.Create i.Number
                       x["request"] <- node i.Request
                       x["about"] <- node i.About
                       x["at"] <- node i.At
                       x["file"] <- node (defaultArg i.File "")
                       x["path"] <- node (match i.File with Some f -> ReviewDiagrams.pathOf session f | None -> "")
                       x["says"] <- list i.Says
                       x["faults"] <- list i.Faults
                       x["warning"] <- node (defaultArg i.Warning "")
                       x["parts"] <-
                           JsonArray(
                               [| for p in i.Parts ->
                                      let y = JsonObject()
                                      y["name"] <- node p.Name
                                      y["place"] <- node p.Place
                                      y["exists"] <- JsonValue.Create p.Exists
                                      y["line"] <- node p.Line
                                      y["why"] <- node p.Why
                                      y :> JsonNode | null |])
                       x["left_out"] <- list i.LeftOut
                       x["source"] <- node (defaultArg i.Source "")
                       x :> JsonNode | null |])
        o)
