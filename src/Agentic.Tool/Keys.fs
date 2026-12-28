module Agentic.Tool.Keys

// Spec 022, FR-022 to FR-024: the keys of the human, `runs/keys.json` of the per-user state. It is a file of this machine and
// not of a project, and the hooks close `runs/` to agents at all times. What happened to the keys stays in it too: a new key
// that the human did not add is the one thing a signature cannot show.

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

type SshKey =
    { Public: Proof.SshPublic
      /// The file of the private key; `reins` reads no secret from it and stores none.
      File: string
      /// A key in the Secure Enclave of this Mac: the hash the system lists it under.
      Enclave: string option }

type Kind =
    | Ssh of SshKey
    | Passkey of Proof.Passkey

type Key = { Name: string; Added: string; Kind: Kind }

/// `What`: `added` | `removed` | `reset`. `By`: the key that signed the change; "" for the first key and for a reset. `Public`:
/// what the signatures of that key are checked with (`publicText`): they are checked again when the key is long gone.
type Event = { At: string; What: string; Name: string; Kind: string; By: string; Fingerprint: string; Public: string }

type Store =
    { /// The port of the one address that takes signed answers (FR-020), kept with the first passkey.
      Port: int option
      Keys: Key list
      Events: Event list }

let empty = { Port = None; Keys = []; Events = [] }

let defaultPort = 8765

let origin (port: int) : string = $"http://localhost:{port}"

let path () : string = Path.Combine(Registry.userRunsDirectory (), "keys.json")

let kindName (k: Kind) : string = match k with Ssh _ -> "ssh_key" | Passkey _ -> "passkey"

/// What the human knows the key by, next to its name.
let fingerprint (k: Kind) : string =
    match k with
    | Ssh s -> Proof.sshFingerprint s.Public
    | Passkey p -> Proof.fingerprint p.PublicKey

/// The public key as it stands in a record: the line of an SSH key, or SubjectPublicKeyInfo in base64url.
let publicText (k: Kind) : string =
    match k with
    | Ssh s -> Proof.sshLine s.Public
    | Passkey p -> Proof.base64Url p.PublicKey

/// Where the key is kept, in words.
let storeText (k: Kind) : string =
    match k with
    | Ssh { Enclave = Some _ } -> "the Secure Enclave of this Mac, with Touch ID"
    | Ssh { Public = p } when Proof.isHardwareType p.Type -> "a hardware key, with a passphrase"
    | Ssh _ -> "a file with a passphrase"
    | Passkey p when p.Synced -> $"{Proof.storeName p.Aaguid}; also on your other devices with the same account"
    | Passkey p -> $"{Proof.storeName p.Aaguid}; on this computer only"

/// UTC, to the second.
let stamp (now: DateTime) : string = now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", Globalization.CultureInfo.InvariantCulture)

let private nameRx = Regex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,39}\z", RegexOptions.CultureInvariant)

let nameProblem (name: string) : string option =
    if nameRx.IsMatch name then None else Some "a name is 1 to 40 letters, digits, dots, dashes or underscores and starts with a letter or digit"

// ---------------------------------------------------------------------------
// JSON
// ---------------------------------------------------------------------------

let private text (o: JsonObject) (key: string) : string =
    match o[key] with
    | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>()
    | _ -> failwith $"{key} is missing"

let private bytes (o: JsonObject) (key: string) : byte[] = Proof.ofBase64Url (text o key) |> Option.defaultWith (fun () -> failwith $"{key} is not base64url")

let private keyJson (k: Key) : JsonObject =
    let o = JsonObject()
    o["name"] <- JsonValue.Create k.Name
    o["kind"] <- JsonValue.Create(kindName k.Kind)
    o["added"] <- JsonValue.Create k.Added
    match k.Kind with
    | Ssh s ->
        o["line"] <- JsonValue.Create(Proof.sshLine s.Public)
        o["file"] <- JsonValue.Create s.File
        s.Enclave |> Option.iter (fun h -> o["enclave"] <- JsonValue.Create h)
    | Passkey p ->
        o["credential"] <- JsonValue.Create p.CredentialId
        o["algorithm"] <- JsonValue.Create p.Algorithm
        o["spki"] <- JsonValue.Create(Proof.base64Url p.PublicKey)
        o["sign_count"] <- JsonValue.Create(int64 p.SignCount)
        o["aaguid"] <- JsonValue.Create p.Aaguid
        o["synced"] <- JsonValue.Create p.Synced
    o

