module Agentic.Tool.Signing

// Spec 022, "The signed answer": the human signs an answer in a terminal with an SSH key. The text is shown first, the
// signature is checked before the caller stores anything, and the caller keeps it with the record.

open System
open System.IO

type Terminal =
    { /// A person can read and type here.
      IsThere: unit -> bool
      Say: string -> unit
      Ask: string -> string }

type At =
    { Programs: SshKeys.Programs
      Terminal: Terminal
      Now: unit -> DateTime }

let real () : At =
    { Programs = SshKeys.real ()
      Terminal =
        { IsThere = (fun () -> not Console.IsInputRedirected && not Console.IsOutputRedirected)
          Say = (fun s -> Console.Out.WriteLine s; Console.Out.Flush())
          Ask =
            (fun question ->
                Console.Out.Write(question + " ")
                Console.Out.Flush()
                Console.In.ReadLine() |> Option.ofObj |> Option.defaultValue "") }
      Now = (fun () -> DateTime.UtcNow) }

let noTerminal = "this is the human's, in a terminal of their own: it asks for the passphrase or the fingerprint"

/// How long the human has for one signature, and how often a key with a passphrase is asked in that time.
let life = TimeSpan.FromMinutes 10.0

let private attempts = 3

/// What is signed goes into a record that is kept, so nothing may have to be cut out of it afterwards.
let secretIn (text: string) : string option =
    match Secrets.scan text with
    | [] -> None
    | hits -> Some $"what would be signed looks like it holds a secret ({Secrets.describeHits hits}), and a record never keeps one; write the answer without the value"

type private Failure =
    /// The key made no signature; another one may. `passphrase`: it was asked for each time, so the human may have forgotten it.
    | DidNotSign of why: string * passphrase: bool
    | Refused of string

/// One signature with this key. `still` gives the answer again after the human signed: it must be the same.
let private signWith (at: At) (key: Keys.Key) (ssh: Keys.SshKey) (subject: Proof.Subject) (still: unit -> Result<Proof.Subject, string>) : Result<Proof.Signed, Failure> =
    let numbers = Proof.Numbers()
    let issued = numbers.Issue(at.Now(), life, (fun n -> Proof.signedText n subject))
    match secretIn issued.Text with
    | Some why -> Error(Refused why)
    | None ->
        at.Terminal.Say ""
        at.Terminal.Say(issued.Text.TrimEnd '\n')
        at.Terminal.Say ""
        at.Terminal.Say $"This text is signed with the key {key.Name} ({Keys.fingerprint key.Kind})."
        // a mistyped passphrase does not cost the answer; the key with Touch ID is asked once: with the lid closed it cannot answer
        let rec sign (attempt: int) =
            match SshKeys.sign at.Programs ssh issued.Text with
            | Error e when attempt < attempts && ssh.Enclave.IsNone && (SshKeys.problem at.Programs ssh).IsNone ->
                at.Terminal.Say $"{key.Name} did not sign: {e}. Try again ({attempt + 1} of {attempts}), or Ctrl+C to stop."
                sign (attempt + 1)
            | r -> r
        match sign 1 with
        | Error e -> Error(DidNotSign(e, ssh.Enclave.IsNone && (SshKeys.problem at.Programs ssh).IsNone))
        | Ok signature ->
            match still () with
            | Error e -> Error(Refused e)
            | Ok now ->
                numbers.Spend(issued.Number, at.Now(), (fun n -> Proof.signedText n now))
                |> Result.bind (fun i -> Proof.checkSsh (SshKeys.verify at.Programs) ssh.Public i.Text signature)
                |> Result.mapError (function
                    | Proof.AnswerChanged ->
                        let changed = Proof.changedLines issued.Text (Proof.signedText issued.Number now)
                        Refused("what the answer is given to changed while you were signing, so the signature is for something else:\n  " + String.Join("\n  ", changed))
                    | why -> Refused(Proof.textOf why))
                |> Result.map (fun () -> { Way = "ssh_key"; Key = key.Name; PublicKey = Proof.sshLine ssh.Public; Text = issued.Text; Signature = signature.Replace("\r\n", "\n") })

let private noKey = "there is no SSH key that signs answers; add one in a terminal: reins key add ssh FILE.pub, or on a Mac reins key add ssh --touch-id"

