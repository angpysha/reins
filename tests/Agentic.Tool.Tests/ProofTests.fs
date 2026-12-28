module Agentic.Tool.Tests.ProofTests

// Spec 022, FR-018 to FR-026: the pure checks of Proof.fs, with a passkey made in software.

open System
open System.Buffers.Binary
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Proof

let apple = "fbfc3007-154e-4ecc-8c0b-6e020557d7bd"
let google = "ea9b8d66-4d01-1d21-3ce4-b6b48cb575d4"
let private nobody = "00000000-0000-0000-0000-000000000000"
let origin = "http://localhost:8765"

/// What one signature or registration claims; the tests change one thing at a time.
type Claim =
    { Type: string option
      Challenge: byte[] option
      Origin: string
      Cross: string
      Site: string
      Flags: byte
      Count: uint32 }

let good = { Type = None; Challenge = None; Origin = origin; Cross = "false"; Site = "localhost"; Flags = 0x05uy; Count = 0u }

/// A passkey in software. It really signs, so that only the one named check can refuse.
type SoftwarePasskey(algorithm: int, aaguid: string) =
    let ec = ECDsa.Create ECCurve.NamedCurves.nistP256
    let rsa = lazy (RSA.Create 2048)
    let id = RandomNumberGenerator.GetBytes 32
    let client (kind: string) (wanted: byte[]) (c: Claim) =
        Encoding.UTF8.GetBytes $"""{{"type":"{defaultArg c.Type kind}","challenge":"{base64Url (defaultArg c.Challenge wanted)}","origin":"{c.Origin}","crossOrigin":{c.Cross}}}"""
    let data (c: Claim) (attested: bool) =
        let count = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32BigEndian(Span<byte> count, c.Count)
        [| yield! SHA256.HashData(Encoding.UTF8.GetBytes c.Site)
           yield (if attested then c.Flags ||| 0x40uy else c.Flags)
           yield! count
           if attested then
               yield! (Guid.Parse aaguid).ToByteArray true
               yield! [| 0uy; 32uy |]
               yield! id |]
    member _.Id = base64Url id
    member _.PublicKey = if algorithm = -7 then ec.ExportSubjectPublicKeyInfo() else rsa.Value.ExportSubjectPublicKeyInfo()
    member me.Create(wanted: byte[], c: Claim) : NewCredential =
        { Id = me.Id; Algorithm = algorithm; PublicKey = me.PublicKey; ClientDataJson = client "webauthn.create" wanted c; AuthenticatorData = data c true }
    member me.Sign(wanted: byte[], c: Claim) : Assertion =
        let cd, ad = client "webauthn.get" wanted c, data c false
        let signed = Array.append ad (SHA256.HashData cd)
        { Credential = me.Id
          ClientDataJson = cd
          AuthenticatorData = ad
          Signature =
            if algorithm = -7 then ec.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
            else rsa.Value.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) }

let subject: Subject =
    { For = "round 2 of a review"
      Question = ""
      Workspace = "shop"
      Session = "s1"
      Run = "r1"
      Answer = [ "approved 1 src/a.cs"; "changes 2 src/b.cs"; "change src/b.cs:12: an empty cart throws" ]
      Shown = [ { Path = "_code_agent/s1/diff.patch"; Sha256 = String('a', 64) } ]
      Code = [] }

let private added (key: SoftwarePasskey) (c: Claim) : Passkey =
    let wanted = RandomNumberGenerator.GetBytes 32
    match checkNewPasskey origin wanted (key.Create(wanted, c)) with
    | Ok k -> k
    | Error e -> failwith (codeOf e)