let private keyOf (o: JsonObject) : Key =
    { Name = text o "name"
      Added = text o "added"
      Kind =
        match text o "kind" with
        | "ssh_key" ->
            let key = match Proof.parseSshPublic (text o "line") with Ok k -> k | Error e -> failwith e
            Ssh { Public = key; File = text o "file"; Enclave = (if o.ContainsKey "enclave" then Some(text o "enclave") else None) }
        | "passkey" ->
            Passkey
                { CredentialId = text o "credential"
                  Algorithm = o["algorithm"].GetValue<int>()
                  PublicKey = bytes o "spki"
                  SignCount = uint32 (o["sign_count"].GetValue<int64>())
                  Aaguid = text o "aaguid"
                  Synced = o["synced"].GetValue<bool>() }
        | other -> failwith $"unknown kind {other}" }

let private objects (o: JsonObject) (key: string) : JsonObject list =
    match o[key] with
    | :? JsonArray as a -> [ for n in a -> (match n with :? JsonObject as x -> x | _ -> failwith $"{key} holds something else than objects") ]
    | _ -> failwith $"{key} is missing"

let isThere () : bool = File.Exists(path ())

/// The store. A file that cannot be read is an error and never an empty store: the first key needs no signature.
let read () : Result<Store, string> =
    try
        if not (isThere ()) then Ok empty
        else
            match JsonNode.Parse(Registry.readShared (path ())) with
            | :? JsonObject as o ->
                Ok
                    { Port = (match o["port"] with null -> None | v -> Some(v.GetValue<int>()))
                      Keys = objects o "keys" |> List.map keyOf
                      Events =
                        [ for e in objects o "events" ->
                              { At = text e "at"; What = text e "what"; Name = text e "name"; Kind = text e "kind"; By = text e "by"
                                Fingerprint = text e "fingerprint"; Public = text e "public" } ] }
            | _ -> Error $"{path ()} holds no object"
    with ex -> Error $"the keys in {path ()} cannot be read: {ex.Message}"

let private toJson (s: Store) : JsonObject =
    let list (items: JsonObject list) = JsonArray([| for i in items -> i :> JsonNode | null |])
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["port"] <- (match s.Port with Some p -> JsonValue.Create p :> JsonNode | null | None -> null)
    o["keys"] <- list (s.Keys |> List.map keyJson)
    o["events"] <-
        list
            [ for e in s.Events do
                  let x = JsonObject()
                  for name, value in [ "at", e.At; "what", e.What; "name", e.Name; "kind", e.Kind; "by", e.By; "fingerprint", e.Fingerprint; "public", e.Public ] do x[name] <- JsonValue.Create value
                  x ]
    o

/// Changes the store while no other process does. `f` sees it as it is now.
let update (f: Store -> Result<Store, string>) : Result<Store, string> =
    match Registry.withUserStateLock (path () + ".lock") 10_000 (fun () ->
              read () |> Result.bind f |> Result.bind (fun s -> Registry.writeUserState (path ()) ((toJson s).ToJsonString PipelineHome.jsonOptions + "\n") |> Result.map (fun () -> s))) with
    | Error e -> Error e
    | Ok None -> Error "the list of keys is in use by another reins; try again"
    | Ok(Some r) -> r

// ---------------------------------------------------------------------------
// Changes
// ---------------------------------------------------------------------------

/// The first key needs no signature, so the list must still be the one the human saw when they began.
let private sameKeys (before: Store) (now: Store) : bool =
    let names (s: Store) = s.Keys |> List.map (fun k -> k.Name, kindName k.Kind, fingerprint k.Kind)
    names before = names now

let private changed = "the list of keys changed in the meantime; look at reins key list and start again"

let private event (now: DateTime) (what: string) (key: Key) (by: string) : Event =
    { At = stamp now; What = what; Name = key.Name; Kind = kindName key.Kind; By = by; Fingerprint = fingerprint key.Kind; Public = publicText key.Kind }