/// The SSH keys to try, in this order: the one that is named, else all that can sign now.
let candidates (at: At) (store: Keys.Store) (name: string option) : Result<(Keys.Key * Keys.SshKey) list, string> =
    let ssh = [ for k in store.Keys do match k.Kind with Keys.Ssh s -> k, s | Keys.Passkey _ -> () ]
    match name with
    | Some n ->
        match store.Keys |> List.tryFind (fun k -> k.Name = n) with
        | Some { Kind = Keys.Passkey _ } -> Error $"{n} is a passkey, and a terminal cannot use one; name an SSH key"
        | Some({ Kind = Keys.Ssh s } as k) -> (match SshKeys.problem at.Programs s with None -> Ok [ k, s ] | Some why -> Error $"{n}: {why}")
        | None -> Error $"there is no key {Proof.visible n}; reins key list shows them"
    | None when ssh.IsEmpty -> Error noKey
    | None ->
        let checked' = ssh |> List.map (fun (k, s) -> k, s, SshKeys.problem at.Programs s)
        match [ for k, s, why in checked' do if why.IsNone then k, s ] with
        | [] -> Error("no SSH key can sign now: " + String.Join("; ", [ for k, _, why in checked' -> $"{k.Name}: {why.Value}" ]))
        | able -> Ok able

let private forgot (names: string list) : string = $"""If you forgot the {(if names.Length = 1 then "passphrase" else "passphrases")} of {String.Join(" and ", names)}: """

/// What to do when nobody knows the passphrases of the keys `forgotten` any more. `tried`: all keys that did not sign now.
/// `byPasskey`: how a passkey signs the same.
let whenForgotten (at: At) (store: Keys.Store) (byPasskey: string -> string) (tried: string list) (forgotten: string list) : string =
    let problem (k: Keys.Key) = match k.Kind with Keys.Ssh s -> SshKeys.problem at.Programs s | Keys.Passkey _ -> None
    let how (k: Keys.Key) = match k.Kind with Keys.Passkey _ -> byPasskey k.Name | Keys.Ssh _ -> $"--key {k.Name}"
    let reset =
        "reins key reset takes all keys off the list, after you typed the name of this computer; then add a new one with reins key add; what you signed before stays valid"
    let inEnclave =
        String.Join("", [ for k in store.Keys do match k.Kind with Keys.Ssh { Enclave = Some hash } -> $". {k.Name} then stays in the Secure Enclave of this Mac; delete it with sc_auth delete-ctk-identity -h {hash}" | _ -> () ])
    // a key that was tried and is not forgotten can still sign: no finger, or the human said no
    let others = [ for k in store.Keys do if not (List.contains k.Name forgotten) then k, problem k, List.contains k.Name tried ]
    let able, notNow = others |> List.partition (fun (_, why, _) -> why.IsNone)
    forgot forgotten
    + match able |> List.tryFind (fun (_, _, wasTried) -> not wasTried), able, notNow with
      | Some(k, _, _), _, _ -> $"sign with another key, {how k}"
      | None, (k, _, _) :: _, _ -> $"{k.Name} did not sign just now; try it again with {how k}"
      | None, [], (k, why, _) :: _ -> $"sign with another key, {how k} (it cannot sign now: {why.Value}). If {k.Name} is lost too, {reset}{inEnclave}"
      | None, [], [] -> $"nobody can read it back, and no other key is in the list. {reset}{inEnclave}"

/// With several keys the next one is asked when one did not sign: with the lid closed a Mac has no Touch ID. `help`: what is
/// said at the end when a passphrase may be forgotten, from the names of the keys that were tried and of those it is about.
let tryKeys (at: At) (help: string list -> string list -> string) (keys: (Keys.Key * Keys.SshKey) list) (subject: Proof.Subject) (still: unit -> Result<Proof.Subject, string>) : Result<Proof.Signed, string> =
    let rec go (keys: (Keys.Key * Keys.SshKey) list) (tried: string list) (forgotten: string list) =
        match keys with
        | [] -> Error noKey
        | (k, s) :: rest ->
            match signWith at k s subject still with
            | Ok signed -> Ok signed
            | Error(Refused e) -> Error e
            | Error(DidNotSign(e, passphrase)) ->
                let tried, forgotten = tried @ [ k.Name ], (if passphrase then forgotten @ [ k.Name ] else forgotten)
                if not rest.IsEmpty then
                    at.Terminal.Say $"{k.Name} did not sign: {e}. Next key: {(fst rest.Head).Name} (Ctrl+C to stop)."
                    go rest tried forgotten
                elif forgotten.IsEmpty then Error e
                else Error $"{e}. {help tried forgotten}"
    go keys [] []

/// One signature with a key that is not in the list yet.
let withKey (at: At) (key: Keys.Key) (ssh: Keys.SshKey) (subject: Proof.Subject) : Result<Proof.Signed, string> =
    tryKeys at (fun _ names -> forgot names + "it is not in the list yet, so make another key: ssh-keygen -t ed25519 -f FILE, then reins key add ssh FILE.pub") [ key, ssh ] subject (fun () -> Ok subject)

/// The human's answer, signed. Nothing is stored here.
let answer (at: At) (name: string option) (subject: Proof.Subject) (still: unit -> Result<Proof.Subject, string>) : Result<Proof.SignedAnswer, string> =
    if not (at.Terminal.IsThere()) then Error noTerminal
    else
        Keys.read ()
        |> Result.bind (fun store ->
            candidates at store name
            |> Result.bind (fun keys -> tryKeys at (whenForgotten at store (fun n -> $"the passkey {n}: it signs on the dashboard, reins dashboard --serve")) keys subject still))
        |> Result.map (fun signed -> signed, subject.Shown)

/// The workspace in a signed text: its folder, and the id that tells two folders of one name apart.
let workspaceOf (project: string) : string = $"{Path.GetFileName(Path.TrimEndingDirectorySeparator project)} ({Workspace.currentId project})"
