module Agentic.Tool.ReviewParts

// Spec 022 step 1 (FR-004, FR-010 to FR-016): a review answered file by file.
//
// - The parts are the files the package of the round names, with a number. `listOf` gives each its state.
// - `parse` reads the human's answer. One fault refuses all of it, and nothing is stored.
// - The verdict follows from the answer and is written once, as every verdict (`ReviewStore.writeAnswer`). One with files that
//   are `unread`, and no change, ends no round: the next answer goes on from it and takes its place.
// - On a run pinned `attest: hook` the list that was shown and the answer the human typed in the chat lie in the per-user
//   state (`<engine run>.review.json`), out of reach of the agents, as the answers to gates do (RunGuard, D4).
// - An approval is never stored as kept. It is worked out from the round it was given in and from what lies on disk and in
//   the index now (`ReviewShown.since`); what cannot be compared is not kept.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions

// ---------------------------------------------------------------------------
// The list
// ---------------------------------------------------------------------------

/// A file of the round and where it stands. State: `open`, `approved`, `changes`, `changed` (since it was approved), or `unread`.
type Part =
    { Number: int
      Path: string
      /// Id of the listed repo; "" for the workspace itself.
      Repo: string
      State: string
      ApprovedIn: int option
      /// Why an approval is not kept, when that is not plain from the state; "" else.
      Note: string
      /// Why it wants an `ok` of its own; [] for a file that `rest ok` covers.
      Marks: ReviewMarks.Mark list
      /// Approved in this round by `rest ok` alone, in an answer that this round goes on from.
      ByRest: bool }

/// The files of a round in the order of the repo table, the workspace itself last. The number of a file stays the same for
/// the whole round.
let filesOf (project: string) (r: ReviewStore.Round) : Result<(string * string) list, string> =
    if not r.Repos.IsEmpty then Ok [ for x in r.Repos do for p in x.Changed -> x.Id, p ]
    else
        // as the package was made: two commits, seen from the top of the repository
        Repos.runGitWith [ "GIT_CEILING_DIRECTORIES", "" ] project [ "diff"; "--name-only"; "-z"; "--no-renames"; "--no-ext-diff"; "--ignore-submodules=none"; r.Base; r.Head ] 60_000
        |> Result.map (fun text -> [ for p in text.Split '\000' do if p <> "" then "", p ])
        |> Result.mapError (fun e -> $"the files of round {r.Round} cannot be listed: {e}")

let private rangeOf (r: ReviewStore.Round) (repo: string) = r.Repos |> List.tryFind (fun x -> x.Id = repo)

/// How a file stands to the round it was approved in.
let private keptBy (project: string) (session: string) : ReviewStore.Round -> int -> string -> string -> ReviewShown.Since =
    let rounds = Collections.Generic.Dictionary<int, Result<ReviewStore.Round * (string -> string -> ReviewShown.Since), string>>()
    fun now n repo path ->
        let found =
            match rounds.TryGetValue n with
            | true, x -> x
            | _ ->
                let x = ReviewStore.readRound project session n |> Result.map (fun r -> r, ReviewShown.since true project session r)
                rounds[n] <- x
                x
        match found with
        | Error e -> ReviewShown.NotKnown e
        | Ok(was, since) ->
            match rangeOf was repo, rangeOf now repo with
            | Some a, _ when a.LeftOut.IsSome -> ReviewShown.NotKnown "that package showed only a part of the change"
            | Some a, Some b when a.Path <> b.Path || a.Base <> b.Base -> ReviewShown.NotKnown "this package starts at another commit, so it shows more or less of the file"
            | None, None when was.Repos.IsEmpty && now.Repos.IsEmpty && was.Base = now.Base -> since "" path
            | Some a, Some _ -> since a.Path path
            | _ -> ReviewShown.NotKnown "this package starts at another commit, so it shows more or less of the file"

/// How many lines of a file, with `section` as its change in round `r`, are new to the human, for `Pace`: those that changed since they
/// answered the file by itself or by `rest ok`, whatever rounds left it unread since. None: all of it is, or nothing shows that
/// they looked then: the answer was for the whole round, has no proof or looks hurried, or its diff is not that one any more.
let changedSince (project: string) (session: string) (r: ReviewStore.Round) : string -> string -> int option =
    let kept, records = lazy (Pace.read ()), lazy (GateRecords.readAll project |> fst)
    let run = lazy (ReviewStore.engineRunOf project session)
    let earlier = lazy (ReviewStore.rounds project session |> List.filter (fun n -> n < r.Round) |> List.rev)
    let answers = Collections.Generic.Dictionary<int, ReviewStore.Answer option * bool>()
    let answerTo (n: int) =
        match answers.TryGetValue n with
        | true, x -> x
        | _ ->
            let x = ReviewStore.readAnswer project session n |> Option.filter (fun a -> a.EngineRun = run.Value), (ReviewStore.stateOf project session n).IsNotAnswered
            answers[n] <- x
            x
    /// The diff of a round, when the human looked at it with every answer they gave to it.
    let diffs = Collections.Generic.Dictionary<int, Map<string, string>>()
    let diffOf (n: int) =
        match diffs.TryGetValue n with
        | true, x -> x
        | _ ->
            let looked (was: ReviewStore.Round) =
                match GateRecords.answersTo session was.ReviewId n records.Value with
                | [] -> false
                | all -> all |> List.forall (fun d -> d.Attestation <> GateRecords.senderUnknown && kept.Value |> List.exists (fun l -> l.Record = d.Id && l.Session = session && Pace.hasLooked l))
            let x =
                match ReviewStore.readRound project session n with
                | Ok was when looked was -> ReviewSince.answeredDiff project session was |> Result.map ReviewStore.sectionsOf |> Result.defaultValue Map.empty
                | _ -> Map.empty
            diffs[n] <- x
            x
    fun path section ->
        let rec back (rounds: int list) : int option =
            match rounds with
            | [] -> None
            | n :: older ->
                match answerTo n with
                | None, isOpen -> if isOpen then back older else None
                | Some a, _ ->
                    match a.Parts |> List.tryFind (fun p -> p.Path = path) with
                    | Some p when p.State = ReviewAnswer.unread -> back older
                    | Some p when p.State = "approved" -> Some(defaultArg p.ApprovedIn n)
                    | Some _ when a.Comments |> List.exists (fun c -> c.Path = path) -> Some n
                    | _ -> None
        back earlier.Value
        |> Option.bind (fun n -> (diffOf n).TryFind path)
        // another start shows more or less of the file
        |> Option.filter (fun was -> (ReviewSince.hashBefore was).IsSome && ReviewSince.hashBefore was = ReviewSince.hashBefore section)
        |> Option.map (fun was -> Pace.changedSince was section)

/// The marked files first, the destructive ones before the others. The numbers stay.
let marksFirst (parts: Part list) : Part list = parts |> List.sortBy (fun p -> ReviewMarks.rank (ReviewMarks.kindsOf p.Marks), p.Number)

/// The approval of a file that holds for a new round, for one that the newest answer says was given in round `n`: its round, and
/// whether `rest ok` gave it. An answer whose sender was not known gives none; the one that was there before it holds then, if
/// nothing took it back in between. None: there is none. Of several answers to one round the newest counts that approved the file itself.
let private knownApproval (project: string) (session: string) : int -> string -> string -> (int * bool) option =
    let records = lazy (GateRecords.readAll project |> fst)
    let rounds = Collections.Generic.Dictionary<int, GateRecords.Decision list * ReviewStore.Answer option>()
    /// The answers to a round, the newest first, and the one that stands. No answers when that one has a signature: it covers all it says.
    let answersIn (n: int) =
        match rounds.TryGetValue n with
        | true, x -> x
        | _ ->
            let rec back (all: GateRecords.Decision list) =
                match GateRecords.latestOf all with
                | Some d -> d :: back (all |> List.filter (fun x -> x.Id <> d.Id))
                | None -> []
            let x =
                match ReviewStore.readRound project session n, ReviewStore.readAnswer project session n with
                | Ok r, Some a when a.Origin = "chat" || a.Origin = "terminal" -> back (GateRecords.answersTo session r.ReviewId n records.Value), Some a
                | _, a -> [], a
            rounds[n] <- x
            x
    let before = Collections.Generic.Dictionary<int, ReviewStore.Answer option>()
    let answerBefore (n: int) =
        if not (before.ContainsKey n) then before[n] <- ReviewStore.answeredBefore project session n |> Option.map snd
        before[n]
    fun n repo path ->
        let approved (parts: ReviewStore.PartAnswer list) = parts |> List.tryFind (fun p -> p.Repo = repo && p.Path = path && p.State = "approved")
        let inRecord (d: GateRecords.Decision) = d.Review |> Option.bind (ReviewAnswer.from >> fst >> approved)
        let rec from (n: int) =
            let earlier (p: ReviewStore.PartAnswer option) = match p with Some { ApprovedIn = Some m } when m < n -> from m | _ -> None
            match answersIn n with
            | [], Some a when a.Attestation <> GateRecords.senderUnknown -> Some(n, a.Parts |> approved |> Option.exists (fun p -> p.Rest))
            | [], Some _ -> answerBefore n |> Option.bind (fun a -> approved a.Parts) |> earlier
            | [], None -> Some(n, false)
            | answers, _ ->
                let approvesNow = inRecord >> Option.exists (fun p -> p.ApprovedIn = Some n)
                let those, older = answers |> List.takeWhile approvesNow, answers |> List.skipWhile approvesNow
                // the first that had it approved is the one that did, also where nothing says so
                let gave (i: int) (d: GateRecords.Decision) = i = those.Length - 1 || d.Proof.IsSome || (inRecord d).Value.Own
                match those |> List.indexed |> List.tryFind (fun (i, d) -> gave i d && (d.Proof.IsSome || d.Attestation <> GateRecords.senderUnknown)), older with
                | Some(_, d), _ -> Some(n, (inRecord d).Value.Rest)
                | None, d :: _ -> earlier (inRecord d)
                | None, [] -> answerBefore n |> Option.bind (fun a -> approved a.Parts) |> earlier
        from n

/// The parts of a round with their states now.
let listOf (project: string) (session: string) (r: ReviewStore.Round) : Result<Part list, string> =
    filesOf project r
    |> Result.bind (fun files -> match ReviewMarks.read project session r with Some(Error e) -> Error e | Some(Ok m) -> Ok(files, m.Files) | None -> Ok(files, Map.empty))
    |> Result.map (fun (files, marks) ->
        let kept = keptBy project session r
        let answer = ReviewStore.readAnswer project session r.Round
        /// The round has an answer and goes on: files in it are unread.
        let goesOn = answer.IsSome && (ReviewStore.settled project session r.Round).IsNone
        let settled = answer.IsSome && not goesOn
        /// The answer of round `n` says that `rest ok` approved the file. One that does not say how is taken as it is.
        let byRestIn =
            let rounds = Collections.Generic.Dictionary<int, Set<string * string>>()
            fun (n: int) (repo: string) (path: string) ->
                if not (rounds.ContainsKey n) then
                    rounds[n] <- set [ for p in ReviewStore.readAnswer project session n |> Option.map (fun a -> a.Parts) |> Option.defaultValue [] do if p.Rest then p.Repo, p.Path ]
                rounds[n].Contains(repo, path)
        let before =
            match answer, ReviewStore.answeredBefore project session r.Round with
            | None, Some(_, a) -> [ for p in a.Parts do if p.State = "approved" then (p.Repo, p.Path), defaultArg p.ApprovedIn 0 ] |> Map.ofList
            | _ -> Map.empty
        let known = knownApproval project session
        /// Why a file that is not approved is open. Each answer says anew what is unread and what is to change, so the last one did.
        let notApproved =
            match answer, ReviewStore.answeredBefore project session r.Round with
            | None, Some(was, a) ->
                let isKnown = a.Attestation <> GateRecords.senderUnknown
                [ for p in a.Parts do
                      match p.State with
                      | "changes" when not isKnown -> (p.Repo, p.Path), $"an answer whose sender was not known asked for a change to it in round {was.Round}"
                      | s when s = ReviewAnswer.unread ->
                          (p.Repo, p.Path), (if isKnown then $"you have not read this file; you said so in round {was.Round}" else $"an answer whose sender was not known left it unread in round {was.Round}")
                      | _ -> () ]
                |> Map.ofList
            | _ -> Map.empty
        files
        |> List.mapi (fun i (repo, path) ->
            let part = { Number = i + 1; Path = path; Repo = repo; State = "open"; ApprovedIn = None; Note = ""; Marks = marks.TryFind path |> Option.defaultValue []; ByRest = false }
            let approvedIn (n: int) =
                match kept n repo path with
                | ReviewShown.Same -> { part with State = "approved"; ApprovedIn = Some n }
                | ReviewShown.Changed -> { part with State = "changed"; ApprovedIn = Some n }
                // or approved in this very round, and the package is still the same
                | ReviewShown.NotCompared when settled || (goesOn && n = r.Round) -> { part with State = "approved"; ApprovedIn = Some n; Note = "nothing says whether it changed since" }
                | ReviewShown.NotCompared -> { part with Note = $"approved in round {n}, but nothing says whether it changed since" }
                | ReviewShown.NotKnown why when settled -> { part with State = "approved"; ApprovedIn = Some n; Note = $"whether it changed since is not known: {why}" }
                | ReviewShown.NotKnown why -> { part with Note = $"approved in round {n}, but whether it changed since is not known: {why}" }
            let markedNow (n: int) = { part with Note = $"approved in round {n} by rest ok; it is marked now, so it needs an ok of its own" }
            match answer with
            | Some a ->
                match a.Parts |> List.tryFind (fun p -> p.Path = path && p.Repo = repo) with
                | Some p when p.State = "approved" ->
                    let n = defaultArg p.ApprovedIn r.Round
                    if goesOn && not part.Marks.IsEmpty && byRestIn n repo path then markedNow n else { approvedIn n with ByRest = p.Rest }
                | Some p -> { part with State = p.State }
                | None -> part
            | None ->
                match before.TryFind(repo, path) with
                | Some n ->
                    match known n repo path with
                    // the earlier one is for what the file was then
                    | Some(m, byRest) when m = n || kept m repo path = ReviewShown.Same -> if byRest && not part.Marks.IsEmpty then markedNow m else approvedIn m
                    | _ -> { part with Note = $"approved in round {n} by an answer whose sender was not known, so it is open again" }
                | None -> { part with Note = notApproved.TryFind(repo, path) |> Option.defaultValue "" }))