let addKey (now: DateTime) (before: Store) (key: Key) (port: int option) (by: string) : Result<Store, string> =
    update (fun s ->
        if not (sameKeys before s) then Error changed
        else
            Ok { Port = s.Port |> Option.orElse port
                 Keys = s.Keys @ [ key ]
                 Events = s.Events @ [ event now "added" key by ] })

let removeKey (now: DateTime) (before: Store) (name: string) (by: string) : Result<Store, string> =
    update (fun s ->
        match s.Keys |> List.tryFind (fun k -> k.Name = name) with
        | Some key when sameKeys before s ->
            let keys = s.Keys |> List.filter (fun k -> k.Name <> name)
            Ok { Port = (if keys |> List.exists (fun k -> k.Kind.IsPasskey) then s.Port else None)
                 Keys = keys
                 Events = s.Events @ [ event now "removed" key by ] }
        | _ -> Error changed)

/// All keys go. This works on a file that cannot be read too: it is the way out of it. What happened before is kept if it can be read.
let reset (now: DateTime) : Result<Store, string> =
    match Registry.withUserStateLock (path () + ".lock") 10_000 (fun () ->
              let events = match read () with Ok s -> s.Events | Error _ -> []
              let s = { empty with Events = events @ [ { At = stamp now; What = "reset"; Name = ""; Kind = ""; By = ""; Fingerprint = ""; Public = "" } ] }
              Registry.writeUserState (path ()) ((toJson s).ToJsonString PipelineHome.jsonOptions + "\n") |> Result.map (fun () -> s)) with
    | Error e -> Error e
    | Ok None -> Error "the list of keys is in use by another reins; try again"
    | Ok(Some r) -> r

/// The counter of a passkey after a signature.
let noteCount (used: Proof.Passkey) : Result<Store, string> =
    update (fun s ->
        Ok { s with
               Keys =
                   s.Keys
                   |> List.map (fun k ->
                       match k.Kind with
                       | Passkey p when p.CredentialId = used.CredentialId -> { k with Kind = Passkey { p with SignCount = max p.SignCount used.SignCount } }
                       | _ -> k) })

/// How long a change of the keys stays in the attention list.
let shownFor = TimeSpan.FromDays 14.0

let private timeOf (stamp: string) : DateTime option =
    match DateTime.TryParse(stamp, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AdjustToUniversal ||| Globalization.DateTimeStyles.AssumeUniversal) with
    | true, t -> Some t
    | _ -> None

/// The changes the human must hear of. A time that cannot be read, or that has not come yet, hides none.
let recent (now: DateTime) (s: Store) : Event list =
    s.Events |> List.filter (fun e -> match timeOf e.At with Some t -> now - t < shownFor | None -> true)

let eventText (e: Event) : string =
    let kind = match e.Kind with "passkey" -> "passkey" | _ -> "SSH key"
    let by = if e.By = "" then "without a signature, as the first key" else $"signed with {e.By}"
    match e.What with
    | "reset" -> "all keys that sign your answers were removed (reins key reset)"
    | "removed" -> $"the {kind} {e.Name} ({e.Fingerprint}) was removed (signed with {e.By}); it signs no answers any more"
    | _ -> $"the {kind} {e.Name} ({e.Fingerprint}) was added ({by}); it can sign your answers"

/// This public key is one of the human's, or was one.
let wasListed (s: Store) (publicKey: string) : bool =
    publicKey <> "" && (s.Keys |> List.exists (fun k -> publicText k.Kind = publicKey) || s.Events |> List.exists (fun e -> e.Public = publicKey))

/// The passkey with this public key, when it is in the list.
let passkeyOf (s: Store) (publicKey: string) : Proof.Passkey option =
    s.Keys |> List.tryPick (fun k -> match k.Kind with Passkey p when publicText k.Kind = publicKey -> Some p | _ -> None)

/// The keys as anybody may see them: `reins key list --json` and the hub document.
let listJson (s: Store) : JsonArray =
    JsonArray(
        [| for k in s.Keys do
               let o = JsonObject()
               o["name"] <- JsonValue.Create k.Name
               o["kind"] <- JsonValue.Create(kindName k.Kind)
               o["added"] <- JsonValue.Create k.Added
               o["store"] <- JsonValue.Create(storeText k.Kind)
               o["fingerprint"] <- JsonValue.Create(fingerprint k.Kind)
               o :> JsonNode | null |]
    )
