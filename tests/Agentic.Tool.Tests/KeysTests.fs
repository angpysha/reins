module Agentic.Tool.Tests.KeysTests

// Spec 022, FR-021 to FR-024 and FR-026: the list of keys, `reins key`, and signing through `ssh-keygen`. The keys are made in a
// temporary folder, the state of the user is redirected, and `sc_auth` is a stand-in: nothing here reaches the keychain, the
// agent or the ~/.ssh of the person. A stand-in for `ssh-keygen` types the passphrase.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.ProofTests

let private now = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)

let private passphrase = "open sesame"

let private exec (exe: string) (args: string list) : string =
    let psi = ProcessStartInfo(exe, RedirectStandardOutput = true, RedirectStandardError = true)
    for a in args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let out = p.StandardOutput.ReadToEnd()
    let err = p.StandardError.ReadToEnd()
    p.WaitForExit()
    if p.ExitCode <> 0 then failwith $"{exe}: {err}"
    out

let private script (path: string) (text: string) : string =
    File.WriteAllText(path, "#!/bin/sh\n" + text)
    File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    path

/// `ssh-keygen` with a human beside it who knows the passphrase. It fails when an agent or an askpass program could answer.
let private keygenOf (root: string) : string =
    script (Path.Combine(root, "ssh-keygen")) $"""real=/usr/bin/ssh-keygen
echo "$*" >> "{root}/calls"
if [ "$1" = "-K" ]; then
  [ -f "{root}/enclave" ] || exit 1
  for n in 1 2; do cp "{root}/enclave$n" "id_ecdsa_sk_rk$n"; cp "{root}/enclave$n.pub" "id_ecdsa_sk_rk$n.pub"; done
  exit 0
fi
if [ "$1 $2" = "-Y sign" ]; then
  [ -z "$SSH_AUTH_SOCK$SSH_ASKPASS$DISPLAY" ] && [ "$SSH_ASKPASS_REQUIRE" = never ] || exit 9
  env | grep '^SSH_' | cut -d= -f1 | sort > "{root}/env"
  [ -f "{root}/refuse" ] && exit 1
  if [ -s "{root}/wrong" ]; then sed -i.old 1d "{root}/wrong"; exit 1; fi
  case "$4" in */id_ecdsa_sk_rk*) [ "$SSH_SK_PROVIDER" = "{root}/library" ] || exit 8;; esac
  cp "$4" "{root}/opened"; chmod 600 "{root}/opened"
  $real -q -p -P "{passphrase}" -N "" -f "{root}/opened" >/dev/null 2>&1
  $real -Y sign -f "{root}/opened" -n "$6" 2>/dev/null; code=$?; rm -f "{root}/opened"; exit $code
fi
exec $real "$@" 2>/dev/null
"""

/// `sc_auth` with one key of somebody else, and ours once it is made. `clamshell`: it makes none and says 0, as the real one.
let private scAuthOf (root: string) : string =
    script (Path.Combine(root, "sc_auth")) $"""echo "$*" >> "{root}/calls"
case "$1" in
list-ctk-identities)
  echo "Key Type Public Key Hash Prot Label Common Name Email Address Valid To Valid"
  if [ "$3" = "ssh" ]; then
    echo "p-256-ne $(/usr/bin/ssh-keygen -l -f "{root}/enclave1.pub" | cut -d' ' -f2) none other other 01.01.30, 10:00 YES"
    [ -f "{root}/enclave" ] && echo "p-256-ne $(/usr/bin/ssh-keygen -l -f "{root}/enclave2.pub" | cut -d' ' -f2) $(cat "{root}/enclave") reins-answers reins-answers 01.01.30, 10:00 YES"
  else
    echo "p-256-ne 00000000000000000000000000000000000000AA none other other 01.01.30, 10:00 YES"
    [ -f "{root}/enclave" ] && echo "p-256-ne 00000000000000000000000000000000000000BB $(cat "{root}/enclave") reins-answers reins-answers 01.01.30, 10:00 YES"
  fi; exit 0;;
create-ctk-identity) [ -f "{root}/clamshell" ] || echo "$7" > "{root}/enclave"; exit 0;;
delete-ctk-identity) [ "$3" = 00000000000000000000000000000000000000BB ] && rm "{root}/enclave"; exit 0;;
esac
exit 1
"""

/// The port the page of `reins key` gets in these tests; the real one is another one each time.
let pagePort = 51234