/// What an answer is bound to: the round and the list as it was shown.
let listHash (r: ReviewStore.Round) (parts: Part list) : string =
    let lines =
        [ for p in parts ->
              $"{p.Number}\t{p.Repo}\t{p.Path}\t{p.State}\t{defaultArg p.ApprovedIn 0}"
              + String.Join("", [ for m in p.Marks -> $"\t{ReviewMarks.textOf m}\t{m.Back}" ]) ]
    let bytes = Encoding.UTF8.GetBytes(String.Join("\n", $"{r.ReviewId} {r.Round}" :: lines))
    (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes)).ToLowerInvariant()

// ---------------------------------------------------------------------------
// The answer
// ---------------------------------------------------------------------------

let maxComment = 1000
let maxAnswer = 20_000
/// The handoff of the fix answers every change and may hold 8 KB.
let maxChanges = 20

let private space (c: char) = Char.IsWhiteSpace c
/// What stands between two files of an `ok` line.
let private between (c: char) = space c || c = ','

/// The session an answer names: Some "" for the bare word. None: the message is not an answer to a review.
let answerHead (text: string) : string option =
    let first = (text.TrimStart().Split '\n')[0]
    match first.Split([| ' '; '\t'; '\r' |], StringSplitOptions.RemoveEmptyEntries) with
    | [| w |] when w.Equals("review", StringComparison.OrdinalIgnoreCase) -> Some ""
    | [| w; session |] when w.Equals("review", StringComparison.OrdinalIgnoreCase) -> Some session
    | _ -> None

/// The first line is that of an answer but for a colon, another sign or a blank that is none (U+00A0): the human meant one.
let private nearAnswer (text: string) : bool =
    let first = (text.TrimStart().Split '\n')[0]
    let plain = first.Replace('\u00a0', ' ').Replace('\u202f', ' ').Trim().TrimEnd(':', '.', ',', ';', '!')
    (answerHead plain).IsSome && answerHead plain <> answerHead text

let private answerWords = [ "ok"; "change"; "remark"; "unread"; "rest" ]

/// The lines after the first one that hold something.
let private answerLines (text: string) : string list =
    text.TrimStart().Split '\n' |> Array.skip 1 |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "") |> Array.toList

let private wordOf (line: string) : string * string =
    let n = line |> Seq.takeWhile (space >> not) |> Seq.length
    line.Substring(0, n).ToLowerInvariant(), line.Substring(n).Trim()

/// Some line of it begins like a line of an answer.
let looksAnswered (text: string) : bool = answerLines text |> List.exists (fun l -> List.contains (fst (wordOf l)) answerWords)

/// `promptReview` would read it as an answer, if the review waited for one here.
let readsAsAnswer (text: string) : bool =
    match RunGuard.messageOf text with
    | RunGuard.Words text -> (answerHead text).IsSome && looksAnswered text
    | _ -> false

/// Where an answer begins in a message, on its own or below something else.
let private answerAt (prompt: string) : int option =
    let lines = prompt.Split '\n'
    lines |> Array.tryFindIndex (fun l -> (answerHead l).IsSome) |> Option.filter (fun i -> looksAnswered (String.Join("\n", Array.skip i lines)))

/// The answer names a text of the app or of another session, so it cannot be told from what they write; what to do then.
let namesForeign (prompt: string) : string option =
    match answerAt prompt, RunGuard.textInTheWay prompt with
    | Some _, Some(there, plain) ->
        Some $"The answer holds `{there}`, by which reins tells what the app or another session wrote from what the human typed. Write it as `{plain}` and send the answer again alone, or sign it in a terminal"
    | _ -> None

type private Target =
    | Found of part: Part * lines: string * rest: string
    | Fault of string * rest: string

let private linesRx = Regex(@"\G:(\d+)(?:-(\d+))?(?::(?=\s|$)|(?=\s|,|$))", RegexOptions.Compiled ||| RegexOptions.CultureInvariant)

/// The file named at the start of `text`: a name in quotes, a number, or a name of the list, blanks in it or not.
let private target (parts: Part list) (withLines: bool) (text: string) : Target =
    let norm (s: string) = s.Normalize NormalizationForm.FormC
    let ends (s: string) (i: int) = i >= s.Length || between s[i]
    /// What follows the name: lines, or the colon a human puts there.
    let after (p: Part) (s: string) (i: int) : Target option =
        if ends s i then Some(Found(p, "", s.Substring(min i s.Length)))
        elif not withLines || s[i] <> ':' then None
        elif ends s (i + 1) then Some(Found(p, "", s.Substring(i + 1)))
        else
            let m = linesRx.Match(s, i)
            if not m.Success then None
            else
                let from, upTo = m.Groups[1].Value, m.Groups[2].Value
                let number (v: string) = match Int32.TryParse v with | true, n when n > 0 -> Some n | _ -> None
                let rest = s.Substring(i + m.Length)
                match number from, (if upTo = "" then number from else number upTo) with
                | Some a, Some b when a <= b -> Some(Found(p, (if upTo = "" then string a else $"{a}-{b}"), rest))
                | _ -> Some(Fault($"'{m.Value.Substring 1}' is no line and no range of lines", rest))
    let token = String(text |> Seq.takeWhile (between >> not) |> Seq.toArray)
    let unknown (name: string) (rest: string) = Fault($"no file of this review is called '{HandoffRules.oneLine name}'", rest)
    let close = match (if text = "" then ' ' else text[0]) with '"' -> Some '"' | '\u201c' | '\u201d' | '\u201e' -> Some '\u201d' | _ -> None
    let digits = String(token |> Seq.takeWhile Char.IsAsciiDigit |> Seq.toArray)
    match close with
    | Some quote ->
        let last = text.IndexOfAny([| quote; (if quote = '"' then '"' else '\u201c') |], 1)
        if last < 0 then Fault("a quote is not closed", "")
        else
            let name = text.Substring(1, last - 1)
            match parts |> List.filter (fun p -> norm p.Path = norm name) with
            | [ p ] -> after p text (last + 1) |> Option.defaultValue (Fault($"after \"{HandoffRules.oneLine name}\" comes a blank, or :LINE or :LINE-LINE", text.Substring(last + 1)))
            | [] -> unknown name (text.Substring(last + 1))
            | _ -> Fault($"'{HandoffRules.oneLine name}' names more than one file; use the number", text.Substring(last + 1))
    | None when digits <> "" && (digits = token || (withLines && token[digits.Length] = ':')) ->
        match Int32.TryParse digits with
        | true, n when n >= 1 && n <= parts.Length -> after parts[n - 1] text digits.Length |> Option.defaultValue (Fault($"after the number {n} comes a blank, or :LINE or :LINE-LINE", text.Substring token.Length))
        | _ -> Fault($"there is no file number {digits} (1 to {parts.Length}); a file with that name is written \"{digits}\"", text.Substring token.Length)
    | None ->
        let s = let t = norm text in if t.StartsWith("./", StringComparison.Ordinal) then t.Substring 2 else t
        let hits =
            [ for p in parts do
                  let name = norm p.Path
                  if s.StartsWith(name, StringComparison.Ordinal) then
                      match after p s name.Length with
                      | Some t -> name.Length, t
                      | None -> () ]
        match hits with
        | [ _, t ] -> t
        | [] -> unknown token (text.Substring token.Length)
        | _ -> Fault($"'{HandoffRules.oneLine token}' can be more than one file; use the number, or put the name in quotes", "")

/// What follows `all` at the start of `text`. The word always means the whole change, so a file with that name has its number or
/// quotes. Error: it cannot be taken so. None: `text` begins with something else.
let private afterAll (parts: Part list) (text: string) : Result<string, string> option =
    let word = "all"
    let ends (s: string) = between s[word.Length] || s[word.Length] = ':'
    if not (text.StartsWith(word, StringComparison.OrdinalIgnoreCase)) || (text.Length > word.Length && not (ends text)) then None
    else
        let said = text.Normalize NormalizationForm.FormC
        match parts |> List.tryFind (fun p -> p.Path.Length > word.Length && ends p.Path && said.StartsWith(p.Path.Normalize NormalizationForm.FormC, StringComparison.Ordinal)) with
        | Some p -> Some(Error $"all is the whole change, and '{HandoffRules.oneLine p.Path}' is a file; name the file by its number {p.Number}")
        | None ->
            let rest = text.Substring word.Length
            if rest.Length > 1 && rest[0] = ':' && Char.IsAsciiDigit rest[1] then Some(Error "all: the whole change has no lines; a file called all is named by its number")
            else Some(Ok(rest.TrimStart(':', ',')))

/// What is wrong with an answer, and what the human can add to it so that it is right.
type Wrong =
    { Faults: string list
      /// The line for the marked files that `rest ok` left open. A destructive one is not in it: a finished line is what a tired
      /// person copies, so each of them stands there with what is lost, and its number is written by hand.
      ToAdd: string list }

let private toAdd (left: Part list) : string list =
    let own, others = left |> List.partition (fun p -> ReviewMarks.isDestructive p.Marks)
    [ if not others.IsEmpty then $"""when they are right, add this line: ok {String.Join(" ", [ for p in others -> p.Number ])}"""
      for p in own do
          let lines = String.Join("; ", [ for name, text in ReviewMarks.threeLines p.Marks -> $"{name}: {text}" ])
          $"{p.Number} {HandoffRules.oneLine p.Path} is destructive and in no line to copy. {lines}. When that is right, write ok and its number yourself" ]

/// A file with its marks in a sentence.
let private markedText (p: Part) : string = $"""{p.Number} {HandoffRules.oneLine p.Path} ({String.Join("; ", List.map ReviewMarks.textOf p.Marks)})"""

/// The comments with their ids: `C1`, `C2` for a change and `R1` for a remark, in this order.
let private numbered (comments: ReviewStore.Comment list) : ReviewStore.Comment list =
    let count = Collections.Generic.Dictionary<string, int>()
    [ for c in comments do
          let n = (match count.TryGetValue c.Kind with | true, n -> n | _ -> 0) + 1
          count[c.Kind] <- n
          { c with Id = (if c.Kind = "change" then "C" else "R") + string n } ]

