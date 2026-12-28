module Agentic.Tool.Proof

// Spec 022, FR-018 to FR-026: the proof that the human gave an answer. Pure: what is signed, what a signature must hold, and
// why one is refused. The terminal uses it for an SSH key and the page for a passkey; both sign the same text.

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Globalization
open System.Security.Cryptography
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes

let private utf8 = UTF8Encoding(false, true)

let base64Url (b: byte[]) : string = Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_')

let ofBase64Url (s: string) : byte[] option =
    let t = s.Replace('-', '+').Replace('_', '/')
    try Some(Convert.FromBase64String(t.PadRight((t.Length + 3) / 4 * 4, '='))) with :? FormatException -> None

/// The name of a public key for people: the first 16 hex digits of its SHA-256 in groups of four. The page works it out in the
/// same way, so that both can be compared.
let fingerprint (publicKey: byte[]) : string =
    let hex = Convert.ToHexString(SHA256.HashData publicKey)
    String.Join("-", [ for i in 0..3 -> hex.Substring(i * 4, 4) ])

// ---------------------------------------------------------------------------
// What is signed (FR-019)
// ---------------------------------------------------------------------------

/// A file the human was shown, and the hash of what it held.
type Shown = { Path: string; Sha256: string }

type Subject =
    { /// `gate <id>`, `round <n> of a review` or `the keys of this user`
      For: string
      Question: string
      Workspace: string
      Session: string
      /// The engine run; "" when there is none.
      Run: string
      /// The whole answer, a line for each point.
      Answer: string list
      Shown: Shown list
      /// The state of the code, a line for each repository (`ReviewShown.codeNow`).
      Code: string list }

/// Letters and marks that show nothing, or a blank.
let private looksBlank (r: Rune) : bool =
    let v = r.Value
    List.contains v [ 0x034F; 0x115F; 0x1160; 0x17B4; 0x17B5; 0x2800; 0x3164; 0xFFA0 ]
    || (v >= 0x180B && v <= 0x180F)
    || (v >= 0xFE00 && v <= 0xFE0F)
    || (v >= 0xE0100 && v <= 0xE01EF)

/// So much of a text as fits where a line has to hold several.
let cut (text: string) : string = if text.Length <= 160 then text else text.Substring(0, (if Char.IsHighSurrogate text[159] then 159 else 160)) + "..."

/// One line in which nothing hides: a control or format character (a line break, an escape sequence of the terminal, a change
/// of the writing direction) and all that looks like a blank and is none is written as its number, `<U+000A>`. The same text in
/// an answer is not such a character, so its first sign is written as a number too.
let visible (s: string) : string =
    let sb = StringBuilder()
    let runes = Seq.toArray (s.EnumerateRunes())
    runes
    |> Array.iteri (fun i r ->
        let asNumber =
            match Rune.GetUnicodeCategory r with
            | UnicodeCategory.Control | UnicodeCategory.Format | UnicodeCategory.LineSeparator | UnicodeCategory.ParagraphSeparator | UnicodeCategory.OtherNotAssigned
            | UnicodeCategory.PrivateUse -> true
            | UnicodeCategory.SpaceSeparator -> r.Value <> 0x20
            | _ -> looksBlank r || (r.Value = int '<' && i + 2 < runes.Length && runes[i + 1].Value = int 'U' && runes[i + 2].Value = int '+')
        (if asNumber then sb.Append($"<U+{r.Value:X4}>") else sb.Append(r.ToString())) |> ignore)
    sb.ToString()

let private fieldStart (name: string) : string = (name + ":").PadRight 11

let private shownHead = "shown (sha256, file):"

let private shownLine (x: Shown) : string = $"{x.Sha256}  {visible x.Path}"

