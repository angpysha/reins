module Agentic.Tool.SshKeys

// Spec 022, FR-021: signing with an SSH key, through `ssh-keygen`. Never through an agent (a key that is unlocked there signs
// for every program without asking) and never with an askpass program: only the terminal gives the passphrase. On a Mac a key
// in the Secure Enclave counts too, while the system lists it as protected by Touch ID.

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text

/// The programs; tests put stand-ins here. No setting and no environment variable names them: an agent could write one.
type Programs =
    { /// The `ssh-keygen` of the system.
      SshKeygen: string option
      /// The first `ssh-keygen` of the PATH: Apple's own cannot use a hardware key on USB.
      SshKeygenOnPath: string option
      /// macOS only.
      ScAuth: string option
      Library: string }

let real () : Programs =
    let existing (p: string) = if File.Exists p then Some p else None
    let onPath = Tools.resolveExecutable "ssh-keygen"
    let ofSystem =
        if OperatingSystem.IsWindows() then existing (Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.System, "OpenSSH", "ssh-keygen.exe"))
        else existing "/usr/bin/ssh-keygen"
    { SshKeygen = ofSystem |> Option.orElse onPath
      SshKeygenOnPath = onPath
      ScAuth = if OperatingSystem.IsMacOS() then existing "/usr/sbin/sc_auth" else None
      Library = "/usr/lib/ssh-keychain.dylib" }

/// The label of the key `reins` makes in the Secure Enclave.
let enclaveLabel = "reins-answers"

let private useOther = "add a key with a passphrase instead: ssh-keygen -t ed25519 -f FILE, then reins key add ssh FILE.pub"

/// Runs a program in the terminal of this one, so that it can ask the human. Error: it could not be started. `quiet`: a check that
/// asks nobody; its messages would look like errors.
let private runAs (quiet: bool) (exe: string) (args: string list) (provider: string option) (cwd: string option) (input: string option) (keepOutput: bool) : Result<int * string, string> =
    try
        let psi = ProcessStartInfo(exe, UseShellExecute = false, RedirectStandardOutput = keepOutput, RedirectStandardInput = input.IsSome, RedirectStandardError = quiet)
        for a in args do psi.ArgumentList.Add a
        if keepOutput then psi.StandardOutputEncoding <- UTF8Encoding false
        if input.IsSome then psi.StandardInputEncoding <- UTF8Encoding false
        cwd |> Option.iter (fun d -> psi.WorkingDirectory <- d)
        // no SSH_ variable of the caller: they name an agent, a program that answers for the human, and libraries and helpers
        // (SSH_SK_PROVIDER, SSH_SK_HELPER, SSH_PKCS11_HELPER) that ssh-keygen would load or start
        for name in List.ofSeq psi.Environment.Keys do
            if name.StartsWith("SSH_", StringComparison.OrdinalIgnoreCase) || name = "DISPLAY" || name = "WAYLAND_DISPLAY" then psi.Environment.Remove name |> ignore
        psi.Environment["SSH_ASKPASS_REQUIRE"] <- "never"
        provider |> Option.iter (fun p -> psi.Environment["SSH_SK_PROVIDER"] <- p)
        match Process.Start psi with
        | null -> Error $"{exe} did not start"
        | started ->
            use p = started
            if quiet then p.ErrorDataReceived.Add ignore; p.BeginErrorReadLine()
            input |> Option.iter (fun text ->
                try
                    p.StandardInput.Write text
                    p.StandardInput.Close()
                with :? IOException -> ()) // it ended without reading
            let out = if keepOutput then p.StandardOutput.ReadToEnd() else ""
            p.WaitForExit()
            Ok(p.ExitCode, out)
    with ex -> Error $"{exe}: {ex.Message}"

let private run = runAs false

// ---------------------------------------------------------------------------
// The identities of the Secure Enclave
// ---------------------------------------------------------------------------

type Identity = { Hash: string; Protection: string; Label: string }

