module Agentic.Tool.UsageLimits

// Spec 020 FR-036: `usage.limits` in pipeline.manifest.json. A session over a limit is warned about; nothing is stopped.

open System
open System.Text.Json
open System.Text.Json.Nodes

type Limits =
    { Tokens: decimal option
      Usd: decimal option
      Credits: decimal option }

let noLimits : Limits = { Tokens = None; Usd = None; Credits = None }

let limitKeys = [ "session_tokens"; "session_usd"; "session_credits" ]

/// `usage.limits` of the manifest, and what is wrong with it. 0 is no limit.
let limitsOf (manifest: JsonObject option) : Limits * string list =
    match manifest |> Option.map (fun m -> m["usage"]) with
    | None | Some null -> noLimits, []
    | Some(:? JsonObject as usage) ->
        match usage["limits"] with
        | null -> noLimits, []
        | :? JsonObject as limits ->
            let problems = ResizeArray<string>()
            for KeyValue(k, _) in limits do
                if not (List.contains k limitKeys) then problems.Add $"""usage.limits.{k} is not known; the limits are {String.Join(", ", limitKeys)}"""
            let limit (key: string) =
                match limits[key] with
                | null -> None
                | :? JsonValue as v when v.GetValueKind() = JsonValueKind.Number ->
                    match v.TryGetValue<decimal>() with
                    | true, d when d > 0m -> Some d
                    | true, 0m -> None
                    | _ -> problems.Add $"usage.limits.{key} must be 0 (no limit) or more"; None
                | _ -> problems.Add $"usage.limits.{key} must be a number"; None
            let tokens, usd, credits = limit "session_tokens", limit "session_usd", limit "session_credits"
            { Tokens = tokens; Usd = usd; Credits = credits }, List.ofSeq problems
        | _ -> noLimits, [ "usage.limits must be an object" ]
    | Some _ -> noLimits, [ "usage must be an object" ]