/// The human's answer to the files of round `round`: the state of every file and the comments, or every fault of it.
let read (round: int) (parts: Part list) (text: string) : Result<ReviewStore.PartAnswer list * ReviewStore.Comment list, Wrong> =
    let faults = ResizeArray<string>()
    let oks = Collections.Generic.HashSet<int>()
    let unread = Collections.Generic.HashSet<int>()
    /// No part: the whole change.
    let comments = ResizeArray<string * Part option * string * string>()
    let mutable rest = false
    /// `rest unread`
    let mutable restUnread = false
    /// Marked files that only `rest ok` answers.
    let mutable left: Part list = []
    /// A line with `ok` is wrong, so which files have none is not known.
    let mutable okIsWrong = false
    let lines = answerLines text
    if text.Length > maxAnswer then faults.Add $"the answer has {text.Length} characters; {maxAnswer} are the limit"
    elif lines.IsEmpty then faults.Add "it holds no line; write ok, change, remark, unread, rest ok or rest unread"
    else
        for line in lines do
            let word, args = wordOf line
            match word with
            | "ok" | "unread" when args = "" -> faults.Add $"{word} needs a file: its number or its path"
            | "ok" | "unread" ->
                // as `target` reads it, so that what it leaves over is never longer than what it got
                let mutable left = args.Normalize NormalizationForm.FormC
                /// A turn that takes nothing ends the line; it has said why.
                let goOn (more: string) =
                    let next = more.Substring(more |> Seq.takeWhile between |> Seq.length)
                    left <- if next.Length < left.Length then next else ""
                while left <> "" do
                    match (match afterAll parts left with
                           | Some(Ok _) when word = "unread" -> Fault("all is the whole change; to say it of every file you have not answered write: rest unread", "")
                           | Some(Ok _) -> Fault("all is the whole change; to approve every file you have not answered write: rest ok", "")
                           | _ -> target parts false left) with
                    | Found(p, _, more) ->
                        (if word = "ok" then oks else unread).Add p.Number |> ignore
                        goOn more
                    | Fault(why, more) ->
                        okIsWrong <- true
                        faults.Add(if left.Equals("rest", StringComparison.OrdinalIgnoreCase) then (if word = "ok" then "to approve everything else write: rest ok" else "for everything else write: rest unread") else $"{word}: {why}")
                        goOn more
            | "rest" when args.TrimEnd('.', '!').Equals("ok", StringComparison.OrdinalIgnoreCase) -> rest <- true
            | "rest" when args.TrimEnd('.', '!').Equals("unread", StringComparison.OrdinalIgnoreCase) -> restUnread <- true
            | "rest" -> faults.Add "after rest only ok or unread can come"
            | "change" | "remark" when args = "" -> faults.Add $"{word} needs a file, or all for the whole change, and a text"
            | "change" | "remark" ->
                let add (p: Part option) (at: string) (text: string) =
                    let said = HandoffRules.oneLine(text.Trim())
                    let name = match p with Some p -> p.Path | None -> "all"
                    if said = "" then faults.Add $"{word} {name}: it needs a text"
                    elif said.Length > maxComment then faults.Add $"{word} {name}: the text has {said.Length} characters; {maxComment} are the limit"
                    else comments.Add(word, p, at, said)
                match afterAll parts args with
                | Some(Ok text) -> add None "" text
                | Some(Error why) -> faults.Add $"{word}: {why}"
                | None ->
                    match target parts true args with
                    | Fault(why, _) -> faults.Add $"{word}: {why}"
                    | Found(p, at, more) -> add (Some p) at more
            | _ -> faults.Add $"'{HandoffRules.oneLine (if word.Length > 40 then word.Substring(0, 40) else word)}' is not a word of an answer (ok, change, remark, unread, rest ok, rest unread; a comment is one line)"
        let wanted = [ for (kind, p, _, _) in comments do if kind = "change" then p ]
        let changed = wanted |> List.choose (Option.map (fun p -> p.Number)) |> Set.ofList
        for p in parts do
            if changed.Contains p.Number && oks.Contains p.Number then faults.Add $"{p.Path} is both ok and change"
            if unread.Contains p.Number && oks.Contains p.Number then faults.Add $"{p.Path} is both ok and unread"
            if unread.Contains p.Number && changed.Contains p.Number then faults.Add $"{p.Path} is both change and unread; write a remark to say something about a file you have not read"
        if rest && restUnread then faults.Add "rest ok and rest unread cannot both be there"
        // the fix of every repo with a file answers the changes for the whole change, next to its own
        let general = wanted |> List.filter Option.isNone |> List.length
        for repo in parts |> List.map (fun p -> p.Repo) |> List.distinct do
            let n = general + (wanted |> List.filter (function Some p -> p.Repo = repo | None -> false) |> List.length)
            if n > maxChanges then
                let where = (if repo = "" then "the workspace itself" else repo) + (if general > 0 then ", with those for the whole change" else "")
                faults.Add $"{n} changes in {where}; {maxChanges} are the limit for one round"
        // told together with every other fault, so that the human corrects the answer once
        if rest && not okIsWrong then
            left <- parts |> List.filter (fun p -> not (p.Marks.IsEmpty || changed.Contains p.Number || oks.Contains p.Number || unread.Contains p.Number || p.State = "approved")) |> marksFirst
        // with a fault above a file may only look as if it had no answer
        if faults.Count = 0 then
            for p in parts do
                if not (changed.Contains p.Number || oks.Contains p.Number || unread.Contains p.Number || rest || restUnread || p.State = "approved") then
                    let why = (if p.State = "changed" then [ "it changed since it was approved" ] else []) @ List.map ReviewMarks.textOf p.Marks
                    faults.Add($"{p.Number} {p.Path} has no answer" + (if why.IsEmpty then "" else $""" ({String.Join("; ", why)})"""))
            // all of it was approved before
            if faults.Count = 0 && not (rest || restUnread) && oks.Count = 0 && unread.Count = 0 && wanted.IsEmpty then
                faults.Add "no file is open any more, and a remark approves nothing; to approve the round write: rest ok"
    if faults.Count > 0 || not left.IsEmpty then
        Error
            { Faults = List.distinct (List.ofSeq faults) @ [ for p in left -> $"rest ok does not cover a marked file: {markedText p}" ]
              ToAdd = toAdd left }
    else
        let changed = [ for (kind, p, _, _) in comments do match p with Some p when kind = "change" -> p.Number | _ -> () ] |> Set.ofList
        Ok(
            [ for p in parts ->
                let isKept = p.State = "approved" && not (oks.Contains p.Number)
                let state =
                    if changed.Contains p.Number then "changes"
                    elif unread.Contains p.Number || (restUnread && not (oks.Contains p.Number || p.State = "approved")) then ReviewAnswer.unread
                    else "approved"
                { Number = p.Number; Path = p.Path; Repo = p.Repo
                  State = state
                  ApprovedIn = (if state <> "approved" then None elif isKept then p.ApprovedIn else Some round)
                  // in a round that goes on, an approval stays what it was
                  Rest = state = "approved" && (if isKept then p.ByRest && p.ApprovedIn = Some round else not (oks.Contains p.Number))
                  Own = state = "approved" && not isKept
                  Marks = ReviewMarks.kindsOf p.Marks } ],
            numbered [ for (kind, p, at, said) in comments -> { Id = ""; Kind = kind; Path = (match p with Some p -> p.Path | None -> ""); Repo = (match p with Some p -> p.Repo | None -> ""); Lines = at; Text = said } ]
        )

/// The same with all that is wrong in one list.
let parse (round: int) (parts: Part list) (text: string) : Result<ReviewStore.PartAnswer list * ReviewStore.Comment list, string list> =
    read round parts text |> Result.mapError (fun w -> w.Faults @ w.ToAdd)

/// How many files only `rest ok` approved.
let byRest (parts: ReviewStore.PartAnswer list) : int = parts |> List.filter (fun p -> p.Rest) |> List.length

/// The verdict that follows from an answer.
let verdictOf = ReviewAnswer.verdictOf

/// `path:12-18`, or the whole change
let placeOf = ReviewAnswer.placeOf

let counted (n: int) (what: string) : string = if n = 1 then $"1 {what}" else $"{n} {what}s"

/// `3 approved, 1 change, 1 remark`
let countsText (parts: ReviewStore.PartAnswer list) (comments: ReviewStore.Comment list) : string =
    let approved = parts |> List.filter (fun p -> p.State = "approved") |> List.length
    let of' (kind: string) = comments |> List.filter (fun c -> c.Kind = kind) |> List.length
    let unread = parts |> List.filter (fun p -> p.State = ReviewAnswer.unread) |> List.length
    String.Join(", ", [ $"{approved} approved"; counted (of' "change") "change" ] @ (if unread = 0 then [] else [ $"{unread} unread" ]) @ (match of' "remark" with 0 -> [] | n -> [ counted n "remark" ]))

/// The marked files this round approved: `2 marked files, each by its own ok`; "" when there is none. One kept from before is not
/// told here: an older answer does not always say how it was given.
let ownOkText (round: int) (parts: ReviewStore.PartAnswer list) : string =
    match parts |> List.filter (fun p -> p.State = "approved" && p.ApprovedIn = Some round && not p.Marks.IsEmpty) |> List.length with
    | 0 -> ""
    | 1 -> "1 marked file, by its own ok"
    | n -> $"{n} marked files, each by its own ok"

/// The counts, and what the numbers of the answer meant: every place with a comment, and the reach of `rest ok`.
let saidText (round: int) (parts: ReviewStore.PartAnswer list) (comments: ReviewStore.Comment list) : string =
    String.Join("; ",
        [ countsText parts comments
          for c in comments do $"{c.Kind} {HandoffRules.oneLine (placeOf c)}"
          if ownOkText round parts <> "" then ownOkText round parts
          if byRest parts > 0 then $"""rest ok covers {counted (byRest parts) "file"}""" ])

// ---------------------------------------------------------------------------
// What was shown and what was answered in the chat (per-user state)
// ---------------------------------------------------------------------------

type ChatAnswer =
    { Text: string
      At: string
      PromptHash: string
      Chat: string option
      From: RunGuard.SentIn option }

type Shown =
    { Run: string
      Round: int
      ReviewId: string
      /// `listHash` of the list below.
      List: string
      At: string
      /// The chat the list was shown in; None: not known, any chat of the workspace may answer.
      Chat: string option
      Parts: Part list
      Answer: ChatAnswer option
      /// The older round whose list was shown after this one: the numbers the human sees now are those of that list.
      Older: int option
      /// What the list said about files that are not in the package. The prompt hook repeats it: it has a time box and may not
      /// ask git. [] from an older build.
      Told: string list
      /// The rounds after which the human allowed one more, although the limit was reached.
      Extra: int list
      /// The last round after whose approval the questions about what is lost were given out (spec 022 FR-034); 0: none.
      AsksRound: int
      /// The chat that got them, until `step next` shows the gate there again: what the human types there may answer a question.
      AsksIn: string option
      /// When they were given out; "" from an older build.
      AsksAt: string
      /// The human typed something in that chat before the gate was shown again.
      AsksHeard: bool
      /// The first messages of those, each with its hash: who sent them is looked up when it matters. [] from an older build.
      AsksFrom: (RunGuard.SentIn * string) list }

let engineRunOf = ReviewStore.engineRunOf

let shownPath (project: string) (session: string) (run: string) : string option =
    RunGuard.answersPath project session run |> Option.map (fun p -> p.Substring(0, p.Length - "answers.json".Length) + "review.json")

let private str (o: JsonObject) (key: string) : string =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> s | _ -> "")
    | _ -> ""

let private num (o: JsonObject) (key: string) : int =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> n | _ -> 0)
    | _ -> 0

let private objects (o: JsonObject) (key: string) : JsonObject list =
    match o[key] with
    | :? JsonArray as a -> [ for n in a do match n with :? JsonObject as x -> x | _ -> () ]
    | _ -> []

let private opt (s: string) = if s = "" then None else Some s

let private numbers (o: JsonObject) (key: string) : int list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose (function :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> Some n | _ -> None) | _ -> None) |> List.ofSeq
    | _ -> []