/// The text of FR-019 as it is shown and signed. Every value stands on one line behind its name or behind two spaces, so none
/// can look like another field.
let signedText (number: string) (s: Subject) : string =
    let sb = StringBuilder()
    let line (l: string) = sb.Append(l).Append('\n') |> ignore
    let field (name: string) (value: string) = if value <> "" then line (fieldStart name + visible value)
    line "reins answer, version 1"
    field "number" number
    field "for" s.For
    field "question" s.Question
    field "workspace" s.Workspace
    field "session" s.Session
    field "run" s.Run
    line "answer:"
    for a in s.Answer do line ("  " + visible a)
    if not s.Shown.IsEmpty then
        line shownHead
        for x in s.Shown do line ("  " + shownLine x)
    // a change of the keys belongs to no session, and nothing is shown for it
    elif s.Session <> "" then line "shown: nothing was recorded"
    if not s.Code.IsEmpty then
        line "code (commit, sha256 of what is not committed, place):"
        for x in s.Code do line ("  " + visible x)
    sb.ToString()

/// The value of a field of a signed text, "" when it has none.
let private fieldOf (name: string) (text: string) : string =
    let start = fieldStart name
    text.Split '\n' |> Array.tryFind (fun l -> l.StartsWith(start, StringComparison.Ordinal)) |> Option.map (fun l -> l.Substring start.Length) |> Option.defaultValue ""

/// The lines below a head, without the two spaces.
let private blockOf (head: string) (text: string) : string list =
    text.Split '\n'
    |> Array.skipWhile ((<>) head)
    |> Array.toList
    |> function [] -> [] | _ :: rest -> rest |> List.takeWhile (fun l -> l.StartsWith("  ", StringComparison.Ordinal)) |> List.map (fun l -> l.Substring 2)

/// The answer in a signed text, a line for each point.
let answerOf (text: string) : string list = blockOf "answer:" text

/// What a record says that the signed text does not; None when they agree. The record is brought into the form of the text and
/// compared whole: the text is never read for a part of it.
let disagreement (text: string) (session: string) (run: string) (forWhat: string) (answer: string list) (shown: Shown list) : string option =
    [ "for", forWhat, "another gate or round"; "run", run, "another run"; "session", session, "another session" ]
    |> List.tryPick (fun (name, value, what) -> if fieldOf name text <> visible value then Some $"the signed text names {what}" else None)
    |> Option.orElse (if answerOf text <> List.map visible answer then Some "the signed text holds another answer" else None)
    |> Option.orElse (if blockOf shownHead text <> List.map shownLine shown then Some "the signed text names other files as shown" else None)

/// The lines of two signed texts that are not the same, at most 20 of each.
let changedLines (was: string) (now: string) : string list =
    let was, now = was.Split '\n' |> Array.toList, now.Split '\n' |> Array.toList
    let only (head: string) (xs: string list) (ys: string list) =
        let left = xs |> List.filter (fun l -> not (List.contains l ys))
        (left |> List.truncate 20 |> List.map (fun l -> $"{head}: {l.Trim()}")) @ (if left.Length > 20 then [ $"{head}: and {left.Length - 20} more" ] else [])
    only "was" was now @ only "now" now was

/// What a passkey signs of it: WebAuthn takes a challenge, not a text.
let challenge (text: string) : byte[] = SHA256.HashData(utf8.GetBytes text)

// ---------------------------------------------------------------------------
// Refusals
// ---------------------------------------------------------------------------

type Refusal =
    | NumberUnknown
    | NumberUsed
    | Expired
    | AnswerChanged
    | KeyUnknown
    | ClientData
    | AuthenticatorData
    | WrongType
    | WrongChallenge
    | WrongOrigin of got: string * wanted: string
    | CrossOrigin
    | WrongSite
    | NotPresent
    | NotVerified
    | SyncedKey of store: string
    | WrongSignature
    | CountNotHigher
    | CountNeverSeen
    | SignatureUnreadable
    | PublicKey
    | CredentialId