/// The rows of `sc_auth list-ctk-identities`: key type, hash, protection, label, and more that is not read.
let parseIdentities (output: string) : Identity list =
    [ for line in output.Split '\n' do
          match line.Split([| ' '; '\t'; '\r' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList with
          | kind :: hash :: protection :: label :: _ when kind.StartsWith("p-", StringComparison.Ordinal) -> { Hash = hash; Protection = protection; Label = label }
          | _ -> () ]

let private identities (programs: Programs) (more: string list) : Result<Identity list, string> =
    match programs.ScAuth with
    | None -> Error "keys with Touch ID exist on macOS only"
    | Some exe ->
        match run exe ("list-ctk-identities" :: more) None None None true with
        | Ok(0, out) -> Ok(parseIdentities out)
        | Ok(code, _) -> Error $"sc_auth list-ctk-identities ended with {code}"
        | Error e -> Error e

/// Why the system does not say now that this key wants Touch ID, else None.
let private enclaveProblem (programs: Programs) (hash: string) : string option =
    match identities programs [] with
    | Error e -> Some e
    | Ok rows ->
        match rows |> List.filter (fun r -> r.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)) with
        | [ { Protection = "bio" } ] when File.Exists programs.Library -> None
        | [ { Protection = "bio" } ] -> Some $"{programs.Library} is not there"
        | [ r ] -> Some $"the system lists the key with the protection '{r.Protection}' and not with Touch ID"
        | _ -> Some "the key is not in the Secure Enclave of this Mac any more"

/// Takes the key with our label, or makes one, and gets its files into `folder`, which must be empty. `sc_auth` says 0 also
/// when it made nothing (with the lid closed), so only the list counts.
let touchIdKey (programs: Programs) (say: string -> unit) (folder: string) : Result<Keys.SshKey, string> =
    let ours () = identities programs [] |> Result.map (List.filter (fun r -> r.Label = enclaveLabel))
    let made () =
        match ours () with
        | Ok [] ->
            say $"Making the key {enclaveLabel} in the Secure Enclave of this Mac."
            match run programs.ScAuth.Value [ "create-ctk-identity"; "-l"; enclaveLabel; "-k"; "p-256-ne"; "-t"; "bio" ] None None None false with
            | Error e -> Error e
            | Ok _ -> ours ()
        | found -> found
    match programs.SshKeygen, made () with
    | _, Error e -> Error $"{e}; {useOther}"
    | None, _ -> Error "ssh-keygen is not on this computer"
    | _, Ok [] -> Error $"the Mac made no key: Touch ID cannot be used now (with the lid closed there is none). Open the lid and try again, or {useOther}"
    | _, Ok(_ :: _ :: _ as rows) ->
        let hashes = String.Join(", ", rows |> List.map (fun r -> r.Hash))
        Error $"there are several keys named {enclaveLabel} ({hashes}). Delete the ones that are not yours: sc_auth delete-ctk-identity -h HASH"
    | _, Ok [ row ] when row.Protection <> "bio" ->
        Error $"the key {enclaveLabel} in the Secure Enclave does not want Touch ID (protection '{row.Protection}'), so any program can use it. Delete it: sc_auth delete-ctk-identity -h {row.Hash}"
    | Some keygen, Ok [ row ] ->
        match Registry.userStateProblem folder with
        | Some p -> Error p
        | None ->
        Registry.writeUserState (Path.Combine(folder, "README")) "The files of the SSH key with Touch ID. They hold no secret: that is in the Secure Enclave.\n" |> ignore
        say "Getting the files of the key; they hold no secret. If it asks for a PIN, press Enter."
        match run keygen [ "-K"; "-w"; programs.Library; "-N"; "" ] None (Some folder) None false with
        | Error e -> Error e
        | Ok(code, _) ->
            // every key of the Secure Enclave comes out: ours is the one the list names
            let sshHashes = identities programs [ "-t"; "ssh" ] |> Result.map (List.filter (fun r -> r.Label = enclaveLabel) >> List.map (fun r -> r.Hash)) |> Result.defaultValue []
            let isOurs (k: Proof.SshPublic) =
                List.contains (Proof.sshFingerprint k) sshHashes
                || (Proof.sshPoint k |> Option.exists (fun point -> Convert.ToHexString(SHA1.HashData point).Equals(row.Hash, StringComparison.OrdinalIgnoreCase)))
            let files =
                [ for pub in Directory.GetFiles(folder, "*.pub") do
                      match Proof.parseSshPublic (File.ReadAllText pub) with
                      | Ok k -> pub.Substring(0, pub.Length - 4), k
                      | Error _ -> () ]
            let mine, others = files |> List.partition (fun (_, k) -> isOurs k)
            for file, _ in others do
                for f in [ file; file + ".pub" ] do Registry.deleteUserState f |> ignore
            match mine with
            | [ file, key ] when File.Exists file -> Ok { Public = key; File = file; Enclave = Some row.Hash }
            | _ -> Error $"ssh-keygen -K (exit {code}) gave {files.Length} key(s), and none is the key {row.Hash} of the Secure Enclave; {useOther}"

/// Deletes one key from the Secure Enclave, and only that.
let deleteEnclaveKey (programs: Programs) (hash: string) : Result<unit, string> =
    match programs.ScAuth with
    | None -> Error "sc_auth is not on this computer"
    | Some exe ->
        match run exe [ "delete-ctk-identity"; "-h"; hash ] None None None false with
        | Error e -> Error e
        | Ok _ ->
            match identities programs [] with
            | Ok rows when rows |> List.exists (fun r -> r.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)) -> Error $"the Mac still lists the key {hash}"
            | Ok _ -> Ok()
            | Error e -> Error e