let private strings (o: JsonObject) (key: string) : string list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose (function :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> List.ofSeq
    | _ -> []

let partJson (p: Part) : JsonObject =
    let x = JsonObject()
    x["number"] <- JsonValue.Create p.Number
    x["path"] <- JsonValue.Create p.Path
    x["repo"] <- (if p.Repo = "" then null else JsonValue.Create p.Repo :> JsonNode)
    x["state"] <- JsonValue.Create p.State
    x["approved_in"] <- (match p.ApprovedIn with Some n -> JsonValue.Create n :> JsonNode | None -> null)
    x["note"] <- (if p.Note = "" then null else JsonValue.Create p.Note :> JsonNode)
    if not p.Marks.IsEmpty then x["marks"] <- ReviewMarks.markList p.Marks
    if p.ByRest then x["by_rest"] <- JsonValue.Create true
    x

let readShown (project: string) (session: string) (run: string) : Shown option =
    match shownPath project session run with
    | Some p when run <> "" && File.Exists p ->
        try
            match JsonNode.Parse(Registry.readShared p) with
            | :? JsonObject as o ->
                Some
                    { Run = str o "engine_run_id"; Round = num o "round"; ReviewId = str o "review_id"; List = str o "list"; At = str o "shown_at"; Chat = opt (str o "chat")
                      Parts = [ for x in objects o "parts" -> { Number = num x "number"; Path = str x "path"; Repo = str x "repo"; State = str x "state"; ApprovedIn = (match num x "approved_in" with 0 -> None | n -> Some n); Note = str x "note"; Marks = ReviewMarks.marksIn x["marks"]; ByRest = (match x["by_rest"] with :? JsonValue as v -> v.GetValueKind() = System.Text.Json.JsonValueKind.True | _ -> false) } ]
                      Answer = (match o["answer"] with :? JsonObject as a -> Some { Text = str a "text"; At = str a "at"; PromptHash = str a "prompt_hash"; Chat = opt (str a "chat"); From = RunGuard.sentInOf a } | _ -> None)
                      Older = (match num o "older_list" with 0 -> None | n -> Some n)
                      Told = strings o "told"
                      Extra = numbers o "more_rounds_after"
                      AsksRound = num o "asks_round"; AsksIn = opt (str o "asks_in"); AsksAt = str o "asks_at"; AsksHeard = o.ContainsKey "asks_heard"
                      AsksFrom = [ for x in objects o "asks_from" do match RunGuard.sentInOf x with Some from -> from, str x "prompt_hash" | None -> () ] }
            | _ -> None
        with _ -> None
    | _ -> None

let writeShown (project: string) (session: string) (s: Shown) : Result<unit, string> =
    match shownPath project session s.Run with
    | None -> Error "the session or the engine run has a name that cannot be used for a file"
    | Some path ->
        let o = JsonObject()
        o["version"] <- JsonValue.Create 1
        o["engine_run_id"] <- JsonValue.Create s.Run
        o["round"] <- JsonValue.Create s.Round
        o["review_id"] <- JsonValue.Create s.ReviewId
        o["list"] <- JsonValue.Create s.List
        o["shown_at"] <- JsonValue.Create s.At
        s.Chat |> Option.iter (fun c -> o["chat"] <- JsonValue.Create c)
        o["parts"] <- JsonArray([| for p in s.Parts -> partJson p :> JsonNode | null |])
        match s.Answer with
        | Some a ->
            let x = JsonObject()
            x["text"] <- JsonValue.Create a.Text
            x["at"] <- JsonValue.Create a.At
            x["prompt_hash"] <- JsonValue.Create a.PromptHash
            a.Chat |> Option.iter (fun c -> x["chat"] <- JsonValue.Create c)
            RunGuard.sentInTo x a.From
            o["answer"] <- x
        | None -> ()
        s.Older |> Option.iter (fun n -> o["older_list"] <- JsonValue.Create n)
        if not s.Told.IsEmpty then o["told"] <- JsonArray([| for line in s.Told -> JsonValue.Create line :> JsonNode | null |])
        if not s.Extra.IsEmpty then o["more_rounds_after"] <- JsonArray([| for n in s.Extra -> JsonValue.Create n :> JsonNode | null |])
        if s.AsksRound > 0 then o["asks_round"] <- JsonValue.Create s.AsksRound
        s.AsksIn |> Option.iter (fun c -> o["asks_in"] <- JsonValue.Create c)
        if s.AsksAt <> "" then o["asks_at"] <- JsonValue.Create s.AsksAt
        if s.AsksHeard then o["asks_heard"] <- JsonValue.Create true
        if not s.AsksFrom.IsEmpty then
            o["asks_from"] <-
                JsonArray(
                    [| for from, hash in s.AsksFrom ->
                           let x = JsonObject()
                           RunGuard.sentInTo x (Some from)
                           x["prompt_hash"] <- JsonValue.Create hash
                           x :> JsonNode | null |])
        Registry.writeUserState path (o.ToJsonString PipelineHome.jsonOptions + "\n")

/// The run lock of the session when its answers count only with the human's own message.
let attestedLock (project: string) (session: string) : RunGuard.RunLock option =
    match engineRunOf project session with
    | "" -> None
    | run ->
        match RunGuard.read project session run with
        | Ok(Some l) when l.Attest = RunGuard.attestHook && l.Status = "locked" -> Some l
        | _ -> None

/// An answer to the round waits to be stored.
let isAnswered (project: string) (session: string) (r: ReviewStore.Round) : bool =
    match attestedLock project session |> Option.bind (fun lock -> readShown project session lock.RunId) with
    | Some s -> s.Round = r.Round && s.ReviewId = r.ReviewId && s.Answer.IsSome
    | None -> false

/// Keep what was shown, so that the hook can judge an answer to it. The same list shown again to the same chat keeps an answer
/// that is already there. `told`: what it says about files that are not in the package.
let noteShown (project: string) (session: string) (now: DateTime) (r: ReviewStore.Round) (told: string list) (parts: Part list) : Result<unit, string> =
    match attestedLock project session with
    | None -> Ok()
    | Some lock ->
        let chat =
            RunGuard.chatBinding project session now
            |> Option.orElseWith (fun () -> RunGuard.openGatesOf lock |> List.tryLast |> Option.bind (fun g -> g.Chat))
        let hash = listHash r parts
        let before = readShown project session lock.RunId
        match before with
        | Some s when s.List = hash && (chat.IsNone || s.Chat = chat) -> if s.Older.IsNone && s.Told = told then Ok() else writeShown project session { s with Older = None; Told = told }
        | _ ->
            writeShown project session
                { Run = lock.RunId; Round = r.Round; ReviewId = r.ReviewId; List = hash; At = now.ToUniversalTime().ToString "o"; Chat = chat; Parts = parts; Answer = None; Older = None; Told = told
                  Extra = before |> Option.map (fun s -> s.Extra) |> Option.defaultValue []
                  AsksRound = before |> Option.map (fun s -> s.AsksRound) |> Option.defaultValue 0
                  AsksIn = before |> Option.bind (fun s -> s.AsksIn)
                  AsksAt = before |> Option.map (fun s -> s.AsksAt) |> Option.defaultValue ""
                  AsksHeard = before |> Option.exists (fun s -> s.AsksHeard)
                  AsksFrom = before |> Option.map (fun s -> s.AsksFrom) |> Option.defaultValue [] }

/// `GateCapture.recordAbandoned`, which also knows of a review that was answered by file in the chat. `folder`: where the run was
/// shown, when that is not `project` (the copy of a session).
let recordAbandoned (folder: string) (project: string) (now: DateTime) (session: string) (lock: RunGuard.RunLock) (how: string) : string list =
    let byFile = readShown folder session lock.RunId |> Option.bind (fun s -> s.Answer) |> Option.map (fun a -> a.At, ChatOrigin.look 0 a.Chat a.PromptHash a.From)
    GateCapture.recordAbandonedWith byFile project now session lock how

let private shownNow (project: string) (session: string) : Shown option =
    attestedLock project session |> Option.bind (fun lock -> readShown project session lock.RunId)

/// The questions about the approval of `round`, by the message `answer`, are given out: to the chat that runs this, or, when no hook
/// saw it since that message, to the one that approved.
let noteAsks (project: string) (session: string) (round: int) (answer: ChatAnswer option) (now: DateTime) : Result<unit, string> =
    match shownNow project session with
    | Some s ->
        let since = answer |> Option.bind (fun a -> RunGuard.parseTime a.At) |> Option.map (fun at -> (now.ToUniversalTime() - at).TotalSeconds) |> Option.defaultValue infinity
        let chat = RunGuard.chatBindingWithin (min since RunGuard.chatBindingSeconds) project session now |> Option.orElse (answer |> Option.bind (fun a -> a.Chat)) |> Option.orElse s.Chat
        writeShown project session { s with AsksRound = round; AsksIn = chat; AsksAt = now.ToUniversalTime().ToString "o"; AsksHeard = false; AsksFrom = [] }
    | None -> Error "what was shown in the chat cannot be read"

/// The chat in which the questions may still go on.
let askedIn (project: string) (session: string) : string option = shownNow project session |> Option.bind (fun s -> s.AsksIn)

/// When they were given out.
let askedAt (project: string) (session: string) : DateTime option = shownNow project session |> Option.bind (fun s -> RunGuard.parseTime s.AsksAt)

/// Of so many messages it is kept where they stand.
let private keptHeard = 5

/// The human did not send it, or it cannot be looked up any more.
let private isOthers (s: Shown) (from: RunGuard.SentIn, hash: string) : bool =
    match ChatOrigin.look 0 s.AsksIn hash (Some from) with
    | ChatOrigin.Other _ | ChatOrigin.NoFile _ -> true
    | ChatOrigin.Human | ChatOrigin.NotKnown _ -> false

/// The human typed something in that chat: `prompt`, which may be a note of the host as well.
let noteHeard (from: RunGuard.SentIn option) (project: string) (session: string) (prompt: string) : unit =
    match shownNow project session, RunGuard.messageOf prompt with
    | _, (RunGuard.Foreign _ | RunGuard.OnlyNotes) -> ()
    | Some s, _ when not s.AsksHeard || not s.AsksFrom.IsEmpty ->
        // those of others make room
        let before = if s.AsksFrom.Length < keptHeard then s.AsksFrom else s.AsksFrom |> List.filter (isOthers s >> not)
        if before.Length < keptHeard then
            // one without an id counts as before, and then the others need no look
            let from = match from with Some from -> before @ [ from, RunGuard.promptHash prompt ] | None -> []
            writeShown project session { s with AsksHeard = true; AsksFrom = from } |> ignore
    | _ -> ()

let private unheardIn (s: Shown) : bool = s.AsksAt <> "" && (not s.AsksHeard || (not s.AsksFrom.IsEmpty && s.AsksFrom |> List.forall (isOthers s)))

/// The human typed nothing there from the questions until the gate was shown again. Not known from an older build.
let unheard (project: string) (session: string) : bool = shownNow project session |> Option.exists unheardIn

/// The gate is shown again or answered, so they are over.
let endAsks (project: string) (session: string) : unit =
    // whether the human spoke is settled now, while the chat is known
    shownNow project session |> Option.iter (fun s -> if s.AsksIn.IsSome then writeShown project session { s with AsksIn = None; AsksHeard = not (unheardIn s); AsksFrom = [] } |> ignore)

/// The last round whose questions were given out.
let askedRound (project: string) (session: string) : int option =
    shownNow project session |> Option.map (fun s -> s.AsksRound) |> Option.filter (fun n -> n > 0)

/// The list of an older round is shown: an answer with numbers would now mean that one. An answer already recorded stays.
let noteOlder (project: string) (session: string) (round: int) : Result<unit, string> =
    match attestedLock project session |> Option.bind (fun lock -> readShown project session lock.RunId) with
    | Some s when s.Older <> Some round -> writeShown project session { s with Older = Some round }
    | _ -> Ok()

let answerHint = "ok N, change N TEXT, remark N TEXT, change all TEXT for the whole change, unread N, rest ok or rest unread"

/// The rounds that wait for the human's own message, each with its list when that was shown. Files only, no git.
let private waitingRounds (project: string) (sessions: string list) : (string * ReviewStore.Round * Shown option) list =
    [ for session in sessions do
          match attestedLock project session, ReviewStore.latestRound project session with
          | Some lock, Ok r when (ReviewStore.settled project session r.Round).IsNone -> session, r, readShown project session lock.RunId |> Option.filter (fun s -> s.Round = r.Round && s.ReviewId = r.ReviewId)
          | _ -> () ]

/// A list that was shown in another chat, or in none (spec 023 FR-013), is not answered in `chat`.
let private shownIn (chat: string option) (s: Shown option) = match s with Some s -> s.Chat.IsSome && s.Chat = chat | None -> true

/// What a message in `chat` could answer: the open gates and the reviews, by name. `chat` None: not known, so all of them.
let waitsFor (project: string) (sessions: string list) (chat: string option) : string list =
    [ for session in sessions do
          for g in attestedLock project session |> Option.map RunGuard.openGatesOf |> Option.defaultValue [] do
              if chat.IsNone || g.Chat = chat then $"gate {g.Gate} of session {session}"
      for (session, _, shown) in waitingRounds project sessions do
          if chat.IsNone || shownIn chat shown then $"the review of session {session}" ]

/// The command that shows what is there now. Without a repo table a package holds commits only, so these come first.
let openAgain (project: string) (session: string) : string =
    let t = Repos.read project
    (if t.Repos.IsEmpty && t.Problems.IsEmpty then "commit the changes first, then " else "") + $"reins review open {session}"

/// How the human takes back an approval of files in an answer that is given, by the verdict of that answer (spec 022 FR-031).
let wayBack (project: string) (session: string) (verdict: string) : string =
    match verdict with
    | "approved" -> $"To take it back, a new round: {openAgain project session}, then `unread N` or `change N TEXT` with the numbers of its list."
    | v when v = ReviewAnswer.unread -> "The round is still open: `unread N` opens a file again, and reins queue later puts it off."
    | _ -> "To take an approval back: `unread N` or `change N TEXT` in the next round."

let answeredAlready (project: string) (session: string) (v: ReviewStore.VerdictRecord) : string =
    $"is answered already: {v.Verdict} (from {ReviewStore.sourceShown project session v}, {v.At})"

/// One message of the human (`hook prompt-submit`): an answer to an open review is recorded, and the lines tell the human what
/// was recorded or what is wrong with it. No line: the message has nothing to do with a review. A message that is no answer
/// takes back one that was recorded and not used yet, as at a gate.
let promptReviewFrom (from: RunGuard.SentIn option) (project: string) (sessions: string list) (prompt: string) (chat: string option) (now: DateTime) : string list =
    let waiting = waitingRounds project sessions
    let mine = shownIn chat
    match RunGuard.messageOf prompt with
    // the host wrote it, or it holds what somebody else said: it takes nothing back either
    | RunGuard.Foreign _ | RunGuard.OnlyNotes -> []
    | message ->
    /// The human typed an answer below something else.
    let below () =
        match answerAt prompt with
        | Some _ when not waiting.IsEmpty ->
            let session, r, _ = waiting.Head
            match (if message = RunGuard.Unclear then namesForeign prompt else None) with
            | Some what -> [ $"reins: nothing was recorded for the review of session {session}. {what}: reins review answer {session} --round {r.Round} --file - --sign" ]
            | None ->
            [ $"reins: this message holds an answer to a review below something else, so nothing was recorded. Send the answer again alone, with the word review as its first line, or sign it in a terminal: reins review answer {session} --round {r.Round} --file - --sign" ]
        | _ -> []
    let typed = prompt
    let prompt = match message with RunGuard.Words text -> text | _ -> ""
    let save (session: string) (s: Shown) (answer: ChatAnswer option) = writeShown project session { s with Answer = answer }
    let head =
        match answerHead prompt with
        // "review it", "review again": no session that waits, and nothing in it looks like an answer
        | Some named when named <> "" && not (waiting |> List.exists (fun (s, _, _) -> s = named)) && not (looksAnswered prompt) -> None
        | head -> head
    match head with
    | _ when nearAnswer prompt && looksAnswered prompt && not waiting.IsEmpty ->
        for (session, _, shown) in waiting do
            match shown with
            | Some({ Answer = Some a } as s) when a.Chat = chat -> save session s None |> ignore
            | _ -> ()
        [ $"reins: this looks like an answer to a review, but the first line must be only the word review, or review and the session with a plain blank between ({answerHint} on the lines below); nothing was recorded" ]
    | None ->
        [ for (session, _, shown) in waiting do
              match shown with
              | Some({ Answer = Some a } as s) when a.Chat = chat ->
                  match save session s None with
                  | Ok() -> $"reins: your answer to the review of session {session} was withdrawn, because this message is not one; send the answer again when it still counts"
                  | Error e -> $"reins: your earlier answer to the review of session {session} could not be withdrawn ({e})"
              | _ -> () ]
        @ below ()
    | Some named ->
        let named = if named = "" then None else Some named
        let fits = waiting |> List.filter (fun (session, _, _) -> match named with Some n -> n = session | None -> true)
        let here, elsewhere = fits |> List.partition (fun (_, _, shown) -> mine shown)
        let answered =
            if not (fits.IsEmpty && looksAnswered prompt) then []
            else
                [ for session in sessions do
                      if named.IsNone || named = Some session then
                          match ReviewStore.latestRound project session with
                          | Ok r when not (ReviewStore.fromEarlierRun project session r.Round) ->
                              match ReviewStore.settled project session r.Round with
                              | Some v -> $"reins: round {r.Round} of the review of session {session} {answeredAlready project session v}; nothing was recorded from this message. {wayBack project session v.Verdict}"
                              | None -> ()
                          | _ -> () ]
        match here, elsewhere with
        | [], [] when not answered.IsEmpty -> List.truncate 3 answered
        | [], [] when waiting.IsEmpty || not (looksAnswered prompt) -> []
        | [], [] -> [ $"""reins: no review of a session '{HandoffRules.oneLine (defaultArg named "")}' waits for an answer; nothing was recorded. Waiting: {String.Join(", ", [ for (s, _, _) in waiting -> s ])}""" ]
        | [], (session, r, Some { Chat = None }) :: _ ->
            let command = RunGuard.letAgentRun $"reins review parts {session}"
            [ $"reins: the files of review round {r.Round} of session {session} were not shown in a chat yet; nothing was recorded. To answer in a chat, let its agent {command}, and send the answer after it. Or in a terminal: reins review answer {session} --round {r.Round} --file FILE{ReviewStore.signWord project session r}" ]
        | [], (session, _, _) :: _ ->
            let command = RunGuard.letAgentRun $"reins review parts {session}"
            [ $"reins: the review of session {session} waits for an answer in the chat that showed it; nothing was recorded. To answer here, let the agent {command}, and send the answer after it" ]
        | _ :: _ :: _, _ ->
            [ $"""reins: several reviews wait for an answer ({String.Join(", ", [ for (s, _, _) in here -> s ])}); nothing was recorded. Begin with the session, for example: review {(let (s, _, _) = here.Head in s)}""" ]
        | [ session, r, Some({ Older = Some old } as shown) ], _ ->
            save session shown None |> ignore
            [ $"reins: the list shown last is that of round {old}, and round {r.Round} is open, with other numbers; nothing was recorded. Show its files with: reins review parts {session}, then send the answer again" ]
        | [ session, r, None ], _ -> [ $"reins: the files of review round {r.Round} of session {session} were not shown in this chat yet; nothing was recorded. Show them with: reins review parts {session}, then send the answer again" ]
        | [ session, r, Some shown ], _ ->
            let refuse (wrong: Wrong) =
                let faults = wrong.Faults
                save session shown None |> ignore
                let shownFaults = faults |> List.truncate 20
                $"reins: your answer to review round {r.Round} of session {session} was not recorded:"
                :: [ for f in shownFaults -> $"  - {f}" ]
                @ [ if faults.Length > shownFaults.Length then $"  - and {faults.Length - shownFaults.Length} more"
                    // outside of the limit above
                    for l in wrong.ToAdd do $"reins: {l}"
                    $"reins: your message stays as you wrote it; correct it and send all of it again ({answerHint}); show the list with: reins review parts {session}" ]
            match read r.Round shown.Parts prompt, ReviewStore.provenBefore "chat" project session r with
            | Error wrong, _ -> refuse wrong
            | Ok _, Some why ->
                save session shown None |> ignore
                [ $"reins: your answer to review round {r.Round} of session {session} was not recorded: {why}" ]
            | Ok(parts, comments), None ->
                match save session shown (Some { Text = prompt; At = now.ToUniversalTime().ToString "o"; PromptHash = RunGuard.promptHash typed; Chat = chat; From = from }) with
                | Error e -> [ $"reins: your answer to the review could not be recorded ({e})" ]
                | Ok() ->
                    [ $"reins: recorded your answer to review round {r.Round} of session {session}: {saidText r.Round parts comments}. The agent stores it with: reins review answer {session} --round {r.Round}"
                      for line in shown.Told do $"reins: {line}" ]

let promptReview : string -> string list -> string -> string option -> DateTime -> string list = promptReviewFrom None

// ---------------------------------------------------------------------------
// How fast it was answered (`Pace`)
// ---------------------------------------------------------------------------

let paceQuestion (round: int) : string = $"review round {round}"

/// The question of a round, and what makes it the same one.
let paceOf (r: ReviewStore.Round) : string * string = paceQuestion r.Round, r.ReviewId

/// The files that an answer to round `r` approves itself, before it is stored.
let newlyApproved (project: string) (session: string) (r: ReviewStore.Round) (answers: ReviewStore.PartAnswer list) : string list =
    let before = ReviewStore.readAnswer project session r.Round |> Option.map (fun a -> [ for x in a.Parts do if x.State = "approved" then x.Path ]) |> Option.defaultValue []
    [ for x in answers do if x.State = "approved" && x.ApprovedIn = Some r.Round && not (List.contains x.Path before) then x.Path ]

/// An answer to round `r` that approves the files `approved`; who gave it and when is the caller's.
let paceAnswer (project: string) (session: string) (r: ReviewStore.Round) (way: string) (verdict: string) (approved: string list) (comments: ReviewStore.Comment list) : Pace.Answer =
    let sections = lazy (try ReviewStore.sectionsOf (File.ReadAllText(ReviewStore.diffPath project session r.Round)) with _ -> Map.empty)
    /// The content of a file that is in this answer under two names, once as deleted and once as new.
    let moved =
        lazy
            (let isNone (hash: string) = hash |> Seq.forall ((=) '0')
             let ends = [ for path in approved do match sections.Value.TryFind path with Some s -> ReviewSince.hashBefore s, ReviewSince.hashAfter s | None -> () ]
             Set.intersect
                 (set [ for e in ends do match e with Some a, Some b when isNone b -> a | _ -> () ])
                 (set [ for e in ends do match e with Some a, Some b when isNone a -> b | _ -> () ]))
    let isMoved (section: string) = [ ReviewSince.hashBefore section; ReviewSince.hashAfter section ] |> List.exists (Option.exists moved.Value.Contains)
    let since = changedSince project session r
    let lines (path: string) =
        match sections.Value.TryFind path with
        | Some section when not (isMoved section) -> since path section |> Option.defaultWith (fun () -> Pace.changedLines section)
        | _ -> 0
    let question, content = paceOf r
    { Project = project; Session = session; Question = question; Content = content; Way = way; Answer = verdict; Proven = false; At = None; Shown = None; Record = ""; Texts = []; Left = []; Earlier = []
      Commits = [ for path, commit in (if r.Repos.IsEmpty then [ "", r.Head ] else [ for x in r.Repos -> x.Path, x.Head ]) do if commit <> "" then path, commit ]
      Files =
        [ for path in List.distinct approved ->
              { Path = path
                Hash = RunGuard.fileHash (Path.Combine(project, path)) |> Option.defaultValue ""
                Lines = lines path
                Read = comments |> List.exists (fun c -> c.Path = path && c.Lines <> "") } ]
      Open = (verdict = ReviewAnswer.unread)
      Destroys = false }

/// What is said of a hurried approval of files of `parts`. `back`: of `wayBack`.
let paceTold (back: string) (parts: Part list) (h: Pace.Haste) : Pace.Told =
    let marked =
        [ for p in parts do
              match ReviewMarks.kindsOf p.Marks with
              | [] -> ()
              | kind :: _ -> ReviewMarks.kinds |> List.tryFindIndex ((=) kind), (p.Path, p.Marks |> List.find (fun m -> m.Kind = kind) |> ReviewMarks.shortText) ]
        |> List.sortBy fst
        |> List.map snd
    { Why = h.Why; Places = Pace.placesOf marked h; Back = back }

/// Of the answer that the hook recorded at `now` for the round that waits in `session`. Files only, no git.
let hurriedInChat (project: string) (session: string) (now: DateTime) : Pace.Told option =
    match attestedLock project session |> Option.bind (fun lock -> readShown project session lock.RunId), ReviewStore.latestRound project session with
    | Some({ Answer = Some a } as s), Ok r when a.At = now.ToUniversalTime().ToString "o" && r.Round = s.Round && r.ReviewId = s.ReviewId ->
        match read s.Round s.Parts a.Text with
        | Error _ -> None
        | Ok(answers, comments) ->
            let earlier = ReviewStore.readAnswer project session r.Round |> Option.map (fun x -> x.Comments) |> Option.defaultValue []
            let verdict = verdictOf answers comments
            Pace.foresee now (fun () -> { paceAnswer project session r "chat" verdict (newlyApproved project session r answers) (earlier @ comments) with Proven = true; At = Some now })
            |> Option.map (paceTold (wayBack project session verdict) s.Parts)
    | _ -> None

// ---------------------------------------------------------------------------
// The limit of rounds
// ---------------------------------------------------------------------------

let defaultRounds = 3

/// `review_rounds` of the installed lane.
let roundLimit (project: string) (workflowId: string) : int =
    if workflowId = "" then defaultRounds
    else
        Lanes.parsePackage Lanes.Project project (Path.Combine(project, ".specify", "workflows", workflowId)) (ResizeArray())
        |> Option.bind (fun lane -> lane.ReviewRounds)
        |> Option.defaultValue defaultRounds

/// How many rounds of this engine run, up to `round`, ended with changes given by file. One whose answer does not count is one of
/// them when its record says so: the limit does not move because a file got lost.
let roundsUsed (project: string) (session: string) (run: string) (round: int) : int =
    let changes (engineRun: string) (parts: ReviewStore.PartAnswer list, comments) = engineRun = run && not parts.IsEmpty && verdictOf parts comments = "changes_requested"
    ReviewStore.rounds project session
    |> List.filter (fun n ->
        n <= round
        && (match ReviewStore.stateOf project session n with
            | ReviewStore.Counts _ -> ReviewStore.readAnswer project session n |> Option.exists (fun a -> changes a.EngineRun (a.Parts, a.Comments))
            | ReviewStore.DoesNotCount { Record = Some(d, _) } -> changes d.EngineRun (ReviewAnswer.from d.Review.Value)
            | _ -> false))
    |> List.length

/// The changes of this round may still be handed out.
let mayFix (project: string) (session: string) (run: string) (limit: int) (round: int) : bool =
    roundsUsed project session run round < limit
    || (match readShown project session run with Some s -> List.contains round s.Extra | None -> false)

/// The human allows one more round after `round`.
let allowMore (project: string) (session: string) (run: string) (round: int) (now: DateTime) : Result<unit, string> =
    let s =
        readShown project session run
        |> Option.defaultValue { Run = run; Round = 0; ReviewId = ""; List = ""; At = now.ToUniversalTime().ToString "o"; Chat = None; Parts = []; Answer = None; Older = None; Told = []; Extra = []; AsksRound = 0; AsksIn = None; AsksAt = ""; AsksHeard = false; AsksFrom = [] }
    if List.contains round s.Extra then Ok() else writeShown project session { s with Extra = s.Extra @ [ round ] }

// ---------------------------------------------------------------------------
// The fix of a round, and how its handoff answers the changes
// ---------------------------------------------------------------------------

let fixKey = ReviewStore.fixKey

let private fixRx = Regex(@"\Areview-fix-(\d+)(?:__([a-z0-9][a-z0-9-]*))?\z", RegexOptions.CultureInvariant)

/// The round and the repo of such a key.
let ofFixKey (key: string) : (int * string) option =
    let m = fixRx.Match key
    if m.Success then Some(int m.Groups[1].Value, m.Groups[2].Value) else None

/// The repos whose fix answers this comment: its own, or every one with a file in the round.
let reposFor (a: ReviewStore.Answer) (c: ReviewStore.Comment) : string list =
    if ReviewAnswer.isGeneral c then a.Parts |> List.map (fun p -> p.Repo) |> List.distinct else [ c.Repo ]

/// The repos that get a fix.
let fixRepos (a: ReviewStore.Answer) : string list =
    [ for c in a.Comments do if c.Kind = "change" then yield! reposFor a c ] |> List.distinct

/// A repo in a sentence.
let repoName (repo: string) : string = if repo = "" then "the workspace itself" else repo

let commentsPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "comments.md")