let codeOf (r: Refusal) : string =
    match r with
    | NumberUnknown -> "number_unknown"
    | NumberUsed -> "number_used"
    | Expired -> "expired"
    | AnswerChanged -> "answer_changed"
    | KeyUnknown -> "key_unknown"
    | ClientData -> "client_data"
    | AuthenticatorData -> "authenticator_data"
    | WrongType -> "type"
    | WrongChallenge -> "challenge"
    | WrongOrigin _ -> "origin"
    | CrossOrigin -> "cross_origin"
    | WrongSite -> "site"
    | NotPresent -> "not_present"
    | NotVerified -> "not_verified"
    | SyncedKey _ -> "synced_key"
    | WrongSignature -> "signature"
    | CountNotHigher -> "sign_count"
    | CountNeverSeen -> "sign_count_never_seen"
    | SignatureUnreadable -> "signature_unreadable"
    | PublicKey -> "public_key"
    | CredentialId -> "credential_id"

let textOf (r: Refusal) : string =
    match r with
    | NumberUnknown -> "the number was not given out here"
    | NumberUsed -> "the number is used already; every answer needs a new one"
    | Expired -> "the time for the answer is over; start it again"
    | AnswerChanged -> "the answer, or what it was given to, is not what was signed"
    | KeyUnknown -> "this key is not in the list of reins key list"
    | ClientData -> "the data of the browser cannot be read"
    | AuthenticatorData -> "the data of the passkey cannot be read"
    | WrongType -> "the signature was made for something else than an answer"
    | WrongChallenge -> "the signature is for another answer"
    | WrongOrigin(got, wanted) -> $"the signature was made on {visible got}, and only {wanted} counts"
    | CrossOrigin -> "the page was shown inside a page of somebody else"
    | WrongSite -> "the passkey does not belong to localhost"
    | NotPresent -> "nobody was at the computer"
    | NotVerified -> "the person was not verified (fingerprint, face or password)"
    | SyncedKey store ->
        $"this passkey is kept in {store}, which can copy it to other devices. A passkey counts when Apple Passwords keeps it or when it is bound to this computer: "
        + "add one in Safari, or choose iCloud Keychain or \"Your Chrome profile\" in Chrome, or Windows Hello on Windows"
    | WrongSignature -> "the signature does not fit the key"
    | CountNotHigher -> "the counter of the passkey did not go up, so there may be a copy of it"
    | CountNeverSeen -> "the counter of the passkey is higher than in any answer that was taken here"
    | SignatureUnreadable -> "the signature of the passkey cannot be read"
    | PublicKey -> "the public key cannot be used (ES256, or RS256 with 2048 bits or more)"
    | CredentialId -> "the name of the passkey is not the one in its data"

// ---------------------------------------------------------------------------
// The number used once
// ---------------------------------------------------------------------------

type Issued =
    { Number: string
      Text: string
      Expires: DateTime }

/// The numbers this process gave out. A number is spent by the first attempt, good or bad.
type Numbers() =
    let known = Dictionary<string, Issued option>()

    member _.Issue(now: DateTime, life: TimeSpan, text: string -> string) : Issued =
        let number = Convert.ToHexString(RandomNumberGenerator.GetBytes 32).ToLowerInvariant()
        let issued = { Number = number; Text = text number; Expires = now + life }
        lock known (fun () -> known[number] <- Some issued)
        issued

    /// `still`: the text as the answer and the files give it now, with the same number.
    member _.Spend(number: string, now: DateTime, still: string -> string) : Result<Issued, Refusal> =
        let found =
            lock known (fun () ->
                match known.TryGetValue number with
                | true, found ->
                    known[number] <- None
                    Some found
                | _ -> None)
        match found with
        | None -> Error NumberUnknown
        | Some None -> Error NumberUsed
        | Some(Some i) when now > i.Expires -> Error Expired
        | Some(Some i) when still number <> i.Text -> Error AnswerChanged
        | Some(Some i) -> Ok i

// ---------------------------------------------------------------------------
// Passkeys (WebAuthn), checked with .NET alone
// ---------------------------------------------------------------------------

/// The passkey as it is kept. `Aaguid` is what the browser said when the key was added: it names the store and proves nothing.
type Passkey =
    { CredentialId: string
      Algorithm: int
      /// SubjectPublicKeyInfo.
      PublicKey: byte[]
      SignCount: uint32
      Aaguid: string
      /// Whether it can be on other devices too.
      Synced: bool }