let private code (r: Result<'a, Refusal>) = match r with Ok _ -> "ok" | Error e -> codeOf e

// ---------------------------------------------------------------------------
// The text
// ---------------------------------------------------------------------------

[<Fact>]
let ``the signed text holds the number, the place, the whole answer and the hashes, and every one of them changes it`` () =
    let text = signedText "n1" subject
    Assert.Equal(
        "reins answer, version 1\nnumber:    n1\nfor:       round 2 of a review\nworkspace: shop\nsession:   s1\nrun:       r1\nanswer:\n  approved 1 src/a.cs\n  changes 2 src/b.cs\n  change src/b.cs:12: an empty cart throws\nshown (sha256, file):\n  "
        + String('a', 64)
        + "  _code_agent/s1/diff.patch\n",
        text
    )
    let others =
        [ signedText "n2" subject
          signedText "n1" { subject with For = "round 3 of a review" }
          signedText "n1" { subject with Question = "?" }
          signedText "n1" { subject with Workspace = "other" }
          signedText "n1" { subject with Session = "s2" }
          signedText "n1" { subject with Run = "r2" }
          signedText "n1" { subject with Answer = List.take 2 subject.Answer }
          signedText "n1" { subject with Shown = [ { subject.Shown.Head with Sha256 = String('b', 64) } ] }
          signedText "n1" { subject with Shown = [ { subject.Shown.Head with Path = "x" } ] }
          signedText "n1" { subject with Code = [ "x" ] } ]
    Assert.Equal(others.Length + 1, List.distinct (text :: others) |> List.length)

[<Fact>]
let ``nothing in an answer looks like another field or hides from the reader`` () =
    let text = signedText "n1" { subject with Answer = [ "remark: a\nsession:   other"; "ok \u001b[2K\u202Egnp.exe" ]; Session = "s1\nrun: x" }
    Assert.Equal(1, text.Split('\n') |> Array.filter (fun l -> l.StartsWith "session:") |> Array.length)
    Assert.Contains("  remark: a<U+000A>session:   other\n", text)
    Assert.Contains("  ok <U+001B>[2K<U+202E>gnp.exe\n", text)
    // the number of a character, typed as text, is not that character
    Assert.Equal("a<U+003C>U+000A>b < c <u+", visible "a<U+000A>b < c <u+")
    for blank in [ "\u2800"; "\u3164"; "\u115F"; "\u1160"; "\uFFA0"; "\u00A0"; "\u3000"; "\u2003"; "\uFE0F"; "\u034F" ] do
        Assert.Equal($"a<U+{int blank[0]:X4}>b", visible $"a{blank}b")
    Assert.Equal("é їжак 日本 \U0001F600", visible "é їжак 日本 \U0001F600")

[<Fact>]
let ``a text says when nothing was recorded, but not for a change of the keys`` () =
    let nothing = signedText "n1" { subject with Shown = [] }
    Assert.EndsWith("throws\nshown: nothing was recorded\n", nothing)
    Assert.EndsWith("throws\n", signedText "n1" { subject with Shown = []; Session = "" })
    let code = signedText "n1" { subject with Code = [ "abc  all committed  the workspace itself" ] }
    Assert.EndsWith("code (commit, sha256 of what is not committed, place):\n  abc  all committed  the workspace itself\n", code)
    // what a record says is compared whole, never searched for in the text
    let says session forWhat answer shown = disagreement code session subject.Run forWhat answer shown
    Assert.Equal(None, says "s1" subject.For subject.Answer subject.Shown)
    let has (part: string) (r: string option) = Assert.Contains(part, r.Value)
    has "another session" (says "s2" subject.For subject.Answer subject.Shown)
    has "another gate or round" (says "s1" "round 2" subject.Answer subject.Shown)
    has "another answer" (says "s1" subject.For subject.Answer.Tail subject.Shown)
    has "other files" (says "s1" subject.For subject.Answer [])
    Assert.Equal<string list>([ "was: abc  all committed  the workspace itself"; "now: abd  all committed  the workspace itself" ], changedLines code (code.Replace("abc", "abd")))
    Assert.Equal<string list>(subject.Answer, answerOf code)
    Assert.Empty(answerOf "rubbish")

// ---------------------------------------------------------------------------
// The number
// ---------------------------------------------------------------------------

[<Fact>]
let ``a number counts once, in its time, and for the text it was given out with`` () =
    let now = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
    let numbers = Numbers()
    let text = fun n -> signedText n subject
    let issue () = numbers.Issue(now, TimeSpan.FromMinutes 5.0, text)
    let first = issue ()
    Assert.Matches("^[0-9a-f]{64}$", first.Number)
    Assert.Contains(first.Number, first.Text)
    Assert.NotEqual<string>(first.Number, (issue ()).Number)
    Assert.Equal("ok", code (numbers.Spend(first.Number, now, text)))
    Assert.Equal("number_used", code (numbers.Spend(first.Number, now, text)))
    Assert.Equal("number_unknown", code (numbers.Spend("x", now, text)))
    // a failed attempt spends it too
    let late = issue ()
    Assert.Equal("expired", code (numbers.Spend(late.Number, now.AddMinutes 6.0, text)))
    Assert.Equal("number_used", code (numbers.Spend(late.Number, now, text)))
    let changed = issue ()
    Assert.Equal("answer_changed", code (numbers.Spend(changed.Number, now, (fun n -> signedText n { subject with Answer = [ "approved 1 src/a.cs" ] }))))
    Assert.Equal("number_used", code (numbers.Spend(changed.Number, now, text)))

// ---------------------------------------------------------------------------
// Passkeys
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData(-7)>]
[<InlineData(-257)>]
let ``a passkey signs a text, and each thing that is wrong is refused under its own name`` (algorithm: int) =
    let key = SoftwarePasskey(algorithm, nobody)
    let kept = added key good
    Assert.Equal((algorithm, false), (kept.Algorithm, kept.Synced))
    let text = signedText "n1" subject
    let sign (c: Claim) = checkPasskey origin [ kept ] text (key.Sign(challenge text, c))
    Assert.Equal("ok", code (sign good))
    for c, wanted in
        [ { good with Type = Some "webauthn.create" }, "type"
          { good with Challenge = Some(challenge (signedText "n2" subject)) }, "challenge"
          { good with Origin = "http://localhost:8766" }, "origin"
          { good with Origin = "http://127.0.0.1:8765" }, "origin"
          { good with Origin = "https://localhost:8765" }, "origin"
          { good with Cross = "true" }, "cross_origin"
          { good with Cross = "\"true\"" }, "cross_origin"
          { good with Site = "example.com" }, "site"
          { good with Flags = 0x04uy }, "not_present"
          { good with Flags = 0x01uy }, "not_verified"
          { good with Flags = 0x1duy }, "synced_key" ] do
        Assert.Equal(wanted, code (sign c))
    // a signature for another answer, and one of a key that was never added
    Assert.Equal("challenge", code (checkPasskey origin [ kept ] (signedText "n1" { subject with Session = "s2" }) (key.Sign(challenge text, good))))
    let stranger = SoftwarePasskey(algorithm, nobody)
    Assert.Equal("key_unknown", code (checkPasskey origin [ kept ] text (stranger.Sign(challenge text, good))))
    Assert.Equal("signature", code (checkPasskey origin [ kept ] text { stranger.Sign(challenge text, good) with Credential = key.Id }))
    let damaged = key.Sign(challenge text, good)
    damaged.Signature[damaged.Signature.Length - 1] <- damaged.Signature[damaged.Signature.Length - 1] ^^^ 1uy
    Assert.Equal("signature", code (checkPasskey origin [ kept ] text damaged))
    Assert.Equal("signature", code (checkPasskey origin [ kept ] text { damaged with Signature = [||] }))
    for broken in [ { damaged with ClientDataJson = [| 0xffuy |] }; { damaged with ClientDataJson = Encoding.UTF8.GetBytes "[]" } ] do
        Assert.Equal("client_data", code (checkPasskey origin [ kept ] text broken))
    Assert.Equal("authenticator_data", code (checkPasskey origin [ kept ] text { damaged with AuthenticatorData = Array.zeroCreate 36 }))

