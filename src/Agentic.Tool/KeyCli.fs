module Agentic.Tool.KeyCli

// `reins key` (spec 022, FR-022): the keys that sign the human's answers. Everything but the list is the human's, in a
// terminal: the hooks close it to agents, and without a terminal it is refused. The first key needs no signature; every
// further change needs one by a key that is there.

open System
open System.IO
open System.Text.Json.Nodes

let private usage =
    "usage: reins key list [--json]\n"
    + "       reins key add ssh <file.pub> [--name NAME] [--key NAME]\n"
    + "       reins key add ssh --touch-id [--name NAME] [--key NAME]\n"
    + "       reins key add passkey [--name NAME] [--port N] [--key NAME]\n"
    + "       reins key remove <name> [--key NAME]\n"
    + "       reins key reset"

/// What the commands take from their surroundings; tests replace it.
type Around =
    { At: Signing.At
      Out: TextWriter
      Err: TextWriter
      Computer: string
      /// Serves the page with this desk on a free port. Ok: the port, and how to end it.
      Serve: KeyDesk.Desk -> Result<int * (unit -> unit), string>
      /// Between two looks for the result of the page.
      Pause: unit -> unit }

let private subjectOf (change: string) : Proof.Subject =
    { For = "the keys of this user"; Question = ""; Workspace = ""; Session = ""; Run = ""; Answer = [ change ]; Shown = []; Code = [] }

let private newId () = Convert.ToHexString(Security.Cryptography.RandomNumberGenerator.GetBytes 16).ToLowerInvariant()

/// Puts a request on the desk and waits for what the page hands back.
let private byPage (around: Around) (desk: KeyDesk.Desk) (request: KeyDesk.Request) : Result<JsonObject, string> =
    let rec wait () =
        match desk.Result() with
        | Some o -> Ok o
        | None when around.At.Now() > request.Expires -> Error "the time is over and nothing came from the page; start the command again"
        | None ->
            around.Pause()
            wait ()
    desk.Put(Some request)
    try wait () finally desk.Put None

/// A signature by one of these passkeys, made on the page.
let private signOnPage (around: Around) (desk: KeyDesk.Desk) (port: int) (keys: (string * Proof.Passkey) list) (subject: Proof.Subject) : Result<Proof.Passkey, string> =
    let numbers = Proof.Numbers()
    let text = fun n -> Proof.signedText n subject
    let issued = numbers.Issue(around.At.Now(), Signing.life, text)
    let names = String.Join(" or ", keys |> List.map fst)
    around.At.Terminal.Say $"Now sign this with {names} on the page:\n\n{issued.Text}"
    let request: KeyDesk.Request =
        { Id = newId (); Kind = "sign"; Name = names; Text = issued.Text; Challenge = Proof.challenge issued.Text
          Known = keys |> List.map (fun (_, k) -> k.CredentialId); Expires = issued.Expires }
    match byPage around desk request with
    | Error e -> Error e
    | Ok o ->
        numbers.Spend(issued.Number, around.At.Now(), text)
        |> Result.bind (fun i -> Proof.checkPasskey (Keys.origin port) (List.map snd keys) i.Text (KeyDesk.assertionOf o))
        |> Result.mapError Proof.textOf