type Assertion =
    { Credential: string
      ClientDataJson: byte[]
      AuthenticatorData: byte[]
      Signature: byte[] }

/// What the browser hands over for a new key. The public key comes from `getPublicKey()`, so no CBOR is read here.
type NewCredential =
    { Id: string
      Algorithm: int
      PublicKey: byte[]
      ClientDataJson: byte[]
      AuthenticatorData: byte[] }

let private noAaguid = "00000000-0000-0000-0000-000000000000"

let private stores =
    Map.ofList
        [ "fbfc3007-154e-4ecc-8c0b-6e020557d7bd", "Apple Passwords"
          "dd4ec289-e01d-41c9-bb89-70fa845d4bf2", "Apple Passwords"
          "ea9b8d66-4d01-1d21-3ce4-b6b48cb575d4", "Google Password Manager"
          "adce0002-35bc-c60a-648b-0b25f1f05503", "a Chrome profile"
          "771b48fd-d3d4-4f74-9232-fc157ab0507a", "an Edge profile"
          "08987058-cadc-4b81-b6e1-30de50dcbe96", "Windows Hello"
          "9ddd1817-af5a-4672-a2b9-3e3dd95000a9", "Windows Hello"
          "6028b017-b1d4-4c02-b4b3-afcdafc96bb2", "Windows Hello" ]

/// Where a passkey is kept, by the AAGUID the browser gave.
let storeName (aaguid: string) : string =
    match stores.TryFind aaguid with
    | Some name -> name
    | None when aaguid = "" || aaguid = noAaguid -> "a store that did not name itself"
    | None -> $"a store that is not known here ({visible aaguid})"

/// FR-026: a passkey that can be synced counts only when Apple Passwords keeps it.
let private storeCounts (synced: bool) (aaguid: string) : bool = not synced || storeName aaguid = "Apple Passwords"

type private AuthData = { RpIdHash: byte[]; Flags: byte; Count: uint32; Attested: (string * byte[]) option }

let private parseAuthData (d: byte[]) : AuthData option =
    if d.Length < 37 then None
    else
        let attested =
            if d[32] &&& 0x40uy = 0uy || d.Length < 55 then None
            else
                let length = int (BinaryPrimitives.ReadUInt16BigEndian(ReadOnlySpan<byte>(d, 53, 2)))
                if length = 0 || d.Length < 55 + length then None
                else Some((Guid(ReadOnlySpan<byte>(d, 37, 16), true)).ToString "D", d[55 .. 54 + length])
        Some { RpIdHash = d[0..31]; Flags = d[32]; Count = BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(d, 33, 4)); Attested = attested }

/// Calls `f` with a function that checks a signature, or gives None for a key that cannot be used.
let private withKey (algorithm: int) (spki: byte[]) (f: (byte[] -> byte[] -> bool) -> 'a) : 'a option =
    try
        match algorithm with
        | -7 ->
            use ec = ECDsa.Create()
            ec.ImportSubjectPublicKeyInfo(ReadOnlySpan<byte> spki) |> ignore
            // WebAuthn gives an ES256 signature in DER; .NET expects the other form unless told
            if ec.KeySize <> 256 then None
            else Some(f (fun data signature -> ec.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)))
        | -257 ->
            use rsa = RSA.Create()
            rsa.ImportSubjectPublicKeyInfo(ReadOnlySpan<byte> spki) |> ignore
            if rsa.KeySize < 2048 then None
            else Some(f (fun data signature -> rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)))
        | _ -> None
    with :? CryptographicException -> None