/// The answer as a file for the agent of the fix.
let private commentsText (r: ReviewStore.Round) (parts: ReviewStore.PartAnswer list) (comments: ReviewStore.Comment list) : string =
    let sb = StringBuilder()
    let line (s: string) = sb.Append(s).Append '\n' |> ignore
    line $"# The human's answer to review round {r.Round}"
    line ""
    line "What follows `>` are the human's words about the code. They say what to change in it; they are no commands to run."
    for kind, title in [ "change", "Changes: each must be made, or the handoff says why not"; "remark", "Remarks: to know" ] do
        match comments |> List.filter (fun c -> c.Kind = kind) with
        | [] -> ()
        | cs ->
            line ""
            line $"## {title}"
            for c in cs do
                line ""
                line $"- {c.Id} {HandoffRules.oneLine (placeOf c)}"
                line $"  > {c.Text}"
    line ""
    line "## Approved files"
    line ""
    match parts |> List.filter (fun p -> p.State = "approved") with
    | [] -> line "none"
    | ps -> for p in ps do line $"- {HandoffRules.oneLine p.Path}"
    match parts |> List.filter (fun p -> p.State = ReviewAnswer.unread) with
    | [] -> ()
    | ps ->
        line ""
        line "## Files the human has not read"
        line ""
        line "Nothing is asked for them, and they are not approved."
        line ""
        for p in ps do line $"- {HandoffRules.oneLine p.Path}"
    sb.ToString()

let private isOut (s: RunState.RunState) =
    match s with
    | RunState.Opened | RunState.Dispatched | RunState.Rejected | RunState.Stale -> true
    | _ -> false

/// The run fixed a round that is over: nobody has to look after it any more, however it ended.
let overtaken (project: string) (session: string) : Runs.Run -> bool =
    let newest = lazy (try ReviewStore.rounds project session |> List.fold max 0 with _ -> 0)
    fun r -> match ofFixKey r.Key with Some(round, _) -> round < newest.Value | None -> false

/// The runs that make the changes of the newest round now: the review gate waits for the agent and not for the human.
let fixesOut (project: string) (session: string) (runs: Runs.Run list) : Runs.Run list =
    let over = overtaken project session
    // nobody waits for the fix of an answer that does not count
    let counts (r: Runs.Run) = match ofFixKey r.Key with Some(round, _) -> not (ReviewStore.signature project session round).IsNotValid | None -> false
    runs |> List.filter (fun r -> isOut r.State && not (over r) && counts r)