[<Fact>]
let ``the counter of a passkey must grow once it counts`` () =
    let key = SoftwarePasskey(-7, nobody)
    let kept = added key good
    let text = signedText "n1" subject
    let sign (k: Passkey) (count: uint32) = checkPasskey origin [ k ] text (key.Sign(challenge text, { good with Count = count }))
    match sign kept 5u with
    | Ok k ->
        Assert.Equal(5u, k.SignCount)
        for count in [ 0u; 4u; 5u ] do Assert.Equal("sign_count", code (sign k count))
        Assert.Equal("ok", code (sign k 6u))
    | Error e -> failwith (codeOf e)

[<Fact>]
let ``a passkey counts when it is bound to this computer or kept by Apple Passwords`` () =
    let make (aaguid: string) (flags: byte) =
        let key, wanted = SoftwarePasskey(-7, aaguid), RandomNumberGenerator.GetBytes 32
        key, checkNewPasskey origin wanted (key.Create(wanted, { good with Flags = flags }))
    for aaguid in [ apple; "dd4ec289-e01d-41c9-bb89-70fa845d4bf2" ] do
        match make aaguid 0x1duy with
        | key, Ok k ->
            Assert.Equal((true, "Apple Passwords"), (k.Synced, storeName k.Aaguid))
            let text = signedText "n1" subject
            Assert.Equal("ok", code (checkPasskey origin [ k ] text (key.Sign(challenge text, { good with Flags = 0x1duy }))))
        | _, Error e -> failwith (codeOf e)
    for aaguid in [ google; nobody; "11111111-2222-3333-4444-555555555555" ] do
        let _, r = make aaguid 0x0duy
        Assert.Equal("synced_key", code r)
        match r with Error e -> Assert.Contains("Safari", textOf e) | Ok _ -> ()
    Assert.Contains("Google Password Manager", textOf (SyncedKey(storeName google)))
    Assert.Equal("ok", code (snd (make google 0x05uy)))