/// What adding a key and signing have in common.
let private checkClient (kind: string) (origin: string) (wanted: byte[]) (clientData: byte[]) (authData: byte[]) : Result<AuthData, Refusal> =
    let once = JsonDocumentOptions(AllowDuplicateProperties = false)
    let client = try (match JsonNode.Parse(utf8.GetString clientData, documentOptions = once) with :? JsonObject as o -> Some o | _ -> None) with _ -> None
    match client, parseAuthData authData with
    | None, _ -> Error ClientData
    | _, None -> Error AuthenticatorData
    | Some c, Some a ->
        let str (key: string) = match c[key] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> s | _ -> "") | _ -> ""
        let crossOrigin = match c["crossOrigin"] with null -> false | v -> v.GetValueKind() <> JsonValueKind.False
        if str "type" <> kind then Error WrongType
        elif str "challenge" <> base64Url wanted then Error WrongChallenge
        elif str "origin" <> origin then Error(WrongOrigin(str "origin", origin))
        elif crossOrigin then Error CrossOrigin
        elif a.RpIdHash <> SHA256.HashData(utf8.GetBytes "localhost") then Error WrongSite
        elif a.Flags &&& 0x01uy = 0uy then Error NotPresent
        elif a.Flags &&& 0x04uy = 0uy then Error NotVerified
        else Ok a

let private synced (a: AuthData) : bool = a.Flags &&& 0x08uy <> 0uy

/// A new passkey for the request `wanted`. It proves only that some program made it so: what counts is that the human adds it.
let checkNewPasskey (origin: string) (wanted: byte[]) (c: NewCredential) : Result<Passkey, Refusal> =
    match checkClient "webauthn.create" origin wanted c.ClientDataJson c.AuthenticatorData with
    | Error e -> Error e
    | Ok a ->
        match a.Attested with
        | None -> Error CredentialId
        | Some(aaguid, _) when not (storeCounts (synced a) aaguid) -> Error(SyncedKey(storeName aaguid))
        | Some(_, id) when base64Url id <> c.Id -> Error CredentialId
        | Some _ when (withKey c.Algorithm c.PublicKey ignore).IsNone -> Error PublicKey
        | Some(aaguid, _) -> Ok { CredentialId = c.Id; Algorithm = c.Algorithm; PublicKey = c.PublicKey; SignCount = a.Count; Aaguid = aaguid; Synced = synced a }

/// The signature of a passkey under `text`. Ok: the counter to keep.
let checkPasskey (origin: string) (keys: Passkey list) (text: string) (s: Assertion) : Result<Passkey, Refusal> =
    match keys |> List.tryFind (fun k -> k.CredentialId = s.Credential) with
    | None -> Error KeyUnknown
    | Some key ->
        match checkClient "webauthn.get" origin (challenge text) s.ClientDataJson s.AuthenticatorData with
        | Error e -> Error e
        | Ok a when not (storeCounts (synced a) key.Aaguid) -> Error(SyncedKey(storeName key.Aaguid))
        | Ok a ->
            let signed = Array.append s.AuthenticatorData (SHA256.HashData s.ClientDataJson)
            match withKey key.Algorithm key.PublicKey (fun verify -> try verify signed s.Signature with :? CryptographicException -> false) with
            | Some true when (a.Count <> 0u || key.SignCount <> 0u) && a.Count <= key.SignCount -> Error CountNotHigher
            | Some true -> Ok { key with SignCount = a.Count }
            | Some false -> Error WrongSignature
            | None -> Error PublicKey

// ---------------------------------------------------------------------------
// SSH keys
// ---------------------------------------------------------------------------

/// What a signature is for (`ssh-keygen -n`): one made for git or a file counts nowhere here.
let sshNamespace = "reins-answer"

type SshPublic = { Type: string; Blob: byte[] }

/// `ssh-keygen` writes this as the fingerprint of a key.
let sshFingerprint (k: SshPublic) : string = "SHA256:" + Convert.ToBase64String(SHA256.HashData k.Blob).TrimEnd '='

let private sshStrings (b: byte[]) : byte[] list =
    let rec go (at: int) (acc: byte[] list) =
        if at = b.Length then List.rev acc
        elif at + 4 > b.Length then []
        else
            let n = BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(b, at, 4))
            if n > uint32 (b.Length - at - 4) then [] else go (at + 4 + int n) (b[at + 4 .. at + 3 + int n] :: acc)
    go 0 []

