module Agentic.Tool.Pricing

// API list prices of the Claude models (spec 020 FR-032): `core/pricing/anthropic.yml` of the tool itself, never the copy a
// project points at. Each call is priced on its own, on the day it was made; the sum is made later. What the table does not
// know (a model, a day, a modifier) has no price: None, never a guess and never zero.

open System
open System.Globalization
open System.IO
open YamlDotNet.RepresentationModel

/// USD per million tokens.
type Rates =
    { Input: decimal
      Write5m: decimal
      Write1h: decimal
      CacheRead: decimal
      Output: decimal }

type Period =
    { ValidFrom: DateOnly
      Rates: Rates
      /// Prompt length above which other rates apply to the whole request.
      Above: (int64 * Rates) option
      /// Prompt length above which the price is not known.
      NoPriceAbove: int64 option
      /// Input and output with fast mode.
      Fast: (decimal * decimal) option }

type Model = { UsOnly: bool; Periods: Period list }

type Table =
    { Models: Map<string, Model>
      Batch: decimal
      UsOnly: decimal
      WebSearchPer1000: decimal }

/// Nothing has a price.
let noPrices = { Models = Map.empty; Batch = 1m; UsOnly = 1m; WebSearchPer1000 = 0m }

/// Modifiers of a call that change its price. `Unknown`: the log names one this tool does not know.
type Modifier =
    | Fast
    | Batch
    | UsOnly
    | Unknown

type Call =
    { Model: string
      Day: DateOnly
      Input: int64
      CacheRead: int64
      Write5m: int64
      Write1h: int64
      Output: int64
      WebSearches: int64
      Modifiers: Modifier list }

let pricePath (home: string) : string = Path.Combine(home, "core", "pricing", "anthropic.yml")

let private required (m: YamlMappingNode) (key: string) : string =
    match Lanes.tryScalar m key with
    | Some v -> v
    | None -> failwith $"missing '{key}'"

let private amount (m: YamlMappingNode) (key: string) : decimal =
    match Decimal.TryParse(required m key, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) with
    | true, d -> d
    | _ -> failwith $"'{key}' is not a number"

let private rates (m: YamlMappingNode) : Rates =
    { Input = amount m "input"; Write5m = amount m "cache_write_5m"; Write1h = amount m "cache_write_1h"; CacheRead = amount m "cache_read"; Output = amount m "output" }

let private period (m: YamlMappingNode) : Period =
    { ValidFrom = DateOnly.ParseExact(required m "valid_from", "yyyy-MM-dd", CultureInfo.InvariantCulture)
      Rates = rates m
      Above = Lanes.tryMapping m "above" |> Option.map (fun a -> int64 (amount a "prompt_tokens"), rates a)
      NoPriceAbove = Lanes.tryScalar m "no_price_above" |> Option.map (fun _ -> int64 (amount m "no_price_above"))
      Fast = Lanes.tryMapping m "fast" |> Option.map (fun f -> amount f "input", amount f "output") }

let private mappings (m: YamlMappingNode) (key: string) : YamlMappingNode list =
    match Lanes.trySequence m key with
    | Some s -> s.Children |> Seq.choose (fun n -> match n with :? YamlMappingNode as x -> Some x | _ -> None) |> Seq.toList
    | None -> []

/// The table in a file; Error says what is wrong with it.
let load (path: string) : Result<Table, string> =
    if not (File.Exists path) then Error "the price table is not there"
    else
        match Lanes.loadYamlRoot path with
        | Error _ -> Error "the price table does not parse"
        | Ok root ->
            try
                let modifiers = Lanes.tryMapping root "modifiers" |> Option.defaultWith (fun () -> failwith "missing 'modifiers'")
                let models =
                    [ for m in mappings root "models" do
                          let id = required m "id"
                          let model =
                              { UsOnly = (Lanes.tryScalar m "us_only" = Some "true")
                                Periods = mappings m "prices" |> List.map period |> List.sortBy (fun p -> p.ValidFrom) }
                          let other = Lanes.trySequence m "ids" |> Option.map (fun s -> s.Children |> Seq.map Lanes.scalarText |> Seq.toList) |> Option.defaultValue []
                          for name in id :: other do yield name, model ]
                match models |> List.countBy fst |> List.tryFind (fun (_, n) -> n > 1) with
                | Some(name, _) -> Error $"the price table names {name} twice"
                | None ->
                    Ok
                        { Models = Map.ofList models
                          Batch = amount modifiers "batch"
                          UsOnly = amount modifiers "us_only"
                          WebSearchPer1000 = amount modifiers "web_search_per_1000" }
            with ex -> Error $"the price table is wrong: {ex.Message}"

/// The table this build ships.
let shipped () : Result<Table, string> =
    try load (pricePath (PipelineHome.resolvePipelineHome ())) with _ -> Error "the price table is not there"

/// USD of one call, and the day the price used is valid from.
let priceOf (table: Table) (c: Call) : (decimal * DateOnly) option =
    let prompt = c.Input + c.CacheRead + c.Write5m + c.Write1h
    let has (m: Modifier) = List.contains m c.Modifiers
    match table.Models.TryFind c.Model with
    | None -> None
    | Some _ when has Unknown -> None
    | Some model when has UsOnly && not model.UsOnly -> None
    | Some model ->
        match model.Periods |> List.filter (fun p -> p.ValidFrom <= c.Day) |> List.tryLast with
        | None -> None
        | Some p when p.NoPriceAbove |> Option.exists (fun limit -> prompt > limit) -> None
        | Some p when has Fast && p.Fast.IsNone -> None
        | Some p ->
            let r = match p.Above with Some(limit, above) when prompt > limit -> above | _ -> p.Rates
            let r =
                match p.Fast with
                | Some(input, output) when has Fast ->
                    // the prices of the cache are multiples of the input price, also in fast mode
                    let times = input / r.Input
                    { Input = input; Write5m = r.Write5m * times; Write1h = r.Write1h * times; CacheRead = r.CacheRead * times; Output = output }
                | _ -> r
            let tokens =
                (decimal c.Input * r.Input + decimal c.CacheRead * r.CacheRead + decimal c.Write5m * r.Write5m
                 + decimal c.Write1h * r.Write1h + decimal c.Output * r.Output) / 1_000_000m
            let factor = (if has Batch then table.Batch else 1m) * (if has UsOnly then table.UsOnly else 1m)
            Some(tokens * factor + decimal c.WebSearches * table.WebSearchPer1000 / 1000m, p.ValidFrom)