// ---------------------------------------------------------------------------
// Keys in a file
// ---------------------------------------------------------------------------

/// Why the private key in `file` cannot sign for the human, else None.
let private fileProblem (programs: Programs) (file: string) : string option =
    if not (File.Exists file) then Some $"the private key {file} is not there"
    else
        match (try Ok(Proof.privateKeyFile (File.ReadAllText file)) with ex -> Error ex.Message) with
        | Error e -> Some $"{file} cannot be read: {e}"
        | Ok Proof.NotAKey -> Some $"{file} is no private SSH key"
        | Ok Proof.OpenKey -> Some $"the private key {file} has no passphrase, so any program can sign with it. Give it one: ssh-keygen -p -f {file}"
        | Ok Proof.Encrypted ->
            match programs.SshKeygen with
            | None -> Some "ssh-keygen is not on this computer"
            | Some exe ->
                match runAs true exe [ "-y"; "-P"; ""; "-f"; file ] None None (Some "") true with
                | Ok(0, _) -> Some $"the private key {file} opens with an empty passphrase, so any program can sign with it. Give it another one: ssh-keygen -p -f {file}"
                | Ok _ -> None
                | Error e -> Some e

/// Why this key cannot sign now, else None. Asked before every signature: a passphrase can be taken off a file later.
let problem (programs: Programs) (key: Keys.SshKey) : string option =
    match key.Enclave with
    | Some hash -> enclaveProblem programs hash
    | None -> fileProblem programs key.File

/// The signature under `text`, armored. `ssh-keygen` itself asks the human, in the terminal or with Touch ID.
let sign (programs: Programs) (key: Keys.SshKey) (text: string) : Result<string, string> =
    match problem programs key with
    | Some why -> Error why
    | None ->
        let hardware = key.Enclave.IsNone && Proof.isHardwareType key.Public.Type
        match (if hardware then programs.SshKeygenOnPath |> Option.orElse programs.SshKeygen else programs.SshKeygen) with
        | None -> Error "ssh-keygen is not on this computer"
        | Some exe ->
            let provider = if key.Enclave.IsSome then Some programs.Library else None
            match run exe [ "-Y"; "sign"; "-f"; key.File; "-n"; Proof.sshNamespace ] provider None (Some text) true with
            | Error e -> Error e
            | Ok(0, signature) when signature.Trim() <> "" -> Ok signature
            | Ok(code, _) -> Error $"ssh-keygen made no signature (exit {code})"

/// `ssh-keygen -Y verify` with this one key allowed. Error: it was not checked.
let check (programs: Programs) (key: Proof.SshPublic) (text: string) (signature: string) : Result<bool, string> =
    match programs.SshKeygen with
    | None -> Error "there is no ssh-keygen on this computer"
    | Some exe ->
        let folder = Path.Combine(Registry.userRunsDirectory (), "signing", Guid.NewGuid().ToString "N")
        try
            let allowed, armored = Path.Combine(folder, "allowed"), Path.Combine(folder, "answer.sig")
            let written =
                Registry.writeUserState allowed $"human namespaces=\"{Proof.sshNamespace}\" {Proof.sshLine key}\n"
                |> Result.bind (fun () -> Registry.writeUserState armored signature)
            match written with
            | Error e -> Error e
            | Ok() ->
                match runAs true exe [ "-Y"; "verify"; "-f"; allowed; "-I"; "human"; "-n"; Proof.sshNamespace; "-s"; armored ] None None (Some text) true with
                // it says 255 when the signature does not hold; 128 to 254, or a negative code on Windows, is a signal or a crash
                | Ok(code, _) when code < 0 || (code > 127 && code < 255) -> Error $"ssh-keygen did not run to its end (exit {code})"
                | Ok(code, _) -> Ok(code = 0)
                | Error e -> Error e
        finally
            Registry.deleteUserStateTree folder

let verify (programs: Programs) (key: Proof.SshPublic) (text: string) (signature: string) : bool = check programs key text signature = Ok true