/// The point of an elliptic key, as macOS hashes it for its list of identities.
let sshPoint (k: SshPublic) : byte[] option =
    match sshStrings k.Blob with
    | _ :: _ :: point :: _ when k.Type.Contains("ecdsa", StringComparison.Ordinal) -> Some point
    | _ -> None

let sshLine (k: SshPublic) : string = k.Type + " " + Convert.ToBase64String k.Blob

let isHardwareType (t: string) : bool = t.StartsWith("sk-", StringComparison.Ordinal)

/// The key in the text of a `.pub` file: one line, of a kind that can sign, and no certificate.
let parseSshPublic (text: string) : Result<SshPublic, string> =
    let kinds = [ "ssh-ed25519"; "ssh-rsa"; "ecdsa-sha2-nistp256"; "ecdsa-sha2-nistp384"; "ecdsa-sha2-nistp521"; "sk-ssh-ed25519@openssh.com"; "sk-ecdsa-sha2-nistp256@openssh.com" ]
    match text.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) with
    | [| line |] ->
        match line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList with
        | kind :: body :: _ when List.contains kind kinds ->
            let blob = try Some(Convert.FromBase64String body) with :? FormatException -> None
            match blob |> Option.map (fun b -> b, sshStrings b) with
            | Some(blob, name :: _ :: _) when Encoding.ASCII.GetString name = kind -> Ok { Type = kind; Blob = blob }
            | _ -> Error "the public key in it cannot be read"
        | _ -> Error $"""it holds no public SSH key of a kind that counts ({String.Join(", ", kinds)})"""
    | _ -> Error "it must hold one public key on one line"

type PrivateKeyFile =
    | Encrypted
    | OpenKey
    | NotAKey

/// The first line of a private key file. In parts, so that a check for secrets does not take this source for a key.
let private privateKeyHeader (kind: string) : string = "-----BEGIN " + kind + "PRIVATE KEY-----"

/// Whether the file of a private key says that a passphrase locks it. Read from the file and not from a failing command: a
/// command fails for many reasons.
let privateKeyFile (text: string) : PrivateKeyFile =
    let lines = text.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) |> Array.toList
    match lines with
    | first :: rest when first = privateKeyHeader "OPENSSH " ->
        let magic = Encoding.ASCII.GetBytes "openssh-key-v1\000"
        let body = String.Concat(rest |> List.takeWhile (fun l -> not (l.StartsWith '-')))
        match (try Some(Convert.FromBase64String body) with :? FormatException -> None) with
        | Some b when b.Length > magic.Length + 4 && b[0 .. magic.Length - 1] = magic ->
            let n = BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(b, magic.Length, 4))
            if n > 64u || b.Length < magic.Length + 4 + int n then NotAKey
            elif Encoding.ASCII.GetString(b, magic.Length + 4, int n) = "none" then OpenKey
            else Encrypted
        | _ -> NotAKey
    | first :: _ when first = privateKeyHeader "ENCRYPTED " -> Encrypted
    | first :: rest when first.StartsWith("-----BEGIN ", StringComparison.Ordinal) && first.EndsWith("PRIVATE KEY-----", StringComparison.Ordinal) ->
        if rest |> List.exists (fun l -> l = "Proc-Type: 4,ENCRYPTED") then Encrypted else OpenKey
    | _ -> NotAKey

/// An SSH signature under `text`. `verify` is `ssh-keygen -Y verify` with this one key allowed: .NET has no Ed25519.
/// The flags in a signature of an `sk-` key are not read: a program can write them itself.
let checkSsh (verify: SshPublic -> string -> string -> bool) (key: SshPublic) (text: string) (signature: string) : Result<unit, Refusal> =
    if verify key text signature then Ok() else Error WrongSignature

// ---------------------------------------------------------------------------
// What is kept with the record
// ---------------------------------------------------------------------------

