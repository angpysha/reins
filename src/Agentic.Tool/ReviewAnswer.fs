module Agentic.Tool.ReviewAnswer

// Spec 022: the answer to a round of a review, file by file. The verdict of the round (`verdict.json`) and the decision record
// hold it in one JSON form, and `lines` makes of it what the human signs. A reader builds the same lines again from what is
// stored and compares them whole, so nothing in either file can say something else than the signed text.

open System
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// The answer to one file of a round.
type PartAnswer =
    { Number: int
      /// Relative to the workspace.
      Path: string
      /// Id of the listed repo; "" for the workspace itself.
      Repo: string
      /// `approved` | `changes` | `unread`: the human has not read it, and asks for nothing
      State: string
      /// The round whose package the human approved it in; earlier than this one when the approval was kept.
      ApprovedIn: int option
      /// Approved in this round by `rest ok` alone. An answer from before this was kept says nothing of it, and none is made up.
      Rest: bool
      /// This answer approved the file itself, by `ok` or `rest ok`; false for an approval it only leaves as it was. `lines` does not
      /// hold it, so no signed answer does; that one covers all it says. An answer from before this was kept says nothing of it.
      Own: bool
      /// The kinds of its marks when it was answered (`ReviewMarks`); such a file is approved by its own `ok` only. [] for a file
      /// without one, and in an answer from before there were marks.
      Marks: string list }

/// What the human wrote about one file, or about the whole change.
type Comment =
    { /// `C1`, `C2` for a change and `R1` for a remark, in the order of the answer.
      Id: string
      /// `change` | `remark`
      Kind: string
      /// "" for the whole change; it has no repo and no lines then.
      Path: string
      Repo: string
      /// "" | `12` | `12-18`
      Lines: string
      Text: string }

/// The comment is about the whole change and no file.
let isGeneral (c: Comment) : bool = c.Path = ""

/// The word of an answer for the whole change, and what it means. No name of a file is signed like this: one with a blank is in quotes.
let private wholeChange = "all (the whole change)"

let placeOf (c: Comment) : string = if isGeneral c then wholeChange elif c.Lines = "" then c.Path else $"{c.Path}:{c.Lines}"

let private plainRx = Regex(@"\A[\w./@+~-]+\z", RegexOptions.CultureInvariant)

/// A value before the end of a signed line: as it is when it is one plain word, else in quotes. So the line tells where each value
/// ends, and two answers never make the same one.
let private word (s: string) : string =
    if plainRx.IsMatch s then s else JsonSerializer.Serialize(s, JsonSerializerOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping))

/// What the answer is given to, as a signature names it. `gate`: the gate the review is for.
let roundOf (round: int) (reviewId: string) (gate: string) : string = $"round {round} of the review {word reviewId}, for the gate {word gate}"

/// The whole answer as it is signed: the verdict, every file and every comment. No file: a verdict for the whole round.
let lines (round: int) (verdict: string) (parts: PartAnswer list) (comments: Comment list) : string list =
    let inRepo (repo: string) = if repo = "" then "" else word repo + ": "
    if parts.IsEmpty && comments.IsEmpty then [ $"verdict: {word verdict}, for the whole round" ]
    else
        [ $"verdict: {word verdict}"
          for a in parts do
              let before = match a.ApprovedIn with Some n when n <> round -> $" (since round {n})" | _ -> ""
              let how = if a.Rest then "(rest ok) " elif a.Marks.IsEmpty then "" else $"""(marked: {String.Join(", ", a.Marks)}) """
              $"{word a.State} {a.Number} {how}{inRepo a.Repo}{word a.Path}{before}"
          for c in comments do
              let at = if c.Lines = "" then "" else ":" + word c.Lines
              $"{word c.Id} {word c.Kind} {inRepo c.Repo}{(if isGeneral c then wholeChange else word c.Path)}{at}: {c.Text}" ]

/// The words a mark can have in an answer.
let private markKinds = "finding" :: HandoffRules.markKinds

let private linesRx = Regex(@"\A(?:[1-9][0-9]*(?:-[1-9][0-9]*)?)?\z", RegexOptions.CultureInvariant)

/// The verdict of an answer that asks for no change and leaves files unread. It approves nothing and ends no round: the human goes
/// on with the same one.
let unread = "unread"

/// The verdict that follows from an answer by file. A change for the whole change stands at no file.
let verdictOf (parts: PartAnswer list) (comments: Comment list) : string =
    if parts |> List.exists (fun p -> p.State = "changes") || comments |> List.exists (fun c -> c.Kind = "change") then "changes_requested"
    elif parts |> List.exists (fun p -> p.State = unread) then unread
    else "approved"