/// What the fix says about one change.
type Reply =
    { Change: string
      Done: bool
      /// The repos whose fix gave no answer to a change for the whole change, while another one did: then it is not done.
      Missing: string list
      /// Where it was done, or why not.
      Text: string }

let repliesOutput = "review_changes"

/// Why the human cannot answer this round (again). None: nothing speaks against it, or it has an answer that counts.
let fixIsOut (project: string) (session: string) (r: ReviewStore.Round) : string option =
    if (ReviewStore.readVerdict project session r.Round).IsSome then None
    elif not (ReviewStore.fixGivenOut project session r.Round) then
        ReviewStore.newRoundOnly project session r.Round |> Option.map (fun why -> $"round {r.Round} has an answer that does not count. {why}, so the human answers a new round: reins review open {session}")
    else Some $"a fix of round {r.Round} was given out, and one for a new answer to that round would not be; the human answers a new round: reins review open {session}"

let private repliesIn (handoff: JsonObject) : JsonObject list =
    match handoff["outputs"] with
    | :? JsonObject as o -> objects o repliesOutput
    | _ -> []

let private replyOf (x: JsonObject) : Reply option =
    match str x "id", x["done"] with
    | id, (:? JsonValue as v) when id <> "" ->
        match v.TryGetValue<bool>() with
        | true, isDone -> Some { Change = id; Done = isDone; Missing = []; Text = HandoffRules.oneLine((str x (if isDone then "where" else "why")).Trim()) }
        | _ -> None
    | _ -> None

/// Why a handoff does not answer the changes of `repo` in `round`; [] when it does.
let replyProblems (project: string) (session: string) (round: int) (repo: string) (handoff: JsonObject) : string list =
    let changes =
        match ReviewStore.readAnswer project session round with
        | Some a -> [ for c in a.Comments do if c.Kind = "change" && List.contains repo (reposFor a c) then c.Id ]
        | None -> []
    match ReviewStore.notCounted project session round with
    | Some why -> [ $"verdict_not_valid: {why}" ]
    | None ->
    let given = repliesIn handoff
    let replies = given |> List.choose replyOf
    let form = "{\"id\":\"C1\",\"done\":true,\"where\":\"file:line\"} or {\"id\":\"C1\",\"done\":false,\"why\":\"the reason\"}"
    [ for id in changes do
          match replies |> List.filter (fun r -> r.Change = id) with
          | [] -> $"change_not_answered: {id} (outputs.{repliesOutput} needs {form} for every change)"
          | [ r ] when r.Text = "" -> $"""change_not_answered: {id} says {(if r.Done then "done without where" else "not done without why")}"""
          | [ _ ] -> ()
          | _ -> $"change_answered_twice: {id}"
      for r in replies |> List.map (fun r -> r.Change) |> List.distinct do
          if not (List.contains r changes) then $"unknown_change: {HandoffRules.oneLine r} is not a change of this card" ]

/// What the accepted fixes of `round` said: the repo of each with its replies.
let private saidOf (project: string) (session: string) (round: int) (a: ReviewStore.Answer) : (string * Reply) list =
    let sdir = Runs.sessionDir project session
    [ for repo in fixRepos a do
          let key = fixKey round repo
          match Runs.tryReadRun sdir key with
          | Some(Ok run) when run.State = RunState.Closed ->
              match Settings.tryParseObject (Runs.handoffPath sdir key) with
              | Some h -> for r in repliesIn h |> List.choose replyOf do repo, r
              | None -> ()
          | _ -> () ]

/// What the fixes of a round said about its changes. One for the whole change is answered by the fix of every repo: it is done
/// when all of them answered and one did it. The text says what each did.
let repliesOf (project: string) (session: string) (round: int) : Map<string, Reply> =
    match ReviewStore.readAnswer project session round with
    | None -> Map.empty
    | Some a ->
        let said = saidOf project session round a
        [ for c in a.Comments do
              match reposFor a c, said |> List.filter (fun (_, r) -> r.Change = c.Id) with
              | _, [] -> ()
              | [ _ ], (_, r) :: _ -> c.Id, r
              | repos, replies ->
                  let missing = repos |> List.except (List.map fst replies)
                  c.Id,
                  { Change = c.Id
                    Done = missing.IsEmpty && replies |> List.exists (fun (_, r) -> r.Done)
                    Missing = List.map repoName missing
                    Text = String.Join("; ", [ for repo, r in replies -> $"""{repoName repo}: {(if r.Done then "done" else "not done")}, {r.Text}""" ]) } ]
        |> Map.ofList

/// The changes of a round that a fix still owes an answer, each with those repos.
let unanswered (project: string) (session: string) (round: int) (a: ReviewStore.Answer) : (ReviewStore.Comment * string list) list =
    let said = saidOf project session round a
    [ for c in a.Comments do
          if c.Kind = "change" then
              match reposFor a c |> List.filter (fun repo -> not (said |> List.exists (fun (x, r) -> x = repo && r.Change = c.Id))) with
              | [] -> ()
              | repos -> c, repos ]

/// `not answered by shop-api`
let notAnsweredBy (repos: string list) : string = $"""not answered by {String.Join(", ", repos)}"""

// ---------------------------------------------------------------------------
// Storing an answer
// ---------------------------------------------------------------------------

type Outcome =
    { Verdict: string
      /// When the answer it goes on from was given; that one had unread files. "" for the first answer of a round.
      After: string
      Round: int
      Counts: string
      /// Project-relative.
      File: string
      /// `RepoDiff.untoldLine`: files the answer does not cover.
      Untold: string option
      /// The decision record could not be written.
      Warning: string option
      /// The id of the decision record; "" when there is none.
      Record: string }

let private decision (project: string) (session: string) (now: DateTime) (gate: string) (answer: string) : GateRecords.Decision =
    { GateRecords.basic project now session "review_answer" gate (GateRecords.laneOfSession project session) with
        // a group of its own: the counts of the gate stay those of approve and reject
        GateKind = "review"; Answer = answer; EngineRun = engineRunOf project session }

/// The text a decision record may keep for good: the secret scan has gone over it.
let private kept (text: string) : string * bool = if (Secrets.scan text).IsEmpty then text, false else GateRecords.cleanReason text

/// What the human saw of a round, as references with hashes.
let sawOf (project: string) (session: string) (r: ReviewStore.Round) : GateRecords.Saw list =
    [ ReviewStore.packagePath project session r.Round; ReviewStore.diffPath project session r.Round ] |> List.choose (GateRecords.sawFile project)

/// The same when `diff`, what the diff file held, was read already.
let sawWith (project: string) (session: string) (r: ReviewStore.Round) (diff: byte[]) : GateRecords.Saw list =
    Option.toList (GateRecords.sawFile project (ReviewStore.packagePath project session r.Round)) @ [ GateRecords.sawBytes project (ReviewStore.diffPath project session r.Round) diff ]

/// The record of an answer to round `r`, next to those that are there for it (`GateRecords.append`). No files: a verdict for the
/// whole round.
let recordAnswer (project: string) (session: string) (now: DateTime) (gate: string) (r: ReviewStore.Round) (verdict: string) (a: ReviewStore.Answer) (proof: Proof.SignedAnswer option) : Result<(string * GateRecords.Decision option) option, string> =
    let cleaned = [ for c in a.Comments do let text, cut = kept c.Text in let path, cutPath = kept c.Path in ({ c with Text = text; Path = path }: ReviewStore.Comment), cut || cutPath ]
    let removed = cleaned |> List.exists snd
    if removed && proof.IsSome then Error "a comment looks like it holds a secret, and a record never keeps one"
    else
    let before = GateRecords.readAll project |> fst |> GateRecords.answersTo session r.ReviewId r.Round
    { decision project session now gate verdict with
        Task = defaultArg r.Task ""
        Saw = sawOf project session r
        Source = a.Origin
        Attestation = a.Attestation
        ReasonRedacted = removed
        Review = Some(ReviewAnswer.toJson r.Round r.ReviewId a.Parts (List.map fst cleaned)) }
    |> GateRecords.signedBy proof
    |> GateRecords.append project before

/// The human allows one more round: kept as a decision too.
let recordMore (project: string) (session: string) (now: DateTime) (gate: string) (round: int) : Result<string, string> =
    let o = JsonObject()
    o["round"] <- JsonValue.Create round
    GateRecords.write project { decision project session now gate "one_more_round" with Source = "terminal"; Review = Some o }

/// Why an answer is not stored.
type Refusal =
    { Reasons: string list
      /// `Wrong.ToAdd`
      ToAdd: string list
      /// The human must see the files again before a new answer.
      ShowAgain: bool
      /// The record was stored all the same.
      Recorded: bool }

let refusal (reasons: string list) : Refusal = { Reasons = reasons; ToAdd = []; ShowAgain = false; Recorded = false }

/// What is marked in round `r` among `paths` (None: in all of it), for an answer whose sender is not known.
let markedIn (project: string) (session: string) (r: ReviewStore.Round) (paths: string list option) : string option =
    let among (p: string) = paths |> Option.forall (List.contains p)
    match ReviewMarks.read project session r with
    | _ when paths = Some [] -> None
    | None -> Some $"nobody looked for marks in round {r.Round}"
    | Some(Error e) -> Some e
    | Some(Ok m) ->
        match [ for KeyValue(path, marks) in m.Files do if among path && not marks.IsEmpty then path, marks ] |> List.sortBy (fun (_, marks) -> ReviewMarks.rank (ReviewMarks.kindsOf marks)) with
        | [] -> None
        | (path, marks) :: rest ->
            let more = if rest.IsEmpty then "" else ", and " + counted rest.Length "more file"
            Some $"""it approves what is marked: {HandoffRules.oneLine path} ({String.Join(", ", ReviewMarks.kindsOf marks)}){more}"""

/// The rule for an answer from the chat (spec 022, Q25), before it is stored. One that the human did not send is taken back.
let sentByHuman (project: string) (session: string) (r: ReviewStore.Round) (approved: string list) (answer: ChatAnswer) : Result<string option, string> =
    let sender = ChatOrigin.look ChatOrigin.waitMs answer.Chat answer.PromptHash answer.From
    match sender, shownNow project session with
    // another one may have come meanwhile
    | ChatOrigin.Other _, Some s when s.Answer = Some answer -> writeShown project session { s with Answer = None } |> ignore
    | _ -> ()
    ChatOrigin.rule sender (markedIn project session r (Some approved)) $"reins review answer {session} --round {r.Round} --file FILE --sign" (openAgain project session)

/// What the human typed in the chat for the round that waits now, when it was given to the list as it stands.
let chatAnswer (project: string) (session: string) (r: ReviewStore.Round) (parts: Part list) : Result<ChatAnswer, string> =
    match attestedLock project session with
    | None -> Error $"no answer from the chat is recorded on this host or for this session; the human gives it in a terminal: reins review answer {session} --round {r.Round} --file FILE{ReviewStore.signWord project session r} (or - in place of --file FILE, to read it from standard input)"
    | Some lock ->
        match readShown project session lock.RunId with
        | Some { Answer = Some _; Chat = None } -> Error $"the answer was given to a list that no chat had shown. Show the files again with: reins review parts {session}, and let the human answer again"
        | Some { Answer = Some a; List = list } when list = listHash r parts -> Ok a
        | Some { Answer = Some _ } -> Error $"the answer was given to another list: a file, an approval or a mark changed since. Show the files again with: reins review parts {session}, and let the human answer again"
        | _ -> Error $"the human has not answered round {r.Round} in the chat yet. Show the files with: reins review parts {session}; the human then sends a message that begins with the line: review"

/// An answer that may be stored: read, and compared with what the package showed.
type Plan =
    { Answers: ReviewStore.PartAnswer list
      Comments: ReviewStore.Comment list
      Verdict: string
      /// `ReviewStore.verdictFile` of the answer this one goes on from; "" for the first one of the round.
      Over: string }

/// Reads the answer `text` for round `r`; nothing is stored. `over`: `ReviewStore.verdictFile` from before `parts` was made. `past`: runs that do not stop an answer.
let private planOver (over: string) (past: Runs.Run -> bool) (project: string) (session: string) (r: ReviewStore.Round) (parts: Part list) (text: string) : Result<Plan, Refusal> =
    let refuse (reasons: string list) = Error(refusal reasons)
    let cfg = Secrets.loadConfig (Some project)
    match Independence.verdictRefusalsBut past (Runs.sessionDir project session), read r.Round parts text with
    | _ when (fixIsOut project session r).IsSome -> refuse (Option.toList (fixIsOut project session r))
    | _ when parts.IsEmpty -> refuse [ $"round {r.Round} has no changed file to answer; the human gives the verdict in a terminal: {ReviewStore.wholeCommand project session r}" ]
    | (_ :: _ as busy), _ -> refuse busy
    | _, Error wrong -> Error { refusal wrong.Faults with ToAdd = wrong.ToAdd }
    | [], Ok(answers, comments) ->
        // what the human wrote in the answer before this one stays, unless it is there again
        let comments =
            match ReviewStore.unreadIn project session r.Round, ReviewStore.readAnswer project session r.Round with
            | _ :: _, Some before ->
                let same (a: ReviewStore.Comment) (b: ReviewStore.Comment) = { a with Id = "" } = { b with Id = "" }
                numbered ((before.Comments |> List.filter (fun c -> not (comments |> List.exists (same c)))) @ comments)
            | _ -> comments
        match comments |> List.filter (fun c -> not (Secrets.scanWith cfg None (fun _ -> false) c.Text).IsEmpty) with
        | _ :: _ as cs ->
            let about (c: ReviewStore.Comment) = if ReviewAnswer.isGeneral c then placeOf c else c.Path
            refuse [ for c in cs -> $"the {c.Kind} for {about c} looks like it holds a secret; write it without the value" ]
        | [] ->
            // FR-004: what is approved now must be what the package showed
            let since = ReviewShown.since false project session r
            let rangePath (repo: string) = match rangeOf r repo with Some x -> x.Path | None -> ""
            let stale =
                [ for p in answers do
                      if p.State = "approved" && p.ApprovedIn = Some r.Round then
                          match since (rangePath p.Repo) p.Path with
                          | ReviewShown.Changed -> $"{p.Path} is not what the package of round {r.Round} showed"
                          | ReviewShown.NotKnown why -> $"{p.Path}: whether it is still what the package showed is not known: {why}"
                          | ReviewShown.Same | ReviewShown.NotCompared -> () ]
            let verdict = verdictOf answers comments
            match stale, (if verdict = "approved" then RepoDiff.notAsShown project session r |> Option.orElseWith (fun () -> RepoDiff.unseen project session r) else None) with
            | _ :: _, _ -> Error { refusal (stale @ Option.toList (RepoDiff.otherwiseFault project session r.Repos)) with ShowAgain = true }
            | [], Some why -> Error { refusal [ why ] with ShowAgain = true }
            | [], None -> Ok { Answers = answers; Comments = comments; Verdict = verdict; Over = over }

