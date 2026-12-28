module Agentic.Tool.KeyDesk

// Spec 022, "Adding a passkey": a browser can use a passkey and a terminal cannot. `reins key` puts a request on the desk, the
// page it serves shows it and hands the result back. The page decides nothing, since any program can call it: the command
// checks the result and asks the human in the terminal.

open System
open System.Text.Json
open System.Text.Json.Nodes

type Request =
    { Id: string
      /// `add` | `sign`
      Kind: string
      /// The name the key has or will have.
      Name: string
      /// The text that is signed; "" for `add`.
      Text: string
      Challenge: byte[]
      /// The passkeys that may sign, or that are there already when one is added.
      Known: string list
      Expires: DateTime }

let private str (o: JsonObject) (key: string) : string =
    match o[key] with
    | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>()
    | _ -> ""

type Desk(now: unit -> DateTime) =
    let gate = obj ()
    let mutable current: (Request * JsonObject option) option = None

    /// The request that is on the desk from now on; None clears it.
    member _.Put(request: Request option) : unit = lock gate (fun () -> current <- request |> Option.map (fun r -> r, None))

    /// What the page gets: the request that waits, or null.
    member _.Shown() : JsonObject =
        let o = JsonObject()
        lock gate (fun () ->
            match current with
            | Some(r, None) when now () <= r.Expires ->
                let x = JsonObject()
                x["id"] <- JsonValue.Create r.Id
                x["kind"] <- JsonValue.Create r.Kind
                x["name"] <- JsonValue.Create r.Name
                x["text"] <- JsonValue.Create r.Text
                x["challenge"] <- JsonValue.Create(Proof.base64Url r.Challenge)
                x["known"] <- JsonArray([| for k in r.Known -> JsonValue.Create k :> JsonNode | null |])
                o["request"] <- x
            | _ -> o["request"] <- null)
        o

    /// Only the first result of a request is kept: when a second one is refused, the human sees that somebody else was first.
    member _.HandOver(result: JsonObject) : Result<unit, string> =
        lock gate (fun () ->
            match current with
            | Some(r, None) when r.Id = str result "id" && now () <= r.Expires ->
                current <- Some(r, Some result)
                Ok()
            | Some(r, Some _) when r.Id = str result "id" -> Error "a result was handed over before this one. If that was not you, answer no in the terminal"
            | _ -> Error "the terminal does not wait for this any more")

    member _.Result() : JsonObject option = lock gate (fun () -> current |> Option.bind snd)

let private bytes (o: JsonObject) (key: string) : byte[] = Proof.ofBase64Url (str o key) |> Option.defaultValue [||]

let credentialOf (o: JsonObject) : Proof.NewCredential =
    { Id = str o "credential"
      Algorithm = (match o["algorithm"] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> n | _ -> 0) | _ -> 0)
      PublicKey = bytes o "public_key"
      ClientDataJson = bytes o "client_data"
      AuthenticatorData = bytes o "authenticator_data" }

let assertionOf (o: JsonObject) : Proof.Assertion =
    { Credential = str o "credential"
      ClientDataJson = bytes o "client_data"
      AuthenticatorData = bytes o "authenticator_data"
      Signature = bytes o "signature" }