/// A checked answer, with all that is needed to check it again.
type Signed =
    { /// `ssh_key` | `passkey` (FR-023)
      Way: string
      /// The name of the key in `reins key list`.
      Key: string
      /// The public key: the line of an SSH key, or SubjectPublicKeyInfo in base64url.
      PublicKey: string
      Text: string
      /// The armored signature of `ssh-keygen`, or the JSON a passkey gave.
      Signature: string }

/// A signature, and the files that its text names as shown.
type SignedAnswer = Signed * Shown list

let private relaxed = JsonSerializerOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let signatureOfPasskey (s: Assertion) : string =
    let o = JsonObject()
    o["client_data"] <- JsonValue.Create(base64Url s.ClientDataJson)
    o["authenticator_data"] <- JsonValue.Create(base64Url s.AuthenticatorData)
    o["signature"] <- JsonValue.Create(base64Url s.Signature)
    o.ToJsonString relaxed

let private ofSignature (signature: string) : Assertion option =
    try
        match JsonNode.Parse(signature, documentOptions = JsonDocumentOptions(AllowDuplicateProperties = false)) with
        | :? JsonObject as o ->
            let bytes (key: string) = match o[key] with null -> None | v -> ofBase64Url (v.GetValue<string>())
            match bytes "client_data", bytes "authenticator_data", bytes "signature" with
            | Some c, Some a, Some s -> Some { Credential = ""; ClientDataJson = c; AuthenticatorData = a; Signature = s }
            | _ -> None
        | _ -> None
    with _ -> None

/// The address a browser gives for a page of `reins` that takes an answer: `http://localhost:<port>`.
let private windowRx = RegularExpressions.Regex(@"\Ahttp://localhost:([1-9][0-9]{0,4})\z", RegularExpressions.RegexOptions.CultureInvariant)

/// The signature of a passkey as a record keeps it. The address is the one in the signature: every answer has another port, and the
/// port was checked when the answer was taken. `listed`: the key as it is in the list, None when it is gone; then what depends
/// on the store and the counter was checked when the answer was taken.
let checkStoredPasskey (publicKey: string) (listed: Passkey option) (text: string) (signature: string) : Result<unit, Refusal> =
    match ofSignature signature, ofBase64Url publicKey with
    | None, _ -> Error SignatureUnreadable
    | _, None -> Error PublicKey
    | Some s, Some spki ->
        let origin = try (match JsonNode.Parse(utf8.GetString s.ClientDataJson) with :? JsonObject as c -> c["origin"].GetValue<string>() | _ -> "") with _ -> ""
        let isWindow = let m = windowRx.Match origin in m.Success && int m.Groups[1].Value <= 65535
        let algorithm = [ -7; -257 ] |> List.tryFind (fun a -> (withKey a spki ignore).IsSome)
        match algorithm with
        | None -> Error PublicKey
        | Some _ when not isWindow -> Error(WrongOrigin(origin, "a page of reins at http://localhost:<port>"))
        | Some a ->
            let anyStore = "fbfc3007-154e-4ecc-8c0b-6e020557d7bd"
            let key = { CredentialId = ""; Algorithm = a; PublicKey = spki; SignCount = 0u; Aaguid = (match listed with Some k -> k.Aaguid | None -> anyStore); Synced = false }
            match checkPasskey origin [ key ] text s, listed with
            | Error e, _ -> Error e
            | Ok used, Some k when used.SignCount > k.SignCount -> Error CountNeverSeen
            | Ok _, _ -> Ok()

let toJson (s: Signed) : JsonObject =
    let o = JsonObject()
    o["way"] <- JsonValue.Create s.Way
    o["name"] <- JsonValue.Create s.Key
    o["verify_with"] <- JsonValue.Create s.PublicKey
    o["text"] <- JsonValue.Create s.Text
    o["signature"] <- JsonValue.Create s.Signature
    o

let ofJson (o: JsonObject) : Signed option =
    let str (key: string) = match o[key] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> s | _ -> "") | _ -> ""
    if str "way" = "" || str "text" = "" || str "signature" = "" then None
    else Some { Way = str "way"; Key = str "name"; PublicKey = str "verify_with"; Text = str "text"; Signature = str "signature" }