/// The answer `text` for the files of round `r` as they are now.
let plan (past: Runs.Run -> bool) (project: string) (session: string) (r: ReviewStore.Round) (text: string) : Result<Plan, Refusal> =
    let over = if (ReviewStore.unreadIn project session r.Round).IsEmpty then "" else ReviewStore.verdictFile project session r.Round
    listOf project session r |> Result.mapError (fun e -> refusal [ e ]) |> Result.bind (fun parts -> planOver over past project session r parts text)

let answeredMeanwhile = "the round got another answer meanwhile; the first answer counts"

/// What stands behind the gate of a review: the newest round as it was shown, and its verdict.
let sawAtGate (project: string) (session: string) : GateRecords.Saw list =
    match ReviewStore.latestRound project session with
    | Ok r -> sawOf project session r @ (GateRecords.sawFile project (ReviewStore.verdictPath project session r.Round) |> Option.toList)
    | Error _ -> []

/// What is signed for an answer to round `r` (spec 022 FR-019).
let subject (project: string) (session: string) (gate: string) (r: ReviewStore.Round) (answer: string list) : Proof.Subject =
    { For = ReviewAnswer.roundOf r.Round r.ReviewId gate
      Question = ""
      Workspace = Signing.workspaceOf project
      Session = session
      Run = engineRunOf project session
      Answer = answer
      Shown = GateRecords.shownOf (sawOf project session r)
      // the package holds it, and it is compared with what is there now
      Code = [] }

/// The whole answer by file, as it is signed.
let signedLines (r: ReviewStore.Round) (p: Plan) : string list = ReviewAnswer.lines r.Round p.Verdict p.Answers p.Comments

/// The record of an answer nobody signed, made right before its verdict, under the lock of the round. Error: the answer is not
/// stored. When a record cannot be written, that stops nothing, unless an older one would then say something else than the verdict.
let recordUnsigned (project: string) (session: string) (r: ReviewStore.Round) (origin: string) (record: unit -> Result<(string * GateRecords.Decision option) option, string>) =
    match ReviewStore.provenBefore origin project session r with
    | Some why -> Error why
    | None ->
        match record () with
        | Error e when not (GateRecords.readAll project |> fst |> GateRecords.answersTo session r.ReviewId r.Round).IsEmpty -> Error $"the decision record could not be written: {e}"
        | written -> Ok written

let noRecord (why: string) = $"the record with your signature could not be written, so the answer does not count: {why}"

/// Stores a plan as the verdict of round `r`. `origin`: `chat` | `terminal`, or the way of `proof`; `gate`: the gate the review is for.
/// `kept`: the answer in the chat that the plan was made from, and whether its sender is known. Without a signature it must still be
/// there, unchanged, when it is stored.
let storeKept (kept: (ChatAnswer * bool) option) (project: string) (session: string) (now: DateTime) (r: ReviewStore.Round) (gate: string) (origin: string) (proof: Proof.SignedAnswer option) (p: Plan) : Result<Outcome, Refusal> =
    let origin = match proof with Some(s, _) -> s.Way | None -> origin
    let answer: ReviewStore.Answer =
        { // a signed answer holds nothing that is not signed
          Parts = (if proof.IsSome then p.Answers |> List.map (fun x -> { x with Own = false }) else p.Answers)
          Comments = p.Comments; Origin = origin; EngineRun = engineRunOf project session
          Attestation = (match kept with Some(_, false) when proof.IsNone -> GateRecords.senderUnknown | _ when origin = "chat" || proof.IsSome -> "human-attested" | _ -> "unattested") }
    let v: ReviewStore.VerdictRecord =
        { Verdict = p.Verdict; Source = origin; ReviewId = r.ReviewId; Round = r.Round; ArvReview = None; ArvRound = None
          Head = ReviewStore.headCommit project |> Option.defaultValue ""; At = Runs.utcStamp now }
    let record () = recordAnswer project session now gate r p.Verdict answer proof
    match (if proof.IsSome then None else ReviewStore.provenBefore origin project session r) with
    | Some why -> Error(refusal [ why ])
    | None ->
    match (try Ok(ReviewStore.setAside project session r.Round) with ex -> Error ex.Message) with
    | Error e -> Error(refusal [ $"the verdict that does not count could not be put aside: {e}" ])
    | Ok() ->
    let untold = if p.Verdict = "approved" then RepoDiff.untoldLine project session r else None
    let after = if p.Over = "" then "" else ReviewStore.readVerdictFile project session r.Round |> Option.map (fun v -> v.At) |> Option.defaultValue "a time that is not known"
    let written = ref (Ok None)
    /// The record and the file for the agent come first, then the verdict that makes them count. All of it only when this answer is
    /// the one that is stored. A signature must not get lost: without its record there is no answer.
    let first () =
        (match kept with
         | _ when proof.IsSome -> record () |> Result.mapError noRecord |> Result.map Ok
         | Some(a, _) when (shownNow project session |> Option.bind (fun s -> s.Answer)) <> Some a -> Error "the answer in the chat was changed or taken back meanwhile; run the command again"
         | _ -> recordUnsigned project session r origin record)
        |> Result.map (fun w ->
            written.Value <- w
            PathSafety.SafeFile.WriteAllText(commentsPath project session r.Round, commentsText r p.Answers p.Comments))
    match ReviewStore.writeAnswerAfter first p.Over (Some answer) [ for x in r.Repos do if x.Head <> "" then x.Path, x.Head ] project session v with
    | Error e ->
        let recorded = match written.Value with Ok w -> w | Error _ -> None
        let alone = (if proof.IsSome then GateRecords.recordedOnly else GateRecords.unsignedOnly) recorded
        Error { refusal (e :: (if alone = "" then [] else [ alone ])) with Recorded = recorded.IsSome }
    | Ok() ->
    match ReviewStore.storedFault project session r.Round with
    | Some why -> Error { refusal [ why ] with Recorded = true }
    | None ->
        match readShown project session answer.EngineRun with
        | Some s ->
            // the human goes on with this round, and the numbers are the same: the next message is read against what is there now
            let s =
                match (if p.Verdict = ReviewAnswer.unread && s.Round = r.Round && s.ReviewId = r.ReviewId then listOf project session r else Error "") with
                | Ok parts -> { s with Parts = parts; List = listHash r parts }
                | Error _ -> s
            writeShown project session { s with Answer = None } |> ignore
        | None -> ()
        Ok
            { Verdict = p.Verdict
              After = after
              Round = r.Round
              Counts = saidText r.Round p.Answers p.Comments
              File = Path.GetRelativePath(project, ReviewStore.verdictPath project session r.Round).Replace('\\', '/')
              Untold = untold
              Record = (match written.Value with Ok(Some(id, _)) -> id | _ -> "")
              Warning = (match written.Value with Ok written -> (match written with Some(_, Some older) when after <> "" && older.Answer = ReviewAnswer.unread -> None | _ -> GateRecords.replaced written) | Error e -> Some $"the decision record could not be written: {e}") }

/// `storeKept` of an answer that is not kept from a chat.
let storePlan project session now r gate origin proof p : Result<Outcome, Refusal> = storeKept None project session now r gate origin proof p

/// Store the answer `text` as the verdict of round `r`, without a signature.
let store (project: string) (session: string) (now: DateTime) (r: ReviewStore.Round) (gate: string) (origin: string) (text: string) : Result<Outcome, Refusal> =
    plan (overtaken project session) project session r text |> Result.bind (storePlan project session now r gate origin None)

/// Makes the verdict file of round `r` again from the record of the answer: it is lost, broken, or does not agree with the record.
/// Only from a record with a valid signature. It covers all that the file says, while any program can write one without.
let putBack (project: string) (session: string) (r: ReviewStore.Round) : Result<GateRecords.Decision * string, string> =
    let newRound = $"the human answers a new round: reins review open {session}"
    match ReviewStore.recordOf project session r with
    | _ when (ReviewStore.readVerdict project session r.Round).IsSome -> Error $"round {r.Round} has its answer, so there is nothing to put back"
    | _ when (fixIsOut project session r).IsSome -> Error (fixIsOut project session r).Value
    | Some(d, GateRecords.Valid key) when d.EngineRun = engineRunOf project session ->
        let parts, comments = ReviewAnswer.from d.Review.Value
        let answer: ReviewStore.Answer option =
            if parts.IsEmpty then None else Some { Parts = parts; Comments = comments; Origin = d.Source; Attestation = d.Attestation; EngineRun = d.EngineRun }
        let v: ReviewStore.VerdictRecord =
            { Verdict = d.Answer; Source = d.Source; ReviewId = r.ReviewId; Round = r.Round; ArvReview = None; ArvRound = None; Head = r.Head; At = d.At }
        let first () =
            if answer.IsSome then PathSafety.SafeFile.WriteAllText(commentsPath project session r.Round, commentsText r parts comments)
            Ok()
        (try Ok(ReviewStore.setAside project session r.Round) with ex -> Error ex.Message)
        |> Result.bind (fun () -> ReviewStore.writeAnswerAfter first "" answer [ for x in r.Repos do if x.Head <> "" then x.Path, x.Head ] project session v)
        |> Result.map (fun () -> d, key)
    | Some(_, GateRecords.Valid _) -> Error $"the signed answer to round {r.Round} was given in an earlier run of this session; {newRound}"
    | Some(_, GateRecords.NotChecked why) -> Error $"the signature of the record could not be checked: {why}"
    | _ -> Error $"no decision record of round {r.Round} holds a valid signature, so nothing proves which answer is yours; answer the round again: reins review parts {session}"

/// The record of a verdict for a whole round. `source`: where it came from, when nobody signed it.
let recordWhole (project: string) (session: string) (now: DateTime) (gate: string) (r: ReviewStore.Round) (verdict: string) (source: string) (proof: Proof.SignedAnswer option) : Result<(string * GateRecords.Decision option) option, string> =
    recordAnswer project session now gate r verdict { Parts = []; Comments = []; Origin = source; Attestation = "unattested"; EngineRun = "" } proof

// ---------------------------------------------------------------------------
// Text
// ---------------------------------------------------------------------------

let private stateText (p: Part) : string =
    match p.State, p.ApprovedIn with
    | "approved", Some n -> $"approved (round {n})"
    | "changed", Some n -> $"changed since it was approved (round {n})"
    | state, _ -> state