/// The page belongs to this command alone, also when a dashboard could show it: whoever holds the port writes the page the
/// human reads the fingerprint from. It has another port each time, or a program could wait there: a service worker it left in
/// the browser shows its own page although we hold the addresses. A passkey belongs to localhost, whatever the port.
let private withPage (around: Around) (f: KeyDesk.Desk -> int -> Result<'a, string>) : Result<'a, string> =
    let desk = KeyDesk.Desk around.At.Now
    match around.Serve desk with
    | Error e -> Error e
    | Ok(port, stop) ->
        try
            around.At.Terminal.Say $"Open this page in the browser of this computer: {Keys.origin port}/#/key (Ctrl+C stops)."
            f desk port
        finally stop ()

/// FR-022: a change of the keys needs a signature by one that is there. Ok "": there is none, so this is the first key.
/// `page`: the desk and the port of the page when it is open already.
let private authorise (around: Around) (page: (KeyDesk.Desk * int) option) (store: Keys.Store) (name: string option) (subject: Proof.Subject) : Result<string, string> =
    let passkeys = [ for k in store.Keys do match k.Kind with Keys.Passkey p -> k.Name, p | Keys.Ssh _ -> () ]
    let onPage (keys: (string * Proof.Passkey) list) =
        let sign (d: KeyDesk.Desk) (port: int) =
            signOnPage around d port keys subject
            |> Result.bind (fun used -> Keys.noteCount used |> Result.map (fun _ -> keys |> List.find (fun (_, k) -> k.CredentialId = used.CredentialId) |> fst))
        match page with
        | Some(d, port) -> sign d port
        | None -> withPage around sign
    if store.Keys.IsEmpty then (match name with Some n -> Error $"there is no key {Proof.visible n}" | None -> Ok "")
    else
        around.At.Terminal.Say "A key that is there must allow this change."
        match passkeys |> List.filter (fun (n, _) -> Some n = name) with
        | _ :: _ as chosen -> onPage chosen
        | [] ->
            match Signing.candidates around.At store name with
            | Ok keys -> Signing.tryKeys around.At (Signing.whenForgotten around.At store (fun n -> $"--key {n}")) keys subject (fun () -> Ok subject) |> Result.map (fun s -> s.Key)
            | Error _ when name.IsNone && not passkeys.IsEmpty -> onPage passkeys
            | Error e -> Error $"{e}. When no key is left that can sign: reins key reset"

let private freeName (store: Keys.Store) (given: string option) (proposed: string) : Result<string, string> =
    let taken (n: string) = store.Keys |> List.exists (fun k -> k.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
    match given with
    | Some n when taken n -> Error $"there is a key {n} already; choose another name with --name"
    | Some n -> (match Keys.nameProblem n with Some why -> Error $"--name: {why}" | None -> Ok n)
    | None ->
        let clean = String([| for c in proposed -> if Char.IsAsciiLetterOrDigit c || c = '.' || c = '_' || c = '-' then c else '-' |]).TrimStart('-', '.', '_')
        let clean = if clean = "" then "key" elif clean.Length > 36 then clean.Substring(0, 36) else clean
        Seq.initInfinite (fun i -> if i = 0 then clean else $"{clean}-{i + 1}") |> Seq.find (taken >> not) |> Ok

let private known (store: Keys.Store) (kind: Keys.Kind) : Result<unit, string> =
    match store.Keys |> List.tryFind (fun k -> Keys.fingerprint k.Kind = Keys.fingerprint kind) with
    | Some k -> Error $"this key is in the list already, as {k.Name}"
    | None -> Ok()

let private describe (k: Keys.Key) : string =
    $"{k.Name}  {Keys.kindName k.Kind}  {Keys.fingerprint k.Kind}\n  kept in {Keys.storeText k.Kind}"

let private addedText (k: Keys.Key) : string = $"add {Keys.kindName k.Kind} {k.Name} {Keys.fingerprint k.Kind}"

let private stamp (around: Around) = Keys.stamp(around.At.Now())

let private stored (around: Around) (key: Keys.Key) (by: string) : unit =
    around.Out.WriteLine $"added {describe key}"
    around.Out.WriteLine(if by = "" then "It is the first key, so no other had to allow it." else $"{by} allowed it.")
    around.Out.WriteLine "The change stays in reins queue and on the dashboard for 14 days."

let private addSsh (around: Around) (store: Keys.Store) (ssh: Keys.SshKey) (proposed: string) (given: string option) (keyName: string option) : Result<unit, string> =
    match freeName store given proposed, known store (Keys.Ssh ssh) with
    | Error e, _ | _, Error e -> Error e
    | Ok name, Ok() ->
        let key: Keys.Key = { Name = name; Added = stamp around; Kind = Keys.Ssh ssh }
        let subject = subjectOf (addedText key)
        around.At.Terminal.Say $"New key: {describe key}"
        match SshKeys.problem around.At.Programs ssh with
        | Some why -> Error why
        | None ->
            authorise around None store keyName subject
            |> Result.bind (fun by ->
                around.At.Terminal.Say "The new key signs once, to show that it works."
                Signing.withKey around.At key ssh subject |> Result.map (fun _ -> by))
            |> Result.bind (fun by -> Keys.addKey (around.At.Now()) store key None by |> Result.map (fun _ -> stored around key by))

let private addSshFile (around: Around) (store: Keys.Store) (cwd: string) (file: string) (given: string option) (keyName: string option) : Result<unit, string> =
    let file = Path.GetFullPath(Path.Combine(cwd, file))
    if not (file.EndsWith(".pub", StringComparison.Ordinal)) then Error "name the public key: the file that ends with .pub"
    elif not (File.Exists file) then Error $"{file} is not there"
    else
        match (try Proof.parseSshPublic (File.ReadAllText file) with ex -> Error ex.Message) with
        | Error e -> Error $"{file}: {e}"
        | Ok pub ->
            let ssh: Keys.SshKey = { Public = pub; File = file.Substring(0, file.Length - 4); Enclave = None }
            addSsh around store ssh (Path.GetFileNameWithoutExtension file) given keyName

let private addTouchId (around: Around) (store: Keys.Store) (given: string option) (keyName: string option) : Result<unit, string> =
    if store.Keys |> List.exists (fun k -> match k.Kind with Keys.Ssh { Enclave = Some _ } -> true | _ -> false) then
        Error "the key with Touch ID of this Mac is in the list already"
    else
        let folder = Path.Combine(Registry.userRunsDirectory (), "keys", newId ())
        let result =
            SshKeys.touchIdKey around.At.Programs around.At.Terminal.Say folder
            |> Result.bind (fun ssh -> addSsh around store ssh "touch-id" given keyName)
        if result.IsError then Registry.deleteUserStateTree folder
        result

let private addPasskey (around: Around) (store: Keys.Store) (given: string option) (port: int option) (keyName: string option) : Result<unit, string> =
    match freeName store given "passkey", store.Port, port with
    | Error e, _, _ -> Error e
    | _, Some kept, Some p when kept <> p -> Error $"your dashboard keeps the address {Keys.origin kept}; leave --port away"
    | Ok name, kept, _ ->
        // not the port of this page: the one the dashboard keeps (FR-020)
        let dashboard = kept |> Option.orElse port |> Option.defaultValue Keys.defaultPort
        let passkeys = [ for k in store.Keys do match k.Kind with Keys.Passkey p -> p.CredentialId | Keys.Ssh _ -> () ]
        withPage around (fun desk port ->
            let challenge = Security.Cryptography.RandomNumberGenerator.GetBytes 32
            let request: KeyDesk.Request =
                { Id = newId (); Kind = "add"; Name = name; Text = ""; Challenge = challenge; Known = passkeys; Expires = around.At.Now() + Signing.life }
            match byPage around desk request with
            | Error e -> Error e
            | Ok o ->
                match Proof.checkNewPasskey (Keys.origin port) challenge (KeyDesk.credentialOf o) with
                | Error e -> Error(Proof.textOf e + ". Your browser may keep it all the same; delete it there")
                | Ok passkey ->
                    let key: Keys.Key = { Name = name; Added = stamp around; Kind = Keys.Passkey passkey }
                    let subject = subjectOf (addedText key)
                    let confirmed () =
                        around.At.Terminal.Say $"\nThe page handed over: {describe key}"
                        around.At.Terminal.Say "Any program on this computer could have sent a key. Compare the fingerprint with the one on the page."
                        match around.At.Terminal.Ask("Is it the same, and shall this key sign your answers? (yes/no)").Trim().ToLowerInvariant() with
                        | "yes" | "y" -> Ok()
                        | _ -> Error "not added. Delete the passkey in the browser or in Passwords when you do not want it"
                    known store key.Kind
                    |> Result.bind confirmed
                    |> Result.bind (fun () -> authorise around (Some(desk, port)) store keyName subject)
                    |> Result.bind (fun by ->
                        around.At.Terminal.Say "The new key signs once, to show that it works."
                        signOnPage around desk port [ name, passkey ] subject |> Result.map (fun used -> used, by))
                    |> Result.bind (fun (used, by) ->
                        let key = { key with Kind = Keys.Passkey used }
                        Keys.addKey (around.At.Now()) store key (Some dashboard) by
                        |> Result.map (fun _ ->
                            stored around key by
                            around.Out.WriteLine $"Your dashboard keeps the address {Keys.origin dashboard} (reins dashboard --serve). It opens a window of its own, on another port, for every answer you sign.")))

let private remove (around: Around) (store: Keys.Store) (name: string) (keyName: string option) : Result<unit, string> =
    match store.Keys |> List.tryFind (fun k -> k.Name = name) with
    | None -> Error $"there is no key {Proof.visible name}; reins key list shows them"
    | Some key ->
        authorise around None store keyName (subjectOf $"remove {Keys.kindName key.Kind} {key.Name} {Keys.fingerprint key.Kind}")
        |> Result.bind (fun by -> Keys.removeKey (around.At.Now()) store name by)
        |> Result.map (fun _ ->
            around.Out.WriteLine $"removed {name}; it signs no answers any more"
            match key.Kind with
            | Keys.Ssh { Enclave = Some hash; File = file } ->
                // they hold no secret, and the Mac gives them again
                Path.GetDirectoryName file |> Option.ofObj |> Option.iter Registry.deleteUserStateTree
                let byHand = $"sc_auth delete-ctk-identity -h {hash}"
                around.At.Terminal.Say $"It is still in the Secure Enclave of this Mac ({SshKeys.enclaveLabel}, {hash})."
                match around.At.Terminal.Ask("Delete this one key from the Mac too? (yes/no)").Trim().ToLowerInvariant() with
                | "yes" | "y" ->
                    match SshKeys.deleteEnclaveKey around.At.Programs hash with
                    | Ok() -> around.Out.WriteLine "deleted from the Mac"
                    | Error e -> around.Err.WriteLine $"WARN {e}; to delete it yourself: {byHand}"
                | _ -> around.Out.WriteLine $"kept; to delete it later: {byHand}"
            | Keys.Ssh s -> around.Out.WriteLine $"its files are untouched: {s.File}"
            | Keys.Passkey p -> around.Out.WriteLine $"the passkey itself is still in {Proof.storeName p.Aaguid}; delete the entry localhost there")

let private reset (around: Around) : Result<unit, string> =
    let terminal = around.At.Terminal
    let store = Keys.read ()
    match store with
    | Ok { Keys = [] } -> terminal.Say "There is no key in the list."
    | Ok s -> terminal.Say("These keys are removed:\n" + String.Join("\n", s.Keys |> List.map describe))
    | Error e -> terminal.Say e
    terminal.Say "Afterwards the next key is added without a signature. A warning stays in reins queue and on the dashboard for 14 days."
    if terminal.Ask($"To go on, type the name of this computer ({around.Computer}):").Trim() <> around.Computer then Error "that is not its name; nothing was changed"
    else
        Keys.reset (around.At.Now())
        |> Result.map (fun _ ->
            around.Out.WriteLine "all keys are removed; add a new one with reins key add"
            match store with
            | Ok s ->
                for k in s.Keys do
                    match k.Kind with
                    | Keys.Ssh { Enclave = Some hash } -> around.Out.WriteLine $"{k.Name} is still in the Secure Enclave of this Mac; to delete it: sc_auth delete-ctk-identity -h {hash}"
                    | _ -> ()
            | Error _ -> ())

let private list (around: Around) (json: bool) : int =
    match Keys.read () with
    | Error e ->
        around.Err.WriteLine $"ERROR {e}. The human removes all keys and starts again with: reins key reset"
        1
    | Ok s when json ->
        let o = JsonObject()
        o["version"] <- JsonValue.Create 1
        o["port"] <- (match s.Port with Some p -> JsonValue.Create p :> JsonNode | null | None -> null)
        o["keys"] <- Keys.listJson s
        around.Out.WriteLine(o.ToJsonString PipelineHome.jsonOptions)
        0
    | Ok s ->
        if s.Keys.IsEmpty then around.Out.WriteLine "No key signs your answers yet. In a terminal: reins key add ssh FILE.pub, on a Mac reins key add ssh --touch-id, or reins key add passkey"
        for k in s.Keys do
            around.Out.WriteLine(describe k)
            around.Out.WriteLine $"  added {k.Added}"
        s.Port |> Option.iter (fun p -> around.Out.WriteLine $"the dashboard keeps the address {Keys.origin p}")
        for e in Keys.recent (around.At.Now()) s do around.Out.WriteLine $"changed {e.At}: {Keys.eventText e}"
        0

type private Given = { Name: string option; Key: string option; Port: int option; TouchId: bool; Json: bool; Rest: string list }

let runWith (around: Around) (cwd: string) (args: string list) : int =
    let wrong (why: string) =
        around.Err.WriteLine $"ERROR {why}\n{usage}"
        2
    let rec parse (xs: string list) (g: Given) : Result<Given, string> =
        match xs with
        | [] -> Ok { g with Rest = List.rev g.Rest }
        | "--name" :: v :: t -> parse t { g with Name = Some v }
        | "--key" :: v :: t -> parse t { g with Key = Some v }
        | "--port" :: v :: t ->
            match Int32.TryParse v with
            | true, 80 -> Error "--port 80 cannot be used: a browser leaves port 80 out of the address, and a signature names the address; choose another one"
            | true, p when p > 0 && p <= 65535 -> parse t { g with Port = Some p }
            | _ -> Error $"--port needs a number from 1 to 65535, got '{HandoffRules.oneLine v}'"
        | "--touch-id" :: t -> parse t { g with TouchId = true }
        | "--json" :: t -> parse t { g with Json = true }
        | x :: _ when x.StartsWith '-' -> Error $"unknown argument '{HandoffRules.oneLine x}'"
        | x :: t -> parse t { g with Rest = x :: g.Rest }
    let human (f: Keys.Store -> Result<unit, string>) =
        if not (around.At.Terminal.IsThere()) then
            around.Err.WriteLine $"ERROR {Signing.noTerminal}"
            1
        else
            match Keys.read () |> Result.bind f with
            | Ok() -> 0
            | Error e ->
                around.Err.WriteLine $"ERROR {e}"
                1
    match parse args { Name = None; Key = None; Port = None; TouchId = false; Json = false; Rest = [] } with
    | Error e -> wrong e
    | Ok g ->
        let plain = g.Port.IsNone && not g.TouchId && not g.Json
        match g.Rest with
        | [ "list" ] when g = { g with Name = None; Key = None; Port = None; TouchId = false } -> list around g.Json
        | [ "add"; "ssh" ] when g.TouchId && g.Port.IsNone && not g.Json -> human (fun s -> addTouchId around s g.Name g.Key)
        | [ "add"; "ssh"; file ] when plain -> human (fun s -> addSshFile around s cwd file g.Name g.Key)
        | [ "add"; "passkey" ] when not g.TouchId && not g.Json -> human (fun s -> addPasskey around s g.Name g.Port g.Key)
        | [ "remove"; name ] when plain && g.Name.IsNone -> human (fun s -> remove around s name g.Key)
        | [ "reset" ] when plain && g.Name.IsNone && g.Key.IsNone ->
            if not (around.At.Terminal.IsThere()) then
                around.Err.WriteLine $"ERROR {Signing.noTerminal}"
                1
            else
                match reset around with
                | Ok() -> 0
                | Error e ->
                    around.Err.WriteLine $"ERROR {e}"
                    1
        | _ -> wrong "that is no command of reins key"

let private servePage (home: string) (cwd: string) (desk: KeyDesk.Desk) : Result<int * (unit -> unit), string> =
    match Dashboard.findPage home with
    | None -> Error "the dashboard page is not built; in the checkout: cd web && npm ci && npm run build"
    | Some file ->
        let reader = HubData.Reader(HubData.systemProbes ())
        let hub () = reader.Build(Dashboard.inputOf (Dashboard.parseArgs cwd []) home)
        Dashboard.Server.StartAnywhere(File.ReadAllText file, Some hub, Dashboard.deskRoutes desk)
        |> Result.map (fun server ->
            server.Notice |> Option.iter Console.Out.WriteLine
            server.Port, server.Stop)

let run (home: string) (cwd: string) (args: string list) : int =
    runWith
        { At = Signing.real ()
          Out = Console.Out
          Err = Console.Error
          Computer = Environment.MachineName
          Serve = servePage home cwd
          Pause = (fun () -> Threading.Thread.Sleep 300) }
        cwd
        args