[<Fact>]
let ``a new passkey is refused when the page, the request, the person or the key is not right`` () =
    let key = SoftwarePasskey(-7, nobody)
    let wanted = RandomNumberGenerator.GetBytes 32
    let check (c: Claim) = code (checkNewPasskey origin wanted (key.Create(wanted, c)))
    for c, name in
        [ { good with Type = Some "webauthn.get" }, "type"
          { good with Challenge = Some(RandomNumberGenerator.GetBytes 32) }, "challenge"
          { good with Origin = "http://localhost:1" }, "origin"
          { good with Site = "example.com" }, "site"
          { good with Flags = 0x01uy }, "not_verified" ] do
        Assert.Equal(name, check c)
    let made = key.Create(wanted, good)
    Assert.Equal("credential_id", code (checkNewPasskey origin wanted { made with Id = "x" }))
    Assert.Equal("public_key", code (checkNewPasskey origin wanted { made with Algorithm = -8 }))
    Assert.Equal("public_key", code (checkNewPasskey origin wanted { made with PublicKey = [| 1uy; 2uy |] }))
    use small = RSA.Create 1024
    Assert.Equal("public_key", code (checkNewPasskey origin wanted { made with Algorithm = -257; PublicKey = small.ExportSubjectPublicKeyInfo() }))

// ---------------------------------------------------------------------------
// SSH keys
// ---------------------------------------------------------------------------

let private publicLine (kind: string) =
    let str (b: byte[]) = [| 0uy; 0uy; 0uy; byte b.Length; yield! b |]
    kind + " " + Convert.ToBase64String [| yield! str (Encoding.ASCII.GetBytes kind); yield! str (Array.create 32 7uy) |]

[<Fact>]
let ``the public key of a file is taken only when it is one key that can sign`` () =
    match parseSshPublic (publicLine "ssh-ed25519" + " me@example\n") with
    | Ok k ->
        Assert.Equal("ssh-ed25519", k.Type)
        Assert.StartsWith("SHA256:", sshFingerprint k)
    | Error e -> failwith e
    let line = publicLine "ssh-ed25519"
    for bad in [ ""; "hello"; line + "\n" + line; publicLine "ssh-dss"; publicLine "ssh-ed25519-cert-v01@openssh.com"; "ssh-ed25519 !!"; line.Replace("ssh-ed25519 ", "ssh-rsa "); "command=\"x\" " + line ] do
        Assert.True(Result.isError (parseSshPublic bad), bad)

[<Fact>]
let ``the file of a private key says whether a passphrase locks it`` () =
    let openSsh (cipher: string) =
        let body = [| yield! Encoding.ASCII.GetBytes "openssh-key-v1\000"; yield! [| 0uy; 0uy; 0uy; byte cipher.Length |]; yield! Encoding.ASCII.GetBytes cipher; yield! Array.zeroCreate 60 |]
        "-----BEGIN OPENSSH " + "PRIVATE KEY-----\n" + Convert.ToBase64String(body, Base64FormattingOptions.InsertLineBreaks) + "\n-----END OPENSSH " + "PRIVATE KEY-----\n"
    Assert.Equal(Encrypted, privateKeyFile (openSsh "aes256-ctr"))
    Assert.Equal(OpenKey, privateKeyFile (openSsh "none"))
    let pem (kind: string) (more: string) = "-----BEGIN " + kind + "PRIVATE KEY-----\n" + more + "AAAA\n-----END " + kind + "PRIVATE KEY-----\n"
    Assert.Equal(Encrypted, privateKeyFile (pem "ENCRYPTED " ""))
    Assert.Equal(Encrypted, privateKeyFile (pem "RSA " "Proc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00\n\n"))
    Assert.Equal(OpenKey, privateKeyFile (pem "RSA " ""))
    Assert.Equal(OpenKey, privateKeyFile (pem "" ""))
    for no in [ ""; "text"; publicLine "ssh-ed25519"; "-----BEGIN OPENSSH " + "PRIVATE KEY-----\nAAAA\n" ] do Assert.Equal(NotAKey, privateKeyFile no)

[<Fact>]
let ``the proof kept with a record comes back as it was`` () =
    let s = { Way = "ssh_key"; Key = "laptop"; PublicKey = publicLine "ssh-ed25519"; Text = signedText "n1" subject; Signature = "sig" }
    Assert.Equal(Some s, ofJson (JsonNode.Parse((toJson s).ToJsonString()).AsObject()))
    Assert.Equal(None, ofJson (JsonObject()))