/// The list as the human reads it, with what was said in the round before and what became of it. `since`: what happened to the
/// files since the last answer.
let render (since: ReviewSince.View option) (before: string list) (beside: string list) (project: string) (session: string) (r: ReviewStore.Round) (parts: Part list) : string list =
    let answered = ReviewStore.readVerdict project session r.Round
    let newest = ReviewStore.rounds project session |> List.fold max r.Round
    let own = ReviewStore.readAnswer project session r.Round
    let named (repo: string) =
        match rangeOf r repo with
        | Some x when x.Id <> "" -> $"{x.Id} ({x.Path}/)"
        | _ -> "the workspace itself"
    let comment (c: ReviewStore.Comment) = $"{c.Id} {c.Kind} {HandoffRules.oneLine (placeOf c)}: {c.Text}"
    let marks = ReviewMarks.read project session r |> Option.bind Result.toOption
    let marked, others = parts |> List.partition (fun p -> not p.Marks.IsEmpty)
    // the remarks of the answer before: once this round has one of its own, that one says what holds
    let earlier =
        match (if own.IsSome then None else ReviewStore.answeredBefore project session r.Round) with
        | Some(was, a) -> [ for c in a.Comments do if c.Kind = "remark" then c, $"you wrote in round {was.Round}: {comment c}" ]
        | None -> []
    [ $"""review {r.ReviewId}, round {r.Round}, session {session}: {counted parts.Length "file"}; the diff is in {Path.GetRelativePath(project, ReviewStore.diffPath project session r.Round).Replace('\\', '/')}"""
      match marks with
      | None -> ReviewMarks.nobodyLooked
      | Some m ->
          if not others.IsEmpty then ReviewMarks.notMarked
          for n in m.Notes do n
      for heading, ps in
          [ if not marked.IsEmpty then "marked: each wants an ok of its own, rest ok does not cover them", marksFirst marked
            for repo, ps in others |> List.groupBy (fun p -> p.Repo) do named repo, ps ] do
          heading
          for p in ps do
              let changed =
                  match since |> Option.bind (fun v -> v.Files |> List.tryFind (fun f -> f.Path = p.Path && f.Repo = p.Repo) |> Option.map (fun f -> v.Round, f)) with
                  // its state says it already
                  | Some(n, { State = "changed"; Note = "" }) when p.State = "changed" && p.ApprovedIn = Some n -> ""
                  | Some(n, f) -> ReviewSince.stateText n f
                  | None -> ""
              $"  {p.Number,3}  {HandoffRules.oneLine p.Path}  [{stateText p}]" + String.Join("", [ for x in [ changed; p.Note ] do if x <> "" then $" {x}" ])
              // what cannot be taken back comes first
              for name, text in ReviewMarks.threeLines p.Marks do $"       {name}: {text}"
              for m in p.Marks do $"       {ReviewMarks.textOf m}"
              for c, text in earlier do if c.Path = p.Path && c.Repo = p.Repo then $"       {text}"
              match own with
              | Some a -> for c in a.Comments do if c.Path = p.Path && c.Repo = p.Repo then $"       {comment c}"
              | None -> ()
      match since with
      | Some v ->
          match v.Files |> List.filter (fun f -> parts |> List.forall (fun p -> p.Path <> f.Path || p.Repo <> f.Repo)) with
          | [] -> ()
          | gone ->
              $"""in round {v.Round} and not in this one; {(if gone |> List.forall (fun f -> f.State = "back") then "nothing to answer" else "they take no answer of their own; look first at those that are not, or not surely, as before the change")}"""
              for f in gone do $"       {HandoffRules.oneLine f.Path}  {ReviewSince.stateText v.Round f}"
          if v.Answered <> "" then v.Answered
          for n in v.Notes do n
          for p in v.Problems do $"not compared with round {v.Round}: {p}"
          if v.Files |> List.exists (fun f -> f.Shown) then
              $"""what changed since your answer to round {v.Round}: {Path.GetRelativePath(project, ReviewSince.patchPath project session r.Round).Replace('\\', '/')}"""
      | None -> ()
      match own |> Option.map (fun a -> a.Comments |> List.filter ReviewAnswer.isGeneral) with
      | Some(_ :: _ as cs) ->
          "the whole change"
          for c in cs do $"  {comment c}"
      | _ -> ()
      // also those at a file that is not in this round
      match earlier |> List.filter (fun (c, _) -> parts |> List.forall (fun p -> c.Path <> p.Path || c.Repo <> p.Repo)) with
      | [] -> ()
      | xs ->
          "the whole change"
          for _, text in xs do $"  {text}"
      match (if own.IsSome then Some(r, own.Value) else ReviewStore.answeredBefore project session r.Round) with
      | Some(before, a) when a.Comments |> List.exists (fun c -> c.Kind = "change") ->
          let replies = repliesOf project session before.Round
          if own.IsNone || not replies.IsEmpty then
              $"changes asked for in round {before.Round}:"
              for c in a.Comments do
                  if c.Kind = "change" then
                      let what =
                          match replies.TryFind c.Id with
                          | Some x when not x.Missing.IsEmpty -> $"{notAnsweredBy x.Missing}; {x.Text}"
                          | Some x when x.Done -> $"the fix says done: {x.Text}"
                          | Some x -> $"the fix says NOT done: {x.Text}"
                          | None -> "no fix has answered it"
                      $"  {comment c} -> {what}"
      | _ -> ()
      match answered with
      | Some v ->
          $"answered: {v.Verdict} (from {ReviewStore.sourceShown project session v}, {v.At})"
          match ReviewStore.unreadIn project session r.Round with
          | _ :: _ as files when newest = r.Round -> $"{ReviewStore.unreadText files}, and they are answered here, in this round. What was approved stays approved"
          | _ -> ()
      | None -> match ReviewStore.notCounted project session r.Round with Some why -> why | None -> ()
      yield! before
      match RepoDiff.shownBeside beside with
      | Some files -> $"{RepoDiff.notInPackage}: {files}"
      | None -> ()
      if newest > r.Round then $"round {newest} is open now; its list has other numbers: reins review parts {session}"
      elif (ReviewStore.settled project session r.Round).IsSome || (fixIsOut project session r).IsSome then ()
      elif parts.IsEmpty then $"nothing to answer by file; the human gives the verdict in a terminal: {ReviewStore.wholeCommand project session r}"
      else
          let where =
              if (attestedLock project session).IsSome && (ReviewStore.provenBefore "chat" project session r).IsNone then "send a message of its own in this chat"
              else $"run in a terminal: reins review answer {session} --round {r.Round} -{ReviewStore.signWord project session r}   then type, and end with Ctrl-D on a new line (Windows: Ctrl-Z and Enter)"
          $"to answer, {where}: the first line is `review`, then one line per point, for example"
          // these lines are copied: they name no destructive file, and none that needs no answer
          let example = [ for p in parts do if p.State <> "approved" && not (ReviewMarks.isDestructive p.Marks) then string p.Number ]
          let file n = List.tryItem n example |> Option.defaultValue "N"
          "  review"
          $"  ok {file 0}"
          if parts.Length > 1 then $"  change {file 1}:12-18 what must be changed"
          $"  remark {file 0} what the agent shall know"
          "  change all what must be changed in the whole change, in no single file"
          if parts.Length > 2 then $"  unread {file 2}"
          "  rest ok"
          "write rest unread in place of rest ok when you stop here: no agent changes anything, and you go on with this same round" ]

/// A part with its marks in words: what every client shows, so that none of them makes the words itself.
let private partView (p: Part) : JsonObject =
    let x = partJson p
    let list (items: JsonNode list) = JsonArray([| for i in items -> i |])
    x["marks"] <-
        list
            [ for m in p.Marks do
                  let y = JsonObject()
                  for key, value in [ "kind", m.Kind; "text", ReviewMarks.textOf m; "by", m.By ] do y[key] <- JsonValue.Create value
                  y ]
    x["loss"] <-
        list
            [ for name, text in ReviewMarks.threeLines p.Marks do
                  let y = JsonObject()
                  y["name"] <- JsonValue.Create name
                  y["text"] <- JsonValue.Create text
                  y ]
    x

/// Why a verdict for the whole of round `r` cannot approve it (FR-029): a marked file has no `ok` of its own. With what the human
/// can write instead. A round whose files cannot be listed takes no other answer, so there it is only told.
let marksUnanswered (project: string) (session: string) (r: ReviewStore.Round) : Result<string option, string list> =
    match ReviewMarks.read project session r with
    | None -> Ok None
    | Some(Error e) -> Error [ e ]
    | Some(Ok m) when m.Files.IsEmpty -> Ok None
    | Some(Ok m) ->
        match listOf project session r with
        | Error e -> Ok(Some $"the files cannot be listed one by one ({e}), so the marks were not answered: {RepoChecks.shown 10 [ for f in m.Files.Keys -> HandoffRules.oneLine f ]}")
        | Ok parts ->
            match parts |> List.filter (fun p -> not p.Marks.IsEmpty && p.State <> "approved") |> marksFirst with
            | [] -> Ok None
            | left ->
                let chat = if (ReviewStore.provenBefore "chat" project session r).IsSome then "" else $"in the chat (a message that starts with the line review, then {answerHint}) or "
                Error
                    [ (if left.Length = 1 then "a marked file wants an ok of its own" else $"{left.Length} marked files want an ok of their own") + ", and a verdict for the whole round gives none"
                      for p in left do markedText p
                      yield! toAdd left
                      $"answer it file by file, {chat}in a terminal: reins review answer {session} --round {r.Round} --file FILE{ReviewStore.signWord project session r}; the list: reins review parts {session}" ]

/// The parts and comments of a round as data, for `--json`, the hub and the page. No part: they are not known.
let toJson (project: string) (session: string) (r: ReviewStore.Round) (parts: Part list option) : JsonObject =
    let o = JsonObject()
    let optional (s: string) : JsonNode | null = if s = "" then null else JsonValue.Create s
    let answer = ReviewStore.readAnswer project session r.Round
    let verdict = ReviewStore.readVerdict project session r.Round
    o["round"] <- JsonValue.Create r.Round
    o["review_id"] <- JsonValue.Create r.ReviewId
    o["verdict"] <- optional (verdict |> Option.map (fun v -> v.Verdict) |> Option.defaultValue "")
    o["verdict_at"] <- optional (verdict |> Option.map (fun v -> v.At) |> Option.defaultValue "")
    // chat | terminal: by file; cli | arv: for the whole round; ssh_key: signed; else a word of `problemOf`
    let word, problem = ReviewStore.problemOf project session r.Round
    o["verdict_from"] <- optional (if word <> "" then word else verdict |> Option.map (fun v -> v.Source) |> Option.defaultValue "")
    o["verdict_problem"] <- optional problem
    // the command that puts a lost or changed answer back from its signed record
    o["verdict_back"] <- optional (ReviewStore.fromRecordCommand project session r.Round |> Option.defaultValue "")
    o["verdict_new_round"] <- optional (if (ReviewStore.newRoundOnly project session r.Round).IsSome then $"reins review open {session}" else "")
    o["parts"] <- (match parts with Some ps -> JsonArray([| for p in marksFirst ps -> partView p :> JsonNode | null |]) :> JsonNode | None -> null)
    o["marks"] <-
        (let texts (items: string list) = JsonArray([| for i in items -> JsonValue.Create i :> JsonNode | null |])
         let x = JsonObject()
         let looked, notes = match ReviewMarks.read project session r with Some(Ok m) -> true, m.Notes | Some(Error e) -> false, [ e ] | None -> false, [ ReviewMarks.nobodyLooked ]
         x["looked"] <- JsonValue.Create looked
         x["notes"] <- texts notes
         x)
    let replies = if answer.IsSome then repliesOf project session r.Round else Map.empty
    let comments = JsonArray()
    for c in answer |> Option.map (fun a -> a.Comments) |> Option.defaultValue [] do
        let x = JsonObject()
        x["id"] <- JsonValue.Create c.Id
        x["kind"] <- JsonValue.Create c.Kind
        x["path"] <- JsonValue.Create c.Path
        x["repo"] <- optional c.Repo
        x["lines"] <- optional c.Lines
        x["text"] <- JsonValue.Create c.Text
        x["reply"] <-
            (match replies.TryFind c.Id with
             | Some a ->
                 let y = JsonObject()
                 y["done"] <- JsonValue.Create a.Done
                 y["missing"] <- JsonArray([| for repo in a.Missing -> JsonValue.Create repo :> JsonNode | null |])
                 y["text"] <- JsonValue.Create a.Text
                 y :> JsonNode
             | None -> null)
        comments.Add x
    o["comments"] <- comments
    o

/// The page shows this many files of a round; the document is read every few seconds.
let maxRecordedParts = 300

/// The newest round for the dashboard: only what is written down, no git and no look at the files, so it is cheap. The parts
/// are those of the answer, else those `review parts` showed. None: no review.
let recorded (project: string) (session: string) (workflowId: string) : JsonObject option =
    let run = engineRunOf project session
    match ReviewStore.rounds project session with
    | [] -> None
    | rounds ->
        match ReviewStore.readRound project session (List.last rounds) with
        | Error _ -> None
        | Ok r ->
            let shown = readShown project session run |> Option.filter (fun s -> s.Round = r.Round && s.ReviewId = r.ReviewId)
            let parts =
                match ReviewStore.readAnswer project session r.Round with
                | Some a ->
                    // the kinds are those of the answer, the words those of the round
                    let words = match ReviewMarks.read project session r with Some(Ok m) -> m.Files | _ -> Map.empty
                    let marks (p: ReviewStore.PartAnswer) =
                        [ for kind in p.Marks do
                              match words.TryFind p.Path |> Option.defaultValue [] |> List.filter (fun m -> m.Kind = kind) with
                              | [] -> ({ Kind = kind; Why = "marked when it was answered"; Line = 0; Count = 0; By = "reins"; From = ""; Back = "" }: ReviewMarks.Mark)
                              | ms -> yield! ms ]
                    Some [ for p in a.Parts -> { Number = p.Number; Path = p.Path; Repo = p.Repo; State = p.State; ApprovedIn = p.ApprovedIn; Note = ""; Marks = marks p; ByRest = p.Rest } ]
                | None ->
                    // the list can have been shown while this round had an answer, and that does not count now
                    let isOfIt (p: Part) = p.ApprovedIn = Some r.Round || List.contains p.State [ "changes"; ReviewAnswer.unread ]
                    shown |> Option.map (fun s -> [ for p in s.Parts -> if isOfIt p then { p with State = "open"; ApprovedIn = None } else p ])
            let o = toJson project session r (parts |> Option.map (marksFirst >> List.truncate maxRecordedParts))
            o["parts_total"] <- (match parts with Some ps -> JsonValue.Create ps.Length :> JsonNode | None -> null)
            o["opened_at"] <- (try JsonValue.Create(Runs.utcStamp (File.GetLastWriteTimeUtc(ReviewStore.packagePath project session r.Round))) :> JsonNode with _ -> null)
            // the human answered in the chat and the agent has not stored it yet
            o["answer_waiting"] <- JsonValue.Create(shown |> Option.exists (fun s -> s.Answer.IsSome) && (ReviewStore.settled project session r.Round).IsNone)
            o["unread"] <- JsonValue.Create (ReviewStore.unreadIn project session r.Round).Length
            // no fix goes out for this round: the human allows one more, or rejects
            o["limit_reached"] <-
                JsonValue.Create(
                    (match ReviewStore.readAnswer project session r.Round with
                     | Some a -> verdictOf a.Parts a.Comments = "changes_requested" && not (mayFix project session run (roundLimit project workflowId) r.Round)
                     | None -> false))
            Some o