/// What no answer of a human holds (`ReviewParts.parse` never makes it); None: nothing. Only without a fault does `lines` tell
/// two answers apart.
let fault (round: int) (parts: PartAnswer list) (comments: Comment list) : string option =
    let ids (kind: string) = [ for c in comments do if c.Kind = kind then c.Id ]
    let inOrder (letter: string) (ids: string list) = ids = [ for i in 1 .. ids.Length -> letter + string i ]
    let numbers = parts |> List.map (fun p -> p.Number)
    let approval (p: PartAnswer) =
        match p.State, p.ApprovedIn with
        | _ when p.Rest && not p.Marks.IsEmpty -> Some $"file {p.Number} is marked, and rest ok approves no such file"
        | _ when p.Marks <> List.distinct p.Marks || p.Marks |> List.exists (fun m -> not (List.contains m markKinds)) -> Some $"file {p.Number} has a mark that there is not"
        | _, since when p.Rest && (p.State <> "approved" || since <> Some round) -> Some $"file {p.Number} cannot be one that rest ok approved in this round"
        | state, since when p.Own && (state <> "approved" || since <> Some round) -> Some $"file {p.Number} cannot be one that this answer approved itself"
        | "approved", Some n when n >= 1 && n <= round -> None
        | "approved", None -> Some $"it does not say in which round file {p.Number} was approved"
        | "unread", None when comments |> List.exists (fun c -> c.Kind = "change" && c.Path = p.Path && c.Repo = p.Repo) -> Some $"file {p.Number} is unread and has a change"
        | ("changes" | "unread"), None -> None
        | ("approved" | "changes" | "unread"), Some n -> Some $"file {p.Number} cannot have been approved in round {n}"
        | _ -> Some $"file {p.Number} is neither approved nor to be changed nor unread"
    if parts.IsEmpty && not comments.IsEmpty then Some "it holds comments and no files"
    elif numbers |> List.exists (fun n -> n < 1) || numbers <> List.sort (List.distinct numbers) then Some "its files are not numbered as in an answer"
    elif comments |> List.exists (fun c -> c.Kind <> "change" && c.Kind <> "remark") then Some "it holds a comment that is neither a change nor a remark"
    elif not (inOrder "C" (ids "change") && inOrder "R" (ids "remark")) then Some "its comments are not numbered as in an answer"
    elif comments |> List.exists (fun c -> isGeneral c && (c.Repo <> "" || c.Lines <> "")) then Some "it holds a comment on the whole change that names a repo or lines"
    elif comments |> List.exists (fun c -> not (linesRx.IsMatch c.Lines)) then Some "it holds a comment whose lines are no numbers"
    else List.tryPick approval parts

/// How many files are approved, how many of these since an earlier round, how many have a change, and how many are unread when there
/// are any.
let counts (round: int) (parts: PartAnswer list) : (string * int) list =
    let count (f: PartAnswer -> bool) = parts |> List.filter f |> List.length
    [ "approved", count (fun p -> p.State = "approved")
      "kept", count (fun p -> p.State = "approved" && p.ApprovedIn <> Some round)
      "changes", count (fun p -> p.State = "changes")
      match count (fun p -> p.State = unread) with
      | 0 -> ()
      | n -> unread, n ]

let private str (o: JsonObject) (k: string) = match o[k] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s |> Option.ofObj |> Option.defaultValue "" | _ -> "") | _ -> ""

let intOf (o: JsonObject) (k: string) : int = match o[k] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> n | _ -> 0) | _ -> 0

let into (parts: PartAnswer list) (comments: Comment list) (o: JsonObject) : unit =
    let list (items: JsonObject seq) = JsonArray([| for i in items -> i :> JsonNode | null |])
    o["parts"] <-
        list
            [ for p in parts do
                  let x = JsonObject()
                  x["number"] <- JsonValue.Create p.Number
                  x["path"] <- JsonValue.Create p.Path
                  x["repo"] <- JsonValue.Create p.Repo
                  x["state"] <- JsonValue.Create p.State
                  p.ApprovedIn |> Option.iter (fun n -> x["approved_in"] <- JsonValue.Create n)
                  if p.Rest then x["rest"] <- JsonValue.Create true
                  if p.Own then x["own"] <- JsonValue.Create true
                  if not p.Marks.IsEmpty then x["marks"] <- JsonArray([| for m in p.Marks -> JsonValue.Create m :> JsonNode | null |])
                  x ]
    o["comments"] <-
        list
            [ for c in comments do
                  let x = JsonObject()
                  x["id"] <- JsonValue.Create c.Id
                  x["kind"] <- JsonValue.Create c.Kind
                  x["path"] <- JsonValue.Create c.Path
                  x["repo"] <- JsonValue.Create c.Repo
                  if c.Lines <> "" then x["lines"] <- JsonValue.Create c.Lines
                  x["text"] <- JsonValue.Create c.Text
                  x ]

/// The answer as a decision record holds it. No parts: a verdict for the whole round.
let toJson (round: int) (reviewId: string) (parts: PartAnswer list) (comments: Comment list) : JsonObject =
    let o = JsonObject()
    o["round"] <- JsonValue.Create round
    o["review_id"] <- JsonValue.Create reviewId
    if not parts.IsEmpty then
        for (name, n) in counts round parts do o[name] <- JsonValue.Create n
        into parts comments o
    o

let from (o: JsonObject) : PartAnswer list * Comment list =
    let isTrue (n: JsonNode | null) = match n with :? JsonValue as v -> v.GetValueKind() = JsonValueKind.True | _ -> false
    let objects (key: string) = match o[key] with :? JsonArray as a -> [ for n in a do match n with :? JsonObject as x -> x | _ -> () ] | _ -> []
    [ for x in objects "parts" ->
          { Number = intOf x "number"; Path = str x "path"; Repo = str x "repo"; State = str x "state"
            ApprovedIn = (match intOf x "approved_in" with 0 -> None | n -> Some n)
            Rest = isTrue x["rest"]
            Own = isTrue x["own"]
            Marks = (match x["marks"] with :? JsonArray as a -> [ for m in a -> (match m with null -> "" | m -> m.ToString()) ] | _ -> []) } ],
    [ for x in objects "comments" -> { Id = str x "id"; Kind = str x "kind"; Path = str x "path"; Repo = str x "repo"; Lines = str x "lines"; Text = str x "text" } ]