/// The programs of a computer whose human answers what `ask` gives.
type Desk(root: string) =
    let said = ResizeArray<string>()
    member val Now = now with get, set
    member val Answers: string list = [] with get, set
    member val There = true with get, set
    member val ScAuth = true with get, set
    member val Page: (KeyDesk.Desk -> unit) = (fun _ -> failwith "no page in this test") with get, set
    member _.Said = String.Join("\n", said)
    member me.At: Signing.At =
        { Programs =
            { SshKeygen = Some(Path.Combine(root, "ssh-keygen"))
              SshKeygenOnPath = Some(Path.Combine(root, "ssh-keygen"))
              ScAuth = if me.ScAuth then Some(Path.Combine(root, "sc_auth")) else None
              Library = Path.Combine(root, "library") }
          Terminal =
            { IsThere = (fun () -> me.There)
              Say = said.Add
              Ask =
                (fun question ->
                    said.Add question
                    match me.Answers with
                    | a :: rest ->
                        me.Answers <- rest
                        a
                    | [] -> failwith $"not expected: {question}") }
          Now = (fun () -> me.Now) }
    member me.Key(args: string list) : int * string * string =
        let out, err = new StringWriter(), new StringWriter()
        let mutable open' = None
        let code =
            KeyCli.runWith
                { At = me.At; Out = out; Err = err; Computer = "studio"
                  Serve = (fun desk -> open' <- Some desk; Ok(pagePort, fun () -> open' <- None))
                  Pause = (fun () -> match open' with Some d -> me.Page d | None -> failwith "the page is closed") }
                root args
        code, out.ToString(), err.ToString()

[<Literal>]
let noKeys = "the stand-ins for the programs of the keys do not run on Windows"

/// A temporary folder with the programs and a state of its own. Not on Windows, where the stand-ins cannot run.
let withDesk (f: string -> Desk -> unit) =
    if not (OperatingSystem.IsWindows()) then
        let root = PathSafety.realPath (Directory.CreateTempSubdirectory("reins-keys-").FullName)
        try
            keygenOf root |> ignore
            scAuthOf root |> ignore
            File.WriteAllText(Path.Combine(root, "library"), "")
            for n in 1..2 do exec "/usr/bin/ssh-keygen" [ "-q"; "-t"; "ecdsa"; "-N"; ""; "-C"; "ssh:"; "-f"; Path.Combine(root, $"enclave{n}") ] |> ignore
            Registry.withStateDirectory (Path.Combine(root, "state")) (fun () -> f root (Desk root))
        finally TestHelpers.deleteTree root

let private answerWith at name subject still = Signing.answer at name subject still |> Result.map fst

let makeKey (root: string) (name: string) (secret: string) : string =
    let file = Path.Combine(root, name)
    exec "/usr/bin/ssh-keygen" [ "-q"; "-t"; "ed25519"; "-N"; secret; "-C"; "me"; "-f"; file ] |> ignore
    file + ".pub"

let private store () = match Keys.read () with Ok s -> s | Error e -> failwith e
let private names () = (store ()).Keys |> List.map (fun k -> k.Name)
let private events () = (store ()).Events |> List.map (fun e -> e.What, e.Name, e.By)

let ok (result: int * string * string) : string =
    match result with
    | 0, out, _ -> out
    | code, out, err -> failwith $"{code}: {out}{err}"

let private refused (part: string) (result: int * string * string) =
    let code, out, err = result
    Assert.Equal(1, code)
    Assert.Equal("", out)
    Assert.Contains(part, err)

// ---------------------------------------------------------------------------
// SSH keys with a passphrase
// ---------------------------------------------------------------------------

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``the first key needs no signature, a further one and a removal need one by a key that is there`` () =
    withDesk (fun root desk ->
        let first, second = makeKey root "first" passphrase, makeKey root "second" passphrase
        let out = ok (desk.Key [ "add"; "ssh"; first ])
        Assert.Contains("It is the first key", out)
        Assert.Contains("add ssh_key first SHA256:", desk.Said)
        ok (desk.Key [ "add"; "ssh"; second; "--name"; "laptop" ]) |> ignore
        Assert.Equal<string list>([ "first"; "laptop" ], names ())
        refused "in the list already, as laptop" (desk.Key [ "add"; "ssh"; second ])
        // the human does not give the passphrase: nothing changes
        File.WriteAllText(Path.Combine(root, "refuse"), "")
        refused "no signature" (desk.Key [ "add"; "ssh"; makeKey root "third" passphrase ])
        refused "no signature" (desk.Key [ "remove"; "first" ])
        File.Delete(Path.Combine(root, "refuse"))
        ok (desk.Key [ "remove"; "first"; "--key"; "laptop" ]) |> ignore
        Assert.Equal<string list>([ "laptop" ], names ())
        Assert.Equal<(string * string * string) list>([ "added", "first", ""; "added", "laptop", "first"; "removed", "first", "laptop" ], events ())
        refused "there is no key nobody" (desk.Key [ "remove"; "nobody" ])
        Assert.Empty(Directory.GetDirectories(Path.Combine(Registry.userRunsDirectory (), "signing"))))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a private key that opens without a passphrase is refused when it is added and at every signature`` () =
    withDesk (fun root desk ->
        refused "has no passphrase" (desk.Key [ "add"; "ssh"; makeKey root "open" "" ])
        refused "ends with .pub" (desk.Key [ "add"; "ssh"; Path.Combine(root, "open") ])
        refused "is not there" (desk.Key [ "add"; "ssh"; "none.pub" ])
        let pub = makeKey root "mine" passphrase
        let hidden = Path.Combine(root, "mine")
        File.Move(hidden, hidden + ".away")
        refused "is not there" (desk.Key [ "add"; "ssh"; pub ])
        File.Copy(pub, hidden)
        refused "is no private SSH key" (desk.Key [ "add"; "ssh"; pub ])
        File.Move(hidden + ".away", hidden, true)
        ok (desk.Key [ "add"; "ssh"; pub ]) |> ignore
        exec "/usr/bin/ssh-keygen" [ "-q"; "-p"; "-P"; passphrase; "-N"; ""; "-f"; hidden ] |> ignore
        match answerWith desk.At None subject (fun () -> Ok subject) with
        | Error e -> Assert.Contains("has no passphrase", e)
        | Ok _ -> failwith "signed with an open key"
        Assert.Contains("has no passphrase", (match answerWith desk.At (Some "mine") subject (fun () -> Ok subject) with Error e -> e | Ok _ -> "")))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a wrong passphrase is asked for again, three times in all, and the answer is not lost`` () =
    withDesk (fun root desk ->
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        let signs () = File.ReadAllLines(Path.Combine(root, "calls")) |> Array.filter (fun c -> c.StartsWith "-Y sign") |> Array.length
        let sign (wrong: int) =
            File.WriteAllText(Path.Combine(root, "wrong"), String.replicate wrong "x\n")
            let before = signs ()
            let r = answerWith desk.At None subject (fun () -> Ok subject)
            r, signs () - before
        let good, tries = sign 2
        Assert.Equal((true, 3), (good.IsOk, tries))
        Assert.Contains("mine did not sign: ssh-keygen made no signature (exit 1). Try again (2 of 3), or Ctrl+C to stop.", desk.Said)
        let bad, tries = sign 3
        Assert.Equal((true, 3), (bad.IsError, tries))
        // the text is shown once, not for every try
        Assert.Equal(4, desk.Said.Split "reins answer, version 1" |> Array.length)
        // a key without a passphrase to mistype is asked once: the lid is closed, or the human said no
        File.Delete(Path.Combine(root, "wrong"))
        ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
        File.WriteAllText(Path.Combine(root, "wrong"), "x\n")
        let before = signs ()
        Assert.True((answerWith desk.At (Some "touch-id") subject (fun () -> Ok subject)).IsError)
        Assert.Equal(before + 1, signs ()))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``after the last wrong passphrase it says what to do when it is forgotten`` () =
    withDesk (fun root desk ->
        let wrong (n: int) = File.WriteAllText(Path.Combine(root, "wrong"), String.replicate n "x\n")
        let why (key: string option) =
            wrong 9
            let r = answerWith desk.At key subject (fun () -> Ok subject)
            File.Delete(Path.Combine(root, "wrong"))
            match r with Error e -> e | Ok _ -> failwith "signed"
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        // no other key: only a new start is left
        let e = why None
        Assert.StartsWith("ssh-keygen made no signature (exit 1)", e)
        Assert.Contains("If you forgot the passphrase of mine: nobody can read it back, and no other key is in the list. reins key reset takes all keys off the list", e)
        Assert.Contains("what you signed before stays valid", e)
        Assert.DoesNotContain("--key", e)
        Assert.DoesNotContain("sc_auth", e)
        // a mistyped one that is right in the end says nothing of it
        wrong 2
        Assert.True((answerWith desk.At None subject (fun () -> Ok subject)).IsOk)
        Assert.DoesNotContain("forgot", desk.Said)
        // a change of the keys says it too
        wrong 9
        refused "reins key reset" (desk.Key [ "remove"; "mine" ])
        File.Delete(Path.Combine(root, "wrong"))
        // with another key: that one, by its name
        ok (desk.Key [ "add"; "ssh"; makeKey root "laptop" passphrase ]) |> ignore
        let e = why (Some "mine")
        Assert.Contains("If you forgot the passphrase of mine: sign with another key, --key laptop", e)
        Assert.DoesNotContain("reset", e)
        // both were tried
        let e = why None
        Assert.Contains("If you forgot the passphrases of mine and laptop:", e)
        Assert.Contains("reins key reset", e)
        ok (desk.Key [ "remove"; "laptop" ]) |> ignore
        // the key with Touch ID cannot sign now, but it is the other one
        ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
        File.WriteAllText(Path.Combine(root, "enclave"), "none")
        let e = why None
        Assert.Contains("--key touch-id (it cannot sign now:", e)
        Assert.Contains("If touch-id is lost too, reins key reset takes all keys off the list", e)
        Assert.Contains("touch-id then stays in the Secure Enclave of this Mac; delete it with sc_auth delete-ctk-identity -h 00000000000000000000000000000000000000BB", e))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a key that only did not sign just now is tried again before anything is reset`` () =
    withDesk (fun root desk ->
        /// `wrong`: so many tries fail, one line each; a key with Touch ID has one.
        let why (wrong: int) (args: string list option) =
            File.WriteAllText(Path.Combine(root, "wrong"), String.replicate wrong "x\n")
            let said =
                match args with
                | Some args -> let _, _, e = desk.Key args in e
                | None -> match answerWith desk.At None subject (fun () -> Ok subject) with Error e -> e | Ok _ -> failwith "signed"
            File.Delete(Path.Combine(root, "wrong"))
            said
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
        // the passphrase three times, and then no finger
        for e in [ why 4 None; why 4 (Some [ "remove"; "mine" ]) ] do
            Assert.Contains("If you forgot the passphrase of mine: touch-id did not sign just now; try it again with --key touch-id", e)
            Assert.DoesNotContain("reset", e)
            Assert.DoesNotContain("sc_auth", e)
            Assert.DoesNotContain("no other key", e)
        // both passphrases are forgotten, and the third key is still a way
        ok (desk.Key [ "add"; "ssh"; makeKey root "laptop" passphrase ]) |> ignore
        let e = why 7 None
        Assert.Contains("If you forgot the passphrases of mine and laptop: touch-id did not sign just now; try it again with --key touch-id", e)
        Assert.DoesNotContain("reset", e))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a forgotten passphrase of a key that is being added needs another key file`` () =
    withDesk (fun root desk ->
        File.WriteAllText(Path.Combine(root, "wrong"), "x\nx\nx\n")
        refused "If you forgot the passphrase of mine: it is not in the list yet, so make another key: ssh-keygen -t ed25519 -f FILE" (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``no variable of the caller reaches ssh-keygen`` () =
    withDesk (fun root desk ->
        let names = [ "SSH_SK_PROVIDER"; "SSH_SK_HELPER"; "SSH_PKCS11_HELPER"; "SSH_AUTH_SOCK"; "SSH_ASKPASS_PROMPT" ]
        let before = names |> List.map (fun n -> n, Environment.GetEnvironmentVariable n)
        try
            for n in names do Environment.SetEnvironmentVariable(n, "/tmp/other")
            ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
            Assert.Equal<string[]>([| "SSH_ASKPASS_REQUIRE" |], File.ReadAllLines(Path.Combine(root, "env")))
            ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
            Assert.Equal<string[]>([| "SSH_ASKPASS_REQUIRE"; "SSH_SK_PROVIDER" |], File.ReadAllLines(Path.Combine(root, "env")))
        finally for n, v in before do Environment.SetEnvironmentVariable(n, v))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``what happened to a key names its fingerprint and keeps its public half`` () =
    withDesk (fun root desk ->
        let first, second = makeKey root "first" passphrase, makeKey root "second" passphrase
        let line (file: string) = match Proof.parseSshPublic (File.ReadAllText file) with Ok k -> Proof.sshLine k, Proof.sshFingerprint k | Error e -> failwith e
        ok (desk.Key [ "add"; "ssh"; first ]) |> ignore
        ok (desk.Key [ "add"; "ssh"; second ]) |> ignore
        ok (desk.Key [ "remove"; "first"; "--key"; "second" ]) |> ignore
        let events = (store ()).Events
        Assert.Equal<(string * string) list>([ line first; line second; line first ], events |> List.map (fun e -> e.Public, e.Fingerprint))
        for e in events do Assert.Contains(e.Fingerprint, Keys.eventText e)
        Assert.True(Keys.wasListed (store ()) (fst (line first)))
        Assert.False(Keys.wasListed (store ()) ""))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a key whose public half is not the one it signs with is not stored`` () =
    withDesk (fun root desk ->
        let mine, other = makeKey root "mine" passphrase, makeKey root "other" passphrase
        File.Copy(other, mine, true)
        refused "does not fit the key" (desk.Key [ "add"; "ssh"; mine ])
        Assert.Empty(names ()))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a signed answer holds the text and a signature that ssh-keygen checks again`` () =
    withDesk (fun root desk ->
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        match answerWith desk.At None subject (fun () -> Ok subject) with
        | Error e -> failwith e
        | Ok s ->
            Assert.Equal(("ssh_key", "mine"), (s.Way, s.Key))
            Assert.Contains("  changes 2 src/b.cs\n", s.Text)
            // shown before the passphrase was asked for
            Assert.Contains(s.Text.TrimEnd '\n', desk.Said)
            let key = match Proof.parseSshPublic s.PublicKey with Ok k -> k | Error e -> failwith e
            let verify = SshKeys.verify desk.At.Programs key
            Assert.True(verify s.Text s.Signature)
            Assert.False(verify (s.Text.Replace("changes 2", "approved 2")) s.Signature)
            Assert.False(verify s.Text (s.Signature.Replace("AAAA", "AAAB")))
            let other = match Proof.parseSshPublic (File.ReadAllText(makeKey root "other" passphrase)) with Ok k -> k | Error e -> failwith e
            Assert.False(SshKeys.verify desk.At.Programs other s.Text s.Signature)
            // the same key, but for something else than an answer
            let file = Path.Combine(root, "text")
            File.WriteAllText(file, s.Text)
            exec "/usr/bin/ssh-keygen" [ "-q"; "-p"; "-P"; passphrase; "-N"; ""; "-f"; Path.Combine(root, "mine") ] |> ignore
            exec "/usr/bin/ssh-keygen" [ "-q"; "-Y"; "sign"; "-f"; Path.Combine(root, "mine"); "-n"; "git"; file ] |> ignore
            Assert.False(verify s.Text (File.ReadAllText(file + ".sig"))))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``an answer that changed while the human signed, one with a secret, and one without a terminal are refused`` () =
    withDesk (fun root desk ->
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        let error (r: Result<Proof.Signed, string>) = match r with Error e -> e | Ok _ -> "signed"
        Assert.Contains("changed while you were signing", error (answerWith desk.At None subject (fun () -> Ok { subject with Shown = [] })))
        Assert.Equal("gone", error (answerWith desk.At None subject (fun () -> Error "gone")))
        File.WriteAllText(Path.Combine(root, "calls"), "")
        let token = "ghp_" + String.replicate 4 "aB3dE6gH9"
        Assert.Contains("a secret", error (answerWith desk.At None { subject with Answer = [ "remark: use " + token ] } (fun () -> Ok subject)))
        Assert.DoesNotContain("-Y sign", File.ReadAllText(Path.Combine(root, "calls")))
        desk.There <- false
        Assert.Contains("a terminal of their own", error (answerWith desk.At None subject (fun () -> Ok subject)))
        for args in [ [ "add"; "ssh"; "x.pub" ]; [ "add"; "ssh"; "--touch-id" ]; [ "add"; "passkey" ]; [ "remove"; "mine" ]; [ "reset" ] ] do
            refused "a terminal of their own" (desk.Key args)
        Assert.Contains("mine  ssh_key  SHA256:", ok (desk.Key [ "list" ])))

// ---------------------------------------------------------------------------
// The SSH key with Touch ID
// ---------------------------------------------------------------------------

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``the key with Touch ID is made once, only ours is taken out, and removing deletes only that one`` () =
    withDesk (fun root desk ->
        let calls () = File.ReadAllLines(Path.Combine(root, "calls"))
        ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
        Assert.Contains("create-ctk-identity -l reins-answers -k p-256-ne -t bio", calls ())
        match (store ()).Keys with
        | [ { Name = "touch-id"; Kind = Keys.Ssh s } ] ->
            Assert.Equal(Some "00000000000000000000000000000000000000BB", s.Enclave)
            Assert.Equal(Proof.parseSshPublic (File.ReadAllText(Path.Combine(root, "enclave2.pub"))), Ok s.Public)
            // the files of the other key are gone again
            Assert.Equal<string list>([ "README"; "id_ecdsa_sk_rk2"; "id_ecdsa_sk_rk2.pub" ], Directory.GetFiles(Path.GetDirectoryName s.File) |> Array.map Path.GetFileName |> Array.sort |> Array.toList)
        | other -> failwith $"{other}"
        refused "in the list already" (desk.Key [ "add"; "ssh"; "--touch-id" ])
        Assert.True((answerWith desk.At None subject (fun () -> Ok subject)).IsOk)
        // removed from the list, kept on the Mac; then it is taken again and not made a second time
        desk.Answers <- [ "no" ]
        Assert.Contains("sc_auth delete-ctk-identity -h 00000000000000000000000000000000000000BB", ok (desk.Key [ "remove"; "touch-id" ]))
        ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
        Assert.Equal(1, calls () |> Array.filter (fun c -> c.StartsWith "create-") |> Array.length)
        desk.Answers <- [ "yes" ]
        Assert.Contains("deleted from the Mac", ok (desk.Key [ "remove"; "touch-id" ]))
        Assert.Equal<string list>([ "delete-ctk-identity -h 00000000000000000000000000000000000000BB" ], calls () |> Array.filter (fun c -> c.Contains "delete-") |> Array.toList)
        Assert.Empty(Directory.GetDirectories(Path.Combine(Registry.userRunsDirectory (), "keys"))))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``without Touch ID nothing is stored and the key with a passphrase is named`` () =
    withDesk (fun root desk ->
        File.WriteAllText(Path.Combine(root, "clamshell"), "")
        refused "Open the lid" (desk.Key [ "add"; "ssh"; "--touch-id" ])
        refused "ssh-keygen -t ed25519" (desk.Key [ "add"; "ssh"; "--touch-id" ])
        desk.ScAuth <- false
        refused "macOS only" (desk.Key [ "add"; "ssh"; "--touch-id" ])
        desk.ScAuth <- true
        // one with our name that any program can use
        File.WriteAllText(Path.Combine(root, "enclave"), "none")
        refused "does not want Touch ID" (desk.Key [ "add"; "ssh"; "--touch-id" ])
        Assert.Empty(names ()))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a key of the Secure Enclave counts only while the system lists it with Touch ID, and the next key is asked then`` () =
    withDesk (fun root desk ->
        ok (desk.Key [ "add"; "ssh"; "--touch-id" ]) |> ignore
        let sign (name: string option) = answerWith desk.At name subject (fun () -> Ok subject)
        let error (r: Result<Proof.Signed, string>) = match r with Error e -> e | Ok s -> "signed with " + s.Key
        File.WriteAllText(Path.Combine(root, "enclave"), "none")
        Assert.Contains("not with Touch ID", error (sign None))
        File.Delete(Path.Combine(root, "enclave"))
        Assert.Contains("not in the Secure Enclave", error (sign None))
        File.WriteAllText(Path.Combine(root, "enclave"), "bio")
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        Assert.Equal("signed with touch-id", error (sign None))
        Assert.Equal("signed with mine", error (sign (Some "mine")))
        File.Delete(Path.Combine(root, "enclave"))
        Assert.Equal("signed with mine", error (sign None))
        Assert.Contains("not in the Secure Enclave", error (sign (Some "touch-id")))
        // the file of such a key has no passphrase, so as a key in a file it is refused
        let file = match (store ()).Keys.Head.Kind with Keys.Ssh s -> s | _ -> failwith "no SSH key"
        Assert.Contains("has no passphrase", (SshKeys.problem desk.At.Programs { file with Enclave = None }).Value))

[<Fact>]
let ``the rows of the system are read by their columns`` () =
    let rows = SshKeys.parseIdentities "Key Type Public Key Hash Prot Label Common Name\np-256-ne ABCD bio reins-answers x 1.1.30, 9:00 YES\n\nnonsense\np-256 EF01 none a b\r\n"
    Assert.Equal<(string * string * string) list>([ "ABCD", "bio", "reins-answers"; "EF01", "none", "a" ], rows |> List.map (fun r -> r.Hash, r.Protection, r.Label))

// ---------------------------------------------------------------------------
// Passkeys
// ---------------------------------------------------------------------------

let private json (pairs: (string * JsonNode) list) : JsonObject =
    let o = JsonObject()
    for k, v in pairs do o[k] <- v
    o

let private text (s: string) : JsonNode = JsonValue.Create s

/// What the page does with a request, by a passkey in software.
let private pageWith (key: SoftwarePasskey) (claim: Claim) (desk: KeyDesk.Desk) =
    match (desk.Shown())["request"] with
    | :? JsonObject as r ->
        let wanted = (Proof.ofBase64Url (string r["challenge"])).Value
        let result =
            if string r["kind"] = "add" then
                let c = key.Create(wanted, claim)
                json [ "id", text (string r["id"]); "credential", text c.Id; "algorithm", JsonValue.Create -7; "public_key", text (Proof.base64Url c.PublicKey)
                       "client_data", text (Proof.base64Url c.ClientDataJson); "authenticator_data", text (Proof.base64Url c.AuthenticatorData) ]
            else
                Assert.Equal<byte[]>(Proof.challenge (string r["text"]), wanted)
                let s = key.Sign(wanted, claim)
                json [ "id", text (string r["id"]); "credential", text s.Credential; "client_data", text (Proof.base64Url s.ClientDataJson)
                       "authenticator_data", text (Proof.base64Url s.AuthenticatorData); "signature", text (Proof.base64Url s.Signature) ]
        Assert.True((desk.HandOver result).IsOk)
        // a second result of the same request is told apart
        Assert.True((desk.HandOver result).IsError)
    | _ -> failwith "no request on the page"

let private appleClaim = { good with Flags = 0x1duy; Origin = $"http://localhost:{pagePort}" }

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a passkey is added after the human compared it in the terminal, and it allows the next change`` () =
    withDesk (fun root desk ->
        let key = SoftwarePasskey(-7, apple)
        desk.Page <- pageWith key appleClaim
        desk.Answers <- [ "no" ]
        refused "not added" (desk.Key [ "add"; "passkey" ])
        Assert.Empty(names ())
        desk.Answers <- [ "yes" ]
        let out = ok (desk.Key [ "add"; "passkey" ])
        Assert.Contains("Your dashboard keeps the address http://localhost:8765", out)
        Assert.Contains("Apple Passwords; also on your other devices", out)
        Assert.Contains(Proof.fingerprint key.PublicKey, desk.Said)
        Assert.Contains($"http://localhost:{pagePort}/#/key", desk.Said)
        Assert.Equal(Some 8765, (store ()).Port)
        refused "keeps the address http://localhost:8765" (desk.Key [ "add"; "passkey"; "--port"; "9000" ])
        // the passkey signs for the next key, on the page
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        Assert.Equal<(string * string * string) list>([ "added", "passkey", ""; "added", "mine", "passkey" ], events ())
        // a terminal cannot use it for an answer
        Assert.Contains("a terminal cannot use one", (match answerWith desk.At (Some "passkey") subject (fun () -> Ok subject) with Error e -> e | Ok _ -> ""))
        ok (desk.Key [ "remove"; "passkey"; "--key"; "mine" ]) |> ignore
        Assert.Equal(None, (store ()).Port))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``a passkey that does not count, or a wrong page, adds nothing`` () =
    withDesk (fun _ desk ->
        for key, claim, why in
            [ SoftwarePasskey(-7, google), appleClaim, "Google Password Manager"
              SoftwarePasskey(-7, apple), { appleClaim with Flags = 0x19uy }, "was not verified"
              SoftwarePasskey(-7, apple), { appleClaim with Origin = "http://localhost:8765" }, $"only http://localhost:{pagePort} counts" ] do
            desk.Page <- pageWith key claim
            refused why (desk.Key [ "add"; "passkey" ])
        // nobody comes to the page
        desk.Page <- (fun _ -> desk.Now <- desk.Now.AddMinutes 11.0)
        refused "the time is over" (desk.Key [ "add"; "passkey" ])
        Assert.Empty(names ()))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``another passkey cannot allow a change`` () =
    withDesk (fun root desk ->
        let mine, other = SoftwarePasskey(-7, apple), SoftwarePasskey(-7, apple)
        desk.Page <- pageWith mine appleClaim
        desk.Answers <- [ "yes" ]
        ok (desk.Key [ "add"; "passkey" ]) |> ignore
        desk.Page <- pageWith other appleClaim
        refused "not in the list" (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ])
        refused "not in the list" (desk.Key [ "remove"; "passkey" ])
        Assert.Equal<string list>([ "passkey" ], names ()))

// ---------------------------------------------------------------------------
// The list itself
// ---------------------------------------------------------------------------

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``reset needs the name of the computer, removes all keys, also from a file that cannot be read, and leaves a trace`` () =
    withDesk (fun root desk ->
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        desk.Answers <- [ "other" ]
        refused "nothing was changed" (desk.Key [ "reset" ])
        Assert.Equal<string list>([ "mine" ], names ())
        desk.Answers <- [ "studio" ]
        ok (desk.Key [ "reset" ]) |> ignore
        Assert.Empty(names ())
        Assert.Equal<(string * string * string) list>([ "added", "mine", ""; "reset", "", "" ], events ())
        // a broken list is no empty list: nothing is added without a signature
        File.WriteAllText(Keys.path (), "{ broken")
        refused "cannot be read" (desk.Key [ "add"; "ssh"; Path.Combine(root, "mine.pub") ])
        refused "reins key reset" (desk.Key [ "list" ])
        desk.Answers <- [ "studio" ]
        ok (desk.Key [ "reset" ]) |> ignore
        Assert.Equal<(string * string * string) list>([ "reset", "", "" ], events ()))

[<TestHelpers.NotOnWindowsFact(noKeys)>]
let ``the list as JSON, wrong arguments, and a change by somebody else in the meantime`` () =
    withDesk (fun root desk ->
        Assert.Contains("No key signs your answers yet", ok (desk.Key [ "list" ]))
        let before = store ()
        ok (desk.Key [ "add"; "ssh"; makeKey root "mine" passphrase ]) |> ignore
        let o = JsonNode.Parse(ok (desk.Key [ "list"; "--json" ])).AsObject()
        let key = (o["keys"].AsArray()[0]).AsObject()
        Assert.Equal<string list>([ "name"; "kind"; "added"; "store"; "fingerprint" ], [ for p in key -> p.Key ])
        Assert.Equal("a file with a passphrase", string key["store"])
        for args in [ []; [ "add" ]; [ "add"; "ssh" ]; [ "add"; "ssh"; "a.pub"; "--touch-id" ]; [ "add"; "passkey"; "--port"; "x" ]; [ "add"; "passkey"; "--port"; "80" ]; [ "remove" ]; [ "list"; "--port"; "1" ]; [ "reset"; "--key"; "a" ]; [ "show" ] ] do
            let code, _, err = desk.Key args
            Assert.Equal(2, code)
            Assert.Contains("usage: reins key", err)
        let _, _, err = desk.Key [ "add"; "passkey"; "--port"; "80" ]
        Assert.Contains("a browser leaves port 80 out of the address", err)
        match Keys.addKey now before { (store ()).Keys.Head with Name = "sneaked" } None "" with
        | Error e -> Assert.Contains("changed in the meantime", e)
        | Ok _ -> failwith "added to another list than the one the human saw")

[<Fact>]
let ``a change of the keys is told for 14 days, and a time that makes no sense hides none`` () =
    let at (t: string) : Keys.Event = { At = t; What = "added"; Name = "a"; Kind = "ssh_key"; By = ""; Fingerprint = ""; Public = "" }
    let shown (e: Keys.Event) = not (Keys.recent now { Keys.empty with Events = [ e ] }).IsEmpty
    Assert.True(shown (at "2026-12-11T12:00:00Z"))
    Assert.False(shown (at "2026-12-10T11:59:59Z"))
    Assert.True(shown (at "2027-12-10T00:00:00Z"))
    Assert.True(shown (at "never"))
