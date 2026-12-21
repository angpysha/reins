module Agentic.Tool.Secrets

// Spec 019 (secret leak protection). Two detectors:
//
// - Built-in patterns (this module, no child process): a small, high-confidence rule set used on the Claude Code hook hot
//   path (pre-edit, pre-bash, prompt-submit, post-tool) and the protected secret-file names (pre-read, pre-bash).
// - gitleaks (>= 8.20.0: `dir`, `git --pre-commit --staged`, `--ignore-gitleaks-allow`, `--redact`, JSON report): the
//   files a step changed at `step done`, and the staged changes in the git pre-commit hook (`reins hook
//   git-pre-commit`).
//
// Allowlist snapshot: every check uses the allowlist the human last ACCEPTED (copies of `.gitleaks.toml`, the config it
// extends, `.gitleaksignore` and the manifest's `orchestration.secrets`, kept in the per-user state outside the project),
// never the project files directly, so an agent that rewrites them (cp, sed, a script) switches nothing off. The
// snapshot is taken by the first apply/update of this feature and afterwards only by `reins secrets accept`.
//
// Redaction: nothing here returns, prints or stores a matched value. A hit is (rule id, line); a gitleaks finding is
// (file, line, rule id) read from the report's `File`, `StartLine`, `RuleID` fields only (`Secret`, `Match`, `Line` are
// never read), and gitleaks' own stdout/stderr are discarded.

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

// ---------------------------------------------------------------------------
// Built-in rules (pure)
// ---------------------------------------------------------------------------

/// One built-in rule. `Prefilters`: the regex runs only when one of these substrings is in the text (ordinal, or
/// ordinal-ignore-case when `PrefilterIgnoreCase`). Group `s` (or `s1`/`s2`) is the secret part: placeholder, entropy and
/// allow checks run on it.
type Rule =
    { Id: string
      Prefilters: string list
      PrefilterIgnoreCase: bool
      Rx: Lazy<Regex>
      MinEntropy: float
      /// Extra check on (secret part, whole line); false drops the match.
      Check: string -> string -> bool
      /// Generic rules: the value must carry a letter and a digit and not look like a path or URL.
      Generic: bool }

let private opts (ignoreCase: bool) (multiline: bool) =
    RegexOptions.CultureInvariant
    ||| RegexOptions.NonBacktracking
    ||| (if ignoreCase then RegexOptions.IgnoreCase else RegexOptions.None)
    ||| (if multiline then RegexOptions.Multiline else RegexOptions.None)

let private rule id prefilters pattern minEntropy =
    { Id = id
      Prefilters = prefilters
      PrefilterIgnoreCase = false
      Rx = lazy (Regex(pattern, opts false false))
      MinEntropy = minEntropy
      Check = (fun _ _ -> true)
      Generic = false }

/// Shannon entropy in bits per character.
let entropy (s: string) : float =
    if String.IsNullOrEmpty s then 0.0
    else
        let counts = Dictionary<char, int>()
        for c in s do counts[c] <- (match counts.TryGetValue c with | true, n -> n + 1 | _ -> 1)
        let len = float s.Length
        counts.Values |> Seq.sumBy (fun n -> let p = float n / len in -p * Math.Log(p, 2.0))

/// The JWT header (first part) decodes to a JSON object with `alg` (a JWT, not some base64 that starts with eyJ).
let private jwtHeaderOk (line: string) (m: string) : bool =
    try
        let h = m.Substring(0, m.IndexOf('.'))
        let b64 = h.Replace('-', '+').Replace('_', '/')
        let padded = b64 + String('=', (4 - b64.Length % 4) % 4)
        let text = Encoding.UTF8.GetString(Convert.FromBase64String padded)
        text.Contains("\"alg\"")
    with _ -> false

// Header text assembled from parts so this source file is not itself a match for a private-key scanner.
let private pk = "PRIV" + "ATE" + " KEY"

let private genericKeys =
    @"(?:password|passwd|secret|token|api[_\-]?key|apikey|access[_\-]?key|private[_\-]?key|client[_\-]?secret|auth[_\-]?key)"

/// The built-in rule set (constructed on first use; regexes are linear-time, NonBacktracking).
let rules : Lazy<Rule list> =
    lazy
        [ { rule "private-key" [ pk ] (@"-----BEGIN[ A-Z0-9]{0,40}" + pk + @"(?: BLOCK)?-----(?:\\[nr]|\s){0,8}(?:[A-Za-z\-]{1,40}:[^\r\n]{0,200}(?:\\[nr]|\s){1,8}){0,4}(?<s>[A-Za-z0-9+/=]{40,})") 3.0 with
              Check = (fun s _ -> not (s.Contains("xxxx", StringComparison.OrdinalIgnoreCase))) }
          rule "aws-access-key-id" [ "AKIA"; "ASIA"; "ABIA"; "ACCA"; "A3T" ] @"\b(?:AKIA|ASIA|ABIA|ACCA|A3T[A-Z0-9])(?<s>[A-Z2-7]{16})\b" 2.5
          rule "github-token" [ "ghp_"; "gho_"; "ghu_"; "ghs_"; "ghr_" ] @"\b(?:ghp|gho|ghu|ghs|ghr)_(?<s>[0-9A-Za-z]{36})\b" 3.0
          rule "github-fine-grained-pat" [ "github_pat_" ] @"\bgithub_pat_(?<s>[0-9A-Za-z_]{82})\b" 3.0
          rule "gitlab-pat" [ "glpat-" ] @"\bglpat-(?<s>[0-9A-Za-z_\-]{20,})" 3.0
          rule "slack-token" [ "xox" ] @"\bxox[baprse]-(?<s>[0-9A-Za-z\-]{10,})" 3.0
          rule "slack-webhook-url" [ "hooks.slack.com" ] @"https://hooks\.slack\.com/(?:services|workflows)/(?<s>[A-Za-z0-9+/_\-]{30,})" 3.0
          rule "stripe-live-key" [ "_live_" ] @"\b(?:sk|rk)_live_(?<s>[0-9A-Za-z]{20,})" 3.0
          rule "google-api-key" [ "AIza" ] @"\bAIza(?<s>[0-9A-Za-z_\-]{35})" 3.0
          rule "npm-token" [ "npm_" ] @"\bnpm_(?<s>[0-9A-Za-z]{36})\b" 3.0
          rule "azure-storage-account-key" [ "AccountKey=" ] @"AccountKey=(?<s>[A-Za-z0-9+/]{40,}={0,2})" 3.5
          { rule "azure-sas-token" [ "sig=" ] @"[?&]sig=(?<s>[A-Za-z0-9%+/]{40,})" 3.0 with
              Check = (fun _ line -> line.Contains("sv=") && (line.Contains("se=") || line.Contains("sp="))) }
          { rule "jwt" [ "eyJ" ] @"\beyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.(?<s>[A-Za-z0-9_\-]{20,})" 3.0 with
              Check = (fun _ _ -> true) }
          rule "anthropic-api-key" [ "sk-ant-" ] @"\bsk-ant-(?:api|admin)[0-9]{2}-(?<s>[0-9A-Za-z_\-]{80,})" 3.5
          rule "openai-api-key" [ "sk-proj-"; "sk-svcacct-"; "sk-admin-" ] @"\bsk-(?:proj|svcacct|admin)-(?<s>[0-9A-Za-z_\-]{40,})" 3.5
          rule "openai-api-key" [ "T3BlbkFJ" ] @"\bsk-(?<s>[0-9A-Za-z]{20}T3BlbkFJ[0-9A-Za-z]{20})\b" 3.5
          // Generic: a secret-like key name and a quoted literal (`password = "…"`, `"apiKey": '…'`, `token := "…"`).
          { Id = "generic-secret"
            Prefilters = [ "pass"; "secret"; "token"; "key" ]
            PrefilterIgnoreCase = true
            Rx =
              lazy
                  (Regex(
                      @"(?<k>[A-Za-z0-9_.\-]{0,30}" + genericKeys + @"[A-Za-z0-9_.\-]{0,20})[""']?\s{0,5}(?::=|=>|=|:)\s{0,5}(?:""(?<s1>[^""\s]{16,200})""|'(?<s2>[^'\s]{16,200})')",
                      opts true false
                  ))
            MinEntropy = 3.5
            Check = (fun _ _ -> true)
            Generic = true }
          // Generic, unquoted: `KEY=value` (an env file, `export`, Bash `KEY=value cmd`, `docker run -e KEY=value`, a URL
          // query), INI `key = value` and YAML `key: value`.
          { Id = "generic-secret"
            Prefilters = [ "pass"; "secret"; "token"; "key" ]
            PrefilterIgnoreCase = true
            Rx =
              lazy
                  (Regex(
                      @"(?<k>[A-Za-z0-9_.\-]{0,30}(?:PASSWORD|PASSWD|SECRET|TOKEN|API[_\-]?KEY|ACCESS[_\-]?KEY|PRIVATE[_\-]?KEY|AUTH[_\-]?KEY)[A-Za-z0-9_.\-]{0,20})[ \t]{0,5}(?:=|:[ \t]{1,5})[ \t]{0,5}(?<s>[^\s""'`#$;&|<>(){}\[\],=]{16,200})",
                      opts true false
                  ))
            MinEntropy = 3.5
            Check = (fun _ _ -> true)
            Generic = true }
          // Generic, connection string: `Password=…;`, `Pwd=…;`, `AccountKey=…;` inside a `k=v;k=v` string (12+ characters).
          { Id = "generic-secret"
            Prefilters = [ "password="; "pwd="; "accountkey="; "sharedaccesskey="; "password ="; "pwd =" ]
            PrefilterIgnoreCase = true
            Rx =
              lazy
                  (Regex(
                      @"(?:^|[;""'\s])(?<k>password|pwd|accountkey|sharedaccesskey)[ \t]{0,3}=[ \t]{0,3}(?<s>[^;""'\s<>{}]{12,200})",
                      opts true false
                  ))
            MinEntropy = 3.0
            Check = (fun _ line -> line.Contains(';') && (line |> Seq.filter (fun c -> c = '=') |> Seq.length) >= 2)
            Generic = true } ]

/// The rule ids, for docs and tests.
let ruleIds () = rules.Value |> List.map (fun r -> r.Id) |> List.distinct

let private placeholderWords =
    [ "xxxx"; "example"; "changeme"; "change_me"; "change-me"; "placeholder"; "your_"; "your-"; "yourtoken"; "dummy"
      "sample"; "redacted"; "replace_me"; "replace-me"; "insert_"; "todo" ]

let private envRefRx = lazy (Regex(@"%[A-Za-z_][A-Za-z0-9_]*%|\$\{|\$\(|\$[A-Za-z_]", opts false false))

/// An obvious placeholder, a variable reference or a degenerate value (never a hit).
let isPlaceholder (s: string) : bool =
    let l = s.ToLowerInvariant()
    placeholderWords |> List.exists (fun w -> l.Contains w)
    || s.IndexOfAny([| '<'; '>'; '{'; '}'; '*' |]) >= 0
    || envRefRx.Value.IsMatch s
    || (s |> Seq.distinct |> Seq.length) <= 3

// --- generic rule: is the value random-looking? (F3) ---

/// A template or masked value for the generic rules: `${…}`, `$(…)`, `%VAR%`, `***` (a `$NAME` reference or a single `*`
/// alone does not make a placeholder: see `genericJudged`).
let private genericPlaceholder (s: string) : bool =
    let l = s.ToLowerInvariant()
    placeholderWords |> List.exists (fun w -> l.Contains w)
    || s.IndexOfAny([| '<'; '>'; '{'; '}' |]) >= 0
    || s.Contains("${") || s.Contains("$(") || s.Contains("***")
    || Regex.IsMatch(s, @"%[A-Za-z_][A-Za-z0-9_]*%")
    || (s |> Seq.distinct |> Seq.length) <= 3

let private dollarNameRx = lazy (Regex(@"\$[A-Za-z_][A-Za-z0-9_]*", RegexOptions.CultureInvariant))

/// The part of a generic value that is judged: an all-capitals `$NAME` (an environment variable reference) is cut out;
/// any other `$` (as in a password `Tr0ub4dor$Horse9`) and a single `*` count as ordinary characters.
let genericJudged (s: string) : string =
    dollarNameRx.Value.Replace(s, (fun (m: Match) -> if m.Value |> Seq.exists Char.IsLower then m.Value else ""))

let private vowels = set "aeiouyAEIOUY"
let private segRx = lazy (Regex(@"^(?<w>[A-Za-z]*)(?<d>[0-9]*)$", RegexOptions.CultureInvariant))
let private humpsRx = lazy (Regex(@"^(?:[A-Z]?[a-z]+|[A-Z]+)+$", RegexOptions.CultureInvariant))

/// One part of an identifier: a word (one case or capitalised camel humps; a vowel when 5+ letters, so an abbreviation
/// such as tls, jwt, k8s passes), optionally with up to 3 trailing digits (`v1`, `base64`), or a number of up to 4 digits
/// (`401`, `32`, `2026`).
let private wordSegment (seg: string) : bool =
    let m = segRx.Value.Match seg
    if not m.Success then false
    else
        let w = m.Groups["w"].Value
        let d = m.Groups["d"].Value
        if w = "" then d.Length >= 1 && d.Length <= 4
        elif d.Length > 3 then false
        elif w.Length <= 4 then (w = w.ToLowerInvariant() || w = w.ToUpperInvariant() || humpsRx.Value.IsMatch w && w.Length >= 3 && Char.IsUpper w[0])
        else humpsRx.Value.IsMatch w && (w |> Seq.exists vowels.Contains)

/// Identifier-like: two or more words joined by `_`, `-`, `.` or `:` (a storage key, a cookie or header name, a
/// Kubernetes secret name, an error code, an instruction such as generate-with-openssl-rand-base64-32), not a random value.
/// At least one part is a real word (3+ letters with a vowel).
let isIdentifierLike (s: string) : bool =
    let segs = s.Split([| '_'; '-'; '.'; ':' |], StringSplitOptions.RemoveEmptyEntries)
    segs.Length >= 2
    && segs |> Array.forall wordSegment
    && segs |> Array.exists (fun g -> let w = g |> Seq.filter Char.IsLetter |> Seq.toArray in w.Length >= 3 && w |> Array.exists vowels.Contains)

/// A key that names a pagination or continuation cursor, not a credential (`nextPageToken`, `continuation_token`).
let private paginationKeyRx =
    lazy (Regex(@"(continuation|page|cursor|next|resume|sync|skip)[_\-.]?token", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant))

/// A base64 text that decodes to JSON (a pagination cursor such as eyJvZmZzZXQiOjIwMH0), not a credential.
let private base64Json (s: string) : bool =
    if s.Length < 16 || not (Regex.IsMatch(s, @"^[A-Za-z0-9+/_\-]+={0,2}$")) then false
    else
        try
            let b = s.TrimEnd('=').Replace('-', '+').Replace('_', '/')
            let padded = b + String('=', (4 - b.Length % 4) % 4)
            let text = Encoding.UTF8.GetString(Convert.FromBase64String padded).TrimStart()
            (text.StartsWith("{") || text.StartsWith("[")) && text.Contains("\"") && not (text.Contains("\"alg\""))
        with _ -> false

let private genericValueOk (s: string) =
    s |> Seq.exists Char.IsLetter
    && s |> Seq.exists Char.IsDigit
    && not (s.Contains("://"))
    && (s |> Seq.filter (fun c -> c = '/' || c = '\\') |> Seq.length) < 2
    && not (s.StartsWith("$") || s.StartsWith("%"))
    && not (isIdentifierLike s)
    && not (base64Json s)

/// Generic rules (pure): the key and the value judged random-looking (the minimum length is the rule's own: 16, or 12 in a
/// connection string).
let genericRandom (key: string) (value: string) (minLength: int) (minEntropy: float) : bool =
    if genericPlaceholder value || paginationKeyRx.Value.IsMatch key then false
    else
        let j = genericJudged value
        j.Length >= minLength && not (genericPlaceholder j) && genericValueOk j && entropy j >= minEntropy

/// One hit of a built-in rule: the rule id and the 1-based line. Never the value.
type Hit = { Rule: string; Line: int }

let private lineAt (text: string) (index: int) : int * string =
    let mutable n = 1
    for i in 0 .. index - 1 do
        if text[i] = '\n' then n <- n + 1
    let start = (if index = 0 then -1 else text.LastIndexOf('\n', index - 1)) + 1
    let stop = match text.IndexOf('\n', index) with -1 -> text.Length | e -> e
    n, text.Substring(start, stop - start)

/// The inline marker gitleaks honours; the built-in patterns use the same one.
let allowMarker = "gitleaks:allow"

// ---------------------------------------------------------------------------
// Configuration (manifest `orchestration.secrets`, protected by the fingerprint and pre-edit)
// ---------------------------------------------------------------------------

type Config =
    { /// Extra protected secret-file globs (`orchestration.secrets.protected_files`).
      ProtectedFiles: string list
      /// Exceptions (`orchestration.secrets.readable_files`).
      ReadableFiles: string list
      /// Regexes matched against a built-in hit's value (`orchestration.secrets.allow.patterns`).
      AllowPatterns: Regex list
      /// Path globs whose built-in hits are allowed (`orchestration.secrets.allow.paths`).
      AllowPaths: string list
      /// `orchestration.secrets.strict_firebase`: true turns off the built-in Firebase client-key exception (F5).
      StrictFirebase: bool }

let emptyConfig = { ProtectedFiles = []; ReadableFiles = []; AllowPatterns = []; AllowPaths = []; StrictFirebase = false }

let private strList (n: JsonNode | null) : string list =
    match n with
    | :? JsonArray as a ->
        [ for x in a do
              match x with
              | :? JsonValue as v ->
                  match v.TryGetValue<string>() with
                  | true, s when not (String.IsNullOrWhiteSpace s) -> yield s.Trim()
                  | _ -> ()
              | _ -> () ]
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s when not (String.IsNullOrWhiteSpace s) -> [ s.Trim() ]
        | _ -> []
    | _ -> []

/// The manifest's `orchestration.secrets` (absent or malformed keys: empty; an invalid regex is skipped).
let configOf (manifest: JsonObject option) : Config =
    match manifest |> Option.map (fun m -> m["orchestration"]) with
    | Some(:? JsonObject as o) ->
        match o["secrets"] with
        | :? JsonObject as s ->
            let allow = match s["allow"] with :? JsonObject as a -> Some a | _ -> None
            let patterns =
                allow
                |> Option.map (fun a -> strList a["patterns"])
                |> Option.defaultValue []
                |> List.choose (fun p -> try Some(Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds 200.0)) with _ -> None)
            { ProtectedFiles = strList s["protected_files"]
              ReadableFiles = strList s["readable_files"]
              AllowPatterns = patterns
              AllowPaths = allow |> Option.map (fun a -> strList a["paths"]) |> Option.defaultValue []
              StrictFirebase =
                match s["strict_firebase"] with
                | :? JsonValue as v when v.GetValueKind() = JsonValueKind.True -> true
                | _ -> false }
        | _ -> emptyConfig
    | _ -> emptyConfig

/// The manifest's `orchestration.secrets` in a normal form: only keys with a non-default value (empty lists, false and
/// unknown keys are left out), sorted; None when nothing is set. Two manifests that differ only in an empty list the
/// template added compare equal.
let normalSection (manifest: JsonObject option) : JsonObject option =
    match manifest |> Option.map (fun m -> m["orchestration"]) with
    | Some(:? JsonObject as o) ->
        match o["secrets"] with
        | :? JsonObject as s ->
            let allow = match s["allow"] with :? JsonObject as a -> Some a | _ -> None
            let arr (xs: string list) =
                let a = JsonArray()
                for x in xs do a.Add(JsonValue.Create(x))
                a
            let n = JsonObject()
            let pf = strList s["protected_files"]
            let rf = strList s["readable_files"]
            let ap = allow |> Option.map (fun a -> strList a["patterns"]) |> Option.defaultValue []
            let apa = allow |> Option.map (fun a -> strList a["paths"]) |> Option.defaultValue []
            if not ap.IsEmpty || not apa.IsEmpty then
                let a = JsonObject()
                if not apa.IsEmpty then a["paths"] <- arr apa
                if not ap.IsEmpty then a["patterns"] <- arr ap
                n["allow"] <- a
            if not pf.IsEmpty then n["protected_files"] <- arr pf
            if not rf.IsEmpty then n["readable_files"] <- arr rf
            match s["strict_firebase"] with
            | :? JsonValue as v when v.GetValueKind() = JsonValueKind.True -> n["strict_firebase"] <- JsonValue.Create(true)
            | _ -> ()
            if n.Count = 0 then None else Some n
        | :? JsonValue -> let n = JsonObject() in n["invalid"] <- JsonValue.Create(true); Some n
        | _ -> None
    | _ -> None

/// Wrap a normal section back into a manifest shape (for `configOf`).
let private sectionManifest (section: JsonObject option) : JsonObject option =
    section
    |> Option.map (fun s ->
        let m = JsonObject()
        let o = JsonObject()
        o["secrets"] <- s.DeepClone()
        m["orchestration"] <- o
        m)

let private readManifest (project: string) : JsonObject option =
    try
        let p = Path.Combine(project, "pipeline.manifest.json")
        if File.Exists p then
            match JsonNode.Parse(File.ReadAllText p, documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)) with
            | :? JsonObject as o -> Some o
            | _ -> None
        else None
    with _ -> None

// ---------------------------------------------------------------------------
// Globs (pure): `*` one segment part, `**` any depth, `?` one char; case-insensitive on every OS
// ---------------------------------------------------------------------------

let private globCache = Dictionary<string, Regex>()

let private globRegex (glob: string) : Regex =
    lock globCache (fun () ->
        match globCache.TryGetValue glob with
        | true, r -> r
        | _ ->
            let g = glob.Replace('\\', '/').TrimStart('/')
            let sb = StringBuilder("^")
            let mutable i = 0
            while i < g.Length do
                let c = g[i]
                if c = '*' && i + 1 < g.Length && g[i + 1] = '*' then
                    if i + 2 < g.Length && g[i + 2] = '/' then
                        sb.Append("(?:.*/)?") |> ignore
                        i <- i + 3
                    else
                        sb.Append(".*") |> ignore
                        i <- i + 2
                elif c = '*' then
                    sb.Append("[^/]*") |> ignore
                    i <- i + 1
                elif c = '?' then
                    sb.Append("[^/]") |> ignore
                    i <- i + 1
                else
                    sb.Append(Regex.Escape(string c)) |> ignore
                    i <- i + 1
            sb.Append("$") |> ignore
            let r = Regex(sb.ToString(), RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)
            globCache[glob] <- r
            r)

/// A glob against a path (`/` or `\`, absolute or relative): a glob without `/` matches the file name; a glob with `/`
/// matches the path or any trailing part of it that starts at a segment.
let globMatches (glob: string) (path: string) : bool =
    let p = path.Replace('\\', '/').TrimEnd('/')
    if p = "" then false
    else
        let rx = globRegex glob
        if not (glob.Replace('\\', '/').Contains('/')) then
            rx.IsMatch(p.Substring(p.LastIndexOf('/') + 1))
        else
            let segs = p.Split('/')
            seq { for i in 0 .. segs.Length - 1 -> String.Join("/", segs[i..]) } |> Seq.exists rx.IsMatch

// ---------------------------------------------------------------------------
// Scanning text with the built-in rules (pure)
// ---------------------------------------------------------------------------

/// The Firebase client configuration files whose Google API key is public by design (F5): flutterfire's
/// `firebase_options.dart`, Android's `google-services.json`, iOS's `GoogleService-Info.plist`. Nothing else.
let firebaseFiles = [ "google-services.json"; "GoogleService-Info.plist"; "firebase_options.dart" ]

/// The file name of a path is one of `firebaseFiles` (case-insensitive).
let isFirebaseFile (path: string) : bool =
    let n = path.Replace('\\', '/')
    let b = n.Substring(n.LastIndexOf('/') + 1)
    firebaseFiles |> List.exists (fun f -> f.Equals(b, StringComparison.OrdinalIgnoreCase))

let private googleKeyRx = lazy (Regex(@"^AIza[0-9A-Za-z_\-]{35}$", RegexOptions.CultureInvariant))

/// gitleaks' rule id for a Google API key (checked with gitleaks 8.30.1).
let gitleaksGoogleRule = "gcp-api-key"

/// Hits with their secret part (internal: never leaves this module).
let private scanValues (cfg: Config) (path: string option) (honour: string -> bool) (text: string) : (Hit * string) list =
    if String.IsNullOrEmpty text then []
    elif path |> Option.exists (fun p -> cfg.AllowPaths |> List.exists (fun g -> globMatches g p)) then []
    else
        let firebase = not cfg.StrictFirebase && path |> Option.exists isFirebaseFile
        let hits = ResizeArray<Hit * string>()
        for r in rules.Value do
            let cmp = if r.PrefilterIgnoreCase then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal
            if r.Prefilters |> List.exists (fun f -> text.Contains(f, cmp)) then
                for m in r.Rx.Value.Matches(text) do
                    let g =
                        [ m.Groups["s"]; m.Groups["s1"]; m.Groups["s2"] ]
                        |> List.tryFind (fun g -> g.Success)
                    let secret = match g with Some g -> g.Value | None -> m.Value
                    let line, lineText = lineAt text m.Index
                    let valueOk =
                        if r.Generic then
                            let key = if m.Groups["k"].Success then m.Groups["k"].Value else ""
                            genericRandom key secret (if r.MinEntropy < 3.5 then 12 else 16) r.MinEntropy
                        else not (isPlaceholder secret) && entropy secret >= r.MinEntropy
                    let ok =
                        valueOk
                        && r.Check secret lineText
                        && (r.Id <> "jwt" || jwtHeaderOk lineText m.Value)
                        && not (firebase && (r.Id = "google-api-key" || googleKeyRx.Value.IsMatch secret))
                        && not (cfg.AllowPatterns |> List.exists (fun a -> try a.IsMatch secret || a.IsMatch m.Value with _ -> false))
                        && not (lineText.Contains(allowMarker) && honour lineText)
                    if ok && not (hits |> Seq.exists (fun (h, _) -> h.Rule = r.Id && h.Line = line)) then
                        hits.Add({ Rule = r.Id; Line = line }, secret)
        hits |> Seq.sortBy (fun (h, _) -> h.Line) |> Seq.toList

/// Scan `text`. `path`: the file the text is for (allow.paths, the Firebase exception); `honour`: given a line holding
/// `gitleaks:allow`, whether that marker counts (the caller decides who wrote it). Hits are distinct (rule, line), in order.
let scanWith (cfg: Config) (path: string option) (honour: string -> bool) (text: string) : Hit list =
    scanValues cfg path honour text |> List.map fst

/// F4: like `scanWith`, but a hit whose value is already in `existing` (the file on disk, the Edit `old_string`) is not
/// new and does not count: an edit next to an existing fixture token passes, a new token is still a hit.
let scanNew (cfg: Config) (path: string option) (honour: string -> bool) (existing: string) (text: string) : Hit list =
    scanValues cfg path honour text
    |> List.filter (fun (_, v) -> String.IsNullOrEmpty existing || not (existing.Contains(v, StringComparison.Ordinal)))
    |> List.map fst

/// Scan with no allow configuration; inline markers are never honoured.
let scan (text: string) : Hit list = scanWith emptyConfig None (fun _ -> false) text

/// Spec 016 FR-030: removes the secret part of every built-in hit from `text` (all its occurrences, longest first) and
/// returns the new text and the number of spans removed. A span becomes `[redacted:<rule>]`. No allow configuration, inline
/// markers are never honoured. Callers rescan the result: a leftover hit means the text is not safe to keep.
let redact (text: string) : string * int =
    let values =
        scanValues emptyConfig None (fun _ -> false) text
        |> List.map (fun (h, v) -> v, h.Rule)
        |> List.filter (fun (v, _) -> v <> "")
        |> List.distinctBy fst
        |> List.sortWith (fun (a, _) (b, _) -> match compare b.Length a.Length with 0 -> String.CompareOrdinal(a, b) | c -> c)
    let mutable t = text
    let mutable n = 0
    for (v, rule) in values do
        let mutable i = t.IndexOf(v, StringComparison.Ordinal)
        while i >= 0 do
            n <- n + 1
            t <- t.Substring(0, i) + "[redacted:" + rule + "]" + t.Substring(i + v.Length)
            i <- t.IndexOf(v, i, StringComparison.Ordinal)
    t, n

/// `rule on line n, …` (at most 5), never a value.
let describeHits (hits: Hit list) : string =
    let shown = hits |> List.truncate 5 |> List.map (fun h -> $"{h.Rule} on line {h.Line}")
    let more = if hits.Length > 5 then $", and {hits.Length - 5} more" else ""
    String.Join(", ", shown) + more

// ---------------------------------------------------------------------------
// Protected secret files (pure)
// ---------------------------------------------------------------------------

/// Files whose content is secret material: never read into the conversation by an agent.
let defaultProtectedFiles =
    [ ".env"; ".env.*"; ".envrc"; "*.pem"; "*.crt"; "*.cer"; "*.key"; "*.pfx"; "*.p12"; "id_rsa*"; "id_dsa*"; "id_ecdsa*"; "id_ed25519*"
      ".netrc"; "_netrc"; ".npmrc"; ".pypirc"; ".git-credentials"; "credentials"; "credentials.json"; "secrets.json"; "secrets.yml"
      "secrets.yaml"; "local.settings.json"; "*.tfvars"; "*.tfvars.json"; "terraform.tfstate"; "terraform.tfstate.*"; "kubeconfig"
      "*.kubeconfig"; ".kube/config"; ".docker/config.json" ]

/// F6: certificate and key files readable when their content holds PEM blocks and no private-key block.
let contentCheckedFiles = [ "*.pem"; "*.crt"; "*.cer"; "*.key" ]

/// F6: settings files readable when git tracks them and the built-in patterns find nothing in them.
let trackedCheckedFiles = [ ".env"; ".env.*"; ".envrc"; ".npmrc"; ".pypirc"; "*.tfvars"; "*.tfvars.json" ]

/// Never protected: example and template copies, public keys.
let defaultReadableFiles = [ "*.example"; "*.sample"; "*.template"; "*.dist"; "*.pub" ]

/// The protected-file glob a path matches (after the readable exceptions), else None.
let protectedFileOf (cfg: Config) (path: string) : string option =
    let p = path.Trim().Trim('"', '\'')
    if p = "" || p.EndsWith("/") || p.EndsWith("\\") then None
    elif (defaultReadableFiles @ cfg.ReadableFiles) |> List.exists (fun g -> globMatches g p) then None
    else (defaultProtectedFiles @ cfg.ProtectedFiles) |> List.tryFind (fun g -> globMatches g p)

let private neutralSamples = [ "README.md"; "src/app.ts"; "main.py"; "docs/guide.md"; "package.json" ]
let private secretSamples = [ ".env"; ".env.local"; "id_rsa"; "server.pem"; "tls.key"; "cert.pfx"; "credentials"; "secrets.json"; "prod.tfvars"; ".npmrc" ]

/// A Grep `glob` aimed at secret files: it matches a protected sample name and no ordinary file name (so `*` and `**/*`
/// pass, `.env*` and `*.pem` do not).
let globTargetsSecrets (cfg: Config) (glob: string) : bool =
    let g = glob.Trim()
    let hitsSecret = secretSamples |> List.exists (fun s -> globMatches g s && (protectedFileOf cfg s).IsSome)
    let hitsNeutral = neutralSamples |> List.exists (fun s -> globMatches g s)
    hitsSecret && not hitsNeutral

// ---------------------------------------------------------------------------
// Bash commands (pure)
// ---------------------------------------------------------------------------

/// A `$` that the shell does not expand (inside single quotes, or escaped as `\$`) is kept as this character in the words
/// of `commandSegments`, so a literal `'$TOKEN'` is never taken for a variable reference.
let literalDollar = '\u0001'

/// Split a command line into segments (at `;`, `&&`, `||`, `|`, `&`, line breaks outside quotes) of words (quotes
/// removed). Redirections stay words (`<`, `<file`, `>`, `>>file`); an unquoted `<` or `>` also starts a new word
/// (`cat<.env` is `cat`, `<.env`). A literal `$` (single quotes, `\$`) becomes `literalDollar`.
let commandSegments (c: string) : string list list =
    let segs = ResizeArray<string list>()
    let words = ResizeArray<string>()
    let cur = StringBuilder()
    let mutable inWord = false
    let mutable q = '\000'
    let endWord () =
        if inWord then
            words.Add(cur.ToString())
            cur.Clear() |> ignore
            inWord <- false
    let endSeg () =
        endWord ()
        if words.Count > 0 then segs.Add(words |> Seq.toList)
        words.Clear()
    let mutable i = 0
    while i < c.Length do
        let ch = c[i]
        if q <> '\000' then
            if ch = q then q <- '\000'
            elif ch = '$' && q = '\'' then cur.Append(literalDollar) |> ignore
            else cur.Append(ch) |> ignore
            i <- i + 1
        elif ch = '\'' || ch = '"' then
            q <- ch
            inWord <- true
            i <- i + 1
        elif ch = '\\' && i + 1 < c.Length && c[i + 1] <> '\n' && c[i + 1] <> '\r' then
            cur.Append(if c[i + 1] = '$' then literalDollar else c[i + 1]) |> ignore
            inWord <- true
            i <- i + 2
        elif ch = '<' || ch = '>' then
            // A redirection operator starts its own word, unless the word so far is a file descriptor or operator (`2>`, `>>`).
            if inWord && not (cur.ToString() |> Seq.forall (fun x -> Char.IsDigit x || x = '<' || x = '>')) then endWord ()
            cur.Append(ch) |> ignore
            inWord <- true
            i <- i + 1
        elif ch = ';' || ch = '|' || ch = '&' || ch = '\n' || ch = '(' || ch = ')' then
            endSeg ()
            i <- i + 1
        elif Char.IsWhiteSpace ch then
            endWord ()
            i <- i + 1
        else
            cur.Append(ch) |> ignore
            inWord <- true
            i <- i + 1
    endSeg ()
    segs |> Seq.toList

let private readers =
    set [ "cat"; "tac"; "nl"; "less"; "more"; "most"; "head"; "tail"; "bat"; "batcat"; "type"; "get-content"; "gc"; "sed"; "awk"
          "gawk"; "grep"; "egrep"; "fgrep"; "rg"; "ag"; "strings"; "xxd"; "od"; "hexdump"; "base64"; "cut"; "sort"; "uniq"; "jq"
          "yq"; "select-string"; "sls"; "cp"; "scp"; "curl"; "diff" ]

/// Readers whose first operand is a pattern or script, not a file.
let private patternFirst = set [ "grep"; "egrep"; "fgrep"; "rg"; "ag"; "sed"; "awk"; "gawk"; "jq"; "yq"; "select-string"; "sls" ]

let private secretWords = set [ "TOKEN"; "TOKENS"; "SECRET"; "SECRETS"; "PASSWORD"; "PASSWORDS"; "PASSWD"; "APIKEY"; "CREDENTIAL"; "CREDENTIALS"; "PAT" ]
let private secretPairs = set [ "API", "KEY"; "PRIVATE", "KEY"; "ACCESS", "KEY"; "SECRET", "KEY"; "CONNECTION", "STRING"; "AUTH", "KEY"; "CLIENT", "SECRET" ]
let private notValueEnds = set [ "FILE"; "PATH"; "URL"; "URI"; "NAME"; "HEADER"; "DIR"; "ID"; "KEYID"; "ENDPOINT"; "HOST"; "PORT"; "EXPIRY"; "EXPIRES"; "TTL"; "LENGTH"; "COUNT" ]

/// F7: a variable name that holds a secret value: one of its words (split at `_` and camel humps) is a secret word
/// (`GITHUB_TOKEN`, `DB_PASSWORD`, `apiKey`, `API_KEY`), and its last word does not name a location or label
/// (`*_FILE`, `*_PATH`, `*_URL`, `*_NAME`, `*_HEADER`). `TOKENIZERS_PARALLELISM` is no secret variable.
let isSecretVarName (name: string) : bool =
    let camel = Regex.Replace(name, @"([a-z0-9])([A-Z])", "$1_$2")
    let words = camel.ToUpperInvariant().Split([| '_'; '-' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList
    match words with
    | [] -> false
    | _ when notValueEnds.Contains(List.last words) && words.Length > 1 -> false
    | _ ->
        words |> List.exists secretWords.Contains
        || words |> List.pairwise |> List.exists secretPairs.Contains

let private varRefRx = lazy (Regex(@"\$\{?(?:env:)?([A-Za-z_][A-Za-z0-9_]*)|%([A-Za-z_][A-Za-z0-9_]*)%", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant))

let private cmdName (w: string) =
    let n = w.Replace('\\', '/')
    let b = n.Substring(n.LastIndexOf('/') + 1).ToLowerInvariant()
    if b.EndsWith(".exe") then b.Substring(0, b.Length - 4) else b

/// The words of a segment after leading assignments and wrappers (`FOO=1`, `sudo`, `command`, `exec`, `time`, `nohup`,
/// `xargs` and its flags).
let private commandWords (seg: string list) : string list =
    let rec skip (ws: string list) =
        match ws with
        | w :: rest when w.Contains('=') && not (w.StartsWith("-")) && Regex.IsMatch(w, @"^[A-Za-z_][A-Za-z0-9_]*=") -> skip rest
        | w :: rest when List.contains (cmdName w) [ "sudo"; "command"; "exec"; "time"; "nohup"; "builtin"; "doas" ] -> skip rest
        | w :: rest when cmdName w = "xargs" -> skip (rest |> List.skipWhile (fun x -> x.StartsWith("-")))
        | ws -> ws
    skip seg

/// Why a Bash command prints secret material, else None. `isProtected` tests a path that is read now (the IO-aware
/// check in the hooks); `isProtectedName` tests a path by its name only (`git show <rev>:<path>`, whose content is not
/// the file on disk).
let printsSecretWith (isProtected: string -> string option) (isProtectedName: string -> string option) (command: string) : string option =
    let segs = commandSegments command
    let fileHit (w: string) =
        let w = w.TrimStart('<', '@').Trim()
        if w = "" || w.StartsWith("-") then None else isProtected w |> Option.map (fun g -> w, g)
    let checkSeg (seg: string list) : string option =
        let words = commandWords seg
        let lowerAll = words |> List.map (fun a -> a.ToLowerInvariant())
        let hasAll (w: string) = List.contains w lowerAll
        // A bare variable as the command (`$env:GITHUB_TOKEN` in PowerShell prints it; `$GITHUB_TOKEN` in bash prints it in
        // the "command not found" error).
        let bareVar =
            match words with
            | first :: _ ->
                let m = Regex.Match(first, @"^\$\{?(?:env:)?([A-Za-z_][A-Za-z0-9_]*)\}?$", RegexOptions.IgnoreCase)
                if m.Success && isSecretVarName m.Groups[1].Value then Some m.Groups[1].Value else None
            | [] -> None
        match bareVar with
        | Some v -> Some $"it prints the secret variable {v}"
        | None ->
        // Input redirection from a protected file, in any command.
        let redirect =
            seg
            |> List.pairwise
            |> List.tryPick (fun (a, b) -> if a = "<" then fileHit b else None)
            |> Option.orElse (seg |> List.tryPick (fun w -> if w.StartsWith("<") && w.Length > 1 && not (w.StartsWith("<<")) then fileHit w else None))
        match redirect with
        | Some(f, g) -> Some $"it reads the protected secret file {f} ({g})"
        | None ->
        match words with
        | [] -> None
        | first :: args ->
            let name = cmdName first
            let lower = args |> List.map (fun a -> a.ToLowerInvariant())
            let has (w: string) = List.contains w lower
            let operands = args |> List.filter (fun a -> not (a.StartsWith("-")) || a = "-")
            if readers.Contains name then
                let usesE = args |> List.exists (fun a -> a = "-e" || a = "-f" || a.StartsWith("--regexp") || a.StartsWith("--file") || a = "-Pattern")
                let files =
                    if patternFirst.Contains name && not usesE then operands |> List.skip (min 1 operands.Length)
                    // cp/scp: only the sources count (`cp .env.example .env` writes the secret file, it reads none)
                    elif (name = "cp" || name = "scp") && operands.Length > 1 then operands |> List.take (operands.Length - 1)
                    else operands
                match files |> List.tryPick fileHit with
                | Some(f, g) -> Some $"it reads the protected secret file {f} ({g})"
                | None -> None
            elif name = "printenv" then
                match operands with
                | [] -> Some "printenv prints every environment variable, secrets included"
                | vs when vs |> List.exists isSecretVarName -> Some "printenv of a secret variable"
                | _ -> None
            elif name = "env" then
                // `env` with only flags and assignments dumps the environment; `env FOO=1 cmd` runs cmd.
                let rec rest (ws: string list) =
                    match ws with
                    | ("-u" | "--unset") :: _ :: t -> rest t
                    | w :: t when w.StartsWith("-") -> rest t
                    | w :: t when Regex.IsMatch(w, @"^[A-Za-z_][A-Za-z0-9_]*=") -> rest t
                    | ws -> ws
                if (rest args).IsEmpty then Some "env with no command prints every environment variable, secrets included" else None
            elif name = "set" && args.IsEmpty then Some "set with no arguments prints every shell variable, secrets included"
            elif (name = "export" || name = "declare" || name = "typeset") && (args.IsEmpty || args |> List.forall (fun a -> a = "-p" || a = "-x" || a = "-px" || a = "-xp")) then
                Some $"{name} with no names prints the exported variables, secrets included"
            elif (name = "get-childitem" || name = "gci" || name = "dir" || name = "ls") && lower |> List.exists (fun a -> a = "env:" || a = "env:\\" || a = "env:/") then
                Some "listing env: prints every environment variable, secrets included"
            elif List.contains name [ "echo"; "printf"; "write-output"; "write-host"; "print" ] then
                let refs =
                    [ for a in args do
                          for m in varRefRx.Value.Matches(a) do
                              let v = if m.Groups[1].Success then m.Groups[1].Value else m.Groups[2].Value
                              if isSecretVarName v then yield v ]
                match refs with
                | v :: _ -> Some $"it prints the secret variable {v}"
                | [] -> None
            elif name = "dotnet" && hasAll "user-secrets" && (hasAll "list" || hasAll "get") then
                Some "dotnet user-secrets list prints the stored secrets"
            elif name = "kubectl" && has "get" && lower |> List.exists (fun a -> a = "secret" || a = "secrets" || a.StartsWith("secret/") || a.StartsWith("secrets/"))
                 && (lower |> List.exists (fun a -> a = "-o" || a = "--output" || a.StartsWith("-o=") || a.StartsWith("--output=") || a.StartsWith("-ojson") || a.StartsWith("-oyaml") || a.StartsWith("-ojsonpath") || a.StartsWith("-ogo-template"))) then
                Some "kubectl get secret -o yaml|json|jsonpath prints the secret values"
            elif name = "az" && has "keyvault" && has "secret" && has "show" then Some "az keyvault secret show prints the secret value"
            elif name = "aws" && has "secretsmanager" && has "get-secret-value" then Some "aws secretsmanager get-secret-value prints the secret value"
            elif name = "aws" && has "ssm" && (has "get-parameter" || has "get-parameters" || has "get-parameters-by-path") && has "--with-decryption" then
                Some "aws ssm get-parameter --with-decryption prints a secret parameter"
            elif (name = "docker" && has "compose" && has "config") || (name = "docker-compose" && has "config") then
                Some "docker compose config prints the resolved environment, secrets included"
            elif name = "git" && (has "show" || has "cat-file") && args |> List.exists (fun a ->
                    let i = a.IndexOf(':')
                    i >= 0 && i < a.Length - 1 && not (a.StartsWith("-")) && (isProtectedName (a.Substring(i + 1))).IsSome) then
                let a = args |> List.find (fun a -> let i = a.IndexOf(':') in i >= 0 && i < a.Length - 1 && not (a.StartsWith("-")) && (isProtectedName (a.Substring(i + 1))).IsSome)
                Some $"git show of {a} prints a protected secret file ({(isProtectedName (a.Substring(a.IndexOf(':') + 1))).Value})"
            elif name = "git" && (has "diff" || (has "log" && (has "-p" || has "--patch")) || has "show" || has "blame") then
                // git diff / log -p / show / blame naming a protected file prints its content.
                match operands |> List.filter (fun a -> a <> "diff" && a <> "log" && a <> "show" && a <> "blame" && a <> "--") |> List.tryPick fileHit with
                | Some(f, g) -> Some $"it prints the protected secret file {f} ({g})"
                | None -> None
            elif name = "gh" && has "auth" && (has "token" || (has "status" && (has "-t" || has "--show-token"))) then
                Some "gh auth token prints the GitHub token"
            elif name = "az" && lower |> List.exists (fun a -> a = "get-access-token") then Some "az account get-access-token prints an access token"
            elif name = "aws" && has "configure" && (has "export-credentials" || (has "get" && lower |> List.exists (fun a -> a.Contains("secret") || a.Contains("session_token")))) then
                Some "aws configure prints a secret credential"
            elif name = "security" && lower |> List.exists (fun a -> a = "find-generic-password" || a = "find-internet-password") && (has "-w" || has "-g") then
                Some "security find-*-password -w prints a keychain password"
            elif (name = "git" && has "credential" && (has "fill" || has "get")) || name.StartsWith("git-credential-") then
                Some "git credential prints stored credentials"
            elif name = "gcloud" && lower |> List.exists (fun a -> a = "print-access-token" || a = "print-identity-token") then
                Some "gcloud auth print-*-token prints a token"
            elif name = "kubectl" && has "config" && has "view" && has "--raw" then Some "kubectl config view --raw prints cluster credentials"
            elif name = "heroku" && has "auth:token" then Some "heroku auth:token prints a token"
            else None
    segs |> List.tryPick checkSeg

/// `printsSecretWith` with one path check for both uses.
let printsSecret (isProtected: string -> string option) (command: string) : string option = printsSecretWith isProtected isProtected command

/// Why a git command skips the pre-commit secret scan (`git commit --no-verify` / `-n`, `-c core.hooksPath=`), else None.
let skipsPreCommit (command: string) : string option =
    commandSegments command
    |> List.tryPick (fun seg ->
        match commandWords seg with
        | g :: args when cmdName g = "git" ->
            let hooksPath = args |> List.pairwise |> List.exists (fun (a, b) -> a = "-c" && b.ToLowerInvariant().StartsWith("core.hookspath"))
            if hooksPath then Some "git -c core.hooksPath=… replaces the hooks folder"
            else
                // The subcommand: the first word after git's own options (`-C dir`, `-c k=v`, `--git-dir=…`).
                let rec sub (ws: string list) =
                    match ws with
                    | ("-C" | "-c") :: _ :: t -> sub t
                    | w :: t when w.StartsWith("-") -> sub t
                    | w :: t -> Some(w, t)
                    | [] -> None
                match sub args with
                | Some("commit", rest) ->
                    // Words after -m/-F/-C/-c/--message are values, not flags.
                    let rec flags (ws: string list) =
                        match ws with
                        | ("-m" | "-F" | "-C" | "-c" | "--message" | "--file" | "--author" | "--date" | "-t" | "--template") :: _ :: t -> flags t
                        | w :: t -> w :: flags t
                        | [] -> []
                    let fs = flags rest
                    // `-n` as its own flag or in a cluster of single-letter flags before any flag that takes the rest of the
                    // cluster as its value (`-uno` is -u with the value "no"; `-mn` is -m with the message "n").
                    let takesValue = set [ 'm'; 'F'; 'C'; 'c'; 't'; 'u'; 'S' ]
                    let clusterHasN (f: string) =
                        if not (Regex.IsMatch(f, @"^-[A-Za-z]+$")) then false
                        else
                            let rec go (cs: char list) =
                                match cs with
                                | 'n' :: _ -> true
                                | c :: _ when takesValue.Contains c -> false
                                | _ :: t -> go t
                                | [] -> false
                            go (f.Substring(1) |> Seq.toList)
                    if fs |> List.exists (fun f -> f = "--no-verify" || clusterHasN f) then
                        Some "git commit --no-verify skips the pre-commit hook"
                    else None
                | _ -> None
        | _ -> None)

/// The allowlist files a Bash command writes (redirect target, `tee`, the target of `cp`/`mv`/`install`/`ln`/`rsync`, a
/// file edited in place by `sed -i`/`perl -i`, `truncate`), else None. A cheap extra check: the accepted snapshot is the
/// real control (a change made by any other means is not in effect until the human runs `reins secrets accept`).
let writesAllowlist (command: string) : string option =
    let isAllow (w: string) =
        let n = w.TrimStart('>').Replace('\\', '/')
        let b = n.Substring(n.LastIndexOf('/') + 1).ToLowerInvariant()
        if b = ".gitleaksignore" || b = ".gitleaks.toml" then Some b else None
    commandSegments command
    |> List.tryPick (fun seg ->
        let byRedirect =
            seg |> List.pairwise |> List.tryPick (fun (a, b) -> if a = ">" || a = ">>" || a = ">|" then isAllow b else None)
            |> Option.orElse (seg |> List.tryPick (fun w -> if w.StartsWith(">") && w.TrimStart('>', '|').Length > 0 then isAllow (w.TrimStart('>', '|')) else None))
        match byRedirect with
        | Some f -> Some f
        | None ->
            match commandWords seg with
            | t :: args when cmdName t = "tee" -> args |> List.tryPick isAllow
            | t :: args when List.contains (cmdName t) [ "cp"; "mv"; "install"; "ln"; "rsync"; "copy-item"; "move-item"; "copy"; "move" ] ->
                let ops = args |> List.filter (fun a -> not (a.StartsWith("-")))
                // the destination (last operand), or `-t DIR`-style targets are folders (a file named like an allowlist file in them)
                match List.tryLast ops with
                | Some d -> isAllow d
                | None -> None
            | t :: args when (cmdName t = "sed" || cmdName t = "perl") && args |> List.exists (fun a -> a.StartsWith("-i") || a = "--in-place" || a.StartsWith("--in-place=") || (a.StartsWith("-") && not (a.StartsWith("--")) && a.Contains('i') && cmdName t = "perl")) ->
                args |> List.tryPick isAllow
            | t :: args when List.contains (cmdName t) [ "truncate"; "set-content"; "add-content"; "out-file" ] -> args |> List.tryPick isAllow
            | _ -> None)

/// `reins secrets accept` (any spelling: a path-qualified binary, `dotnet … Agentic.Tool.dll`, quoted words): a
/// human-only command, always blocked from the agent's Bash.
let runsSecretsAccept (command: string) : bool =
    commandSegments command
    |> List.exists (fun seg ->
        let ws = commandWords seg
        let rec find (ws: string list) =
            match ws with
            | w :: rest ->
                let n = cmdName w
                let isTool = n = "reins" || n = "reins.exe" || n = "agentic-tool" || n = "agentic-tool.exe" || n = "agentic.tool" || n = "agentic.tool.dll"
                if isTool then
                    let r = rest |> List.skipWhile (fun a -> a = "--" || a.StartsWith("-"))
                    match r with
                    | "secrets" :: t -> List.contains "accept" t
                    | _ -> find rest
                else find rest
            | [] -> false
        find ws)
    || Regex.IsMatch(command, @"(?:agentic[-.]tool|reins)(?:\.exe|\.dll)?['""]?\s+(?:--\s+)?['""]?secrets['""]?\s+['""]?accept", RegexOptions.IgnoreCase)

/// `reins prior-work answer ...` (any spelling, like `runsSecretsAccept`): the human's answer to the prior-work gate
/// (spec 016 Q-P11), blocked from the agent's Bash.
let runsPriorWorkAnswer (command: string) : bool =
    commandSegments command
    |> List.exists (fun seg ->
        let ws = commandWords seg
        let rec find (ws: string list) =
            match ws with
            | w :: rest ->
                let n = cmdName w
                if n = "reins" || n = "reins.exe" || n = "agentic-tool" || n = "agentic-tool.exe" || n = "agentic.tool" || n = "agentic.tool.dll" then
                    match rest |> List.skipWhile (fun a -> a = "--" || a.StartsWith("-")) with
                    | "prior-work" :: t -> List.contains "answer" t
                    | _ -> find rest
                else find rest
            | [] -> false
        find ws)
    || Regex.IsMatch(command, @"(?:agentic[-.]tool|reins)(?:\.exe|\.dll)?['""]?\s+(?:--\s+)?['""]?prior-work['""]?\s+['""]?answer", RegexOptions.IgnoreCase)

// ---------------------------------------------------------------------------
// Edits (pure): the allowlist files and the manifest's secrets section are the human's
// ---------------------------------------------------------------------------

/// The gitleaks allowlist files (any folder): edited only by the human.
let isAllowlistFile (path: string) : bool =
    let n = path.Replace('\\', '/')
    let b = n.Substring(n.LastIndexOf('/') + 1).ToLowerInvariant()
    b = ".gitleaksignore" || b = ".gitleaks.toml"

/// Apply Edit/MultiEdit replacements in order (first occurrence unless replace_all).
let applyEdits (text: string) (edits: (string * string * bool) list) : string =
    edits
    |> List.fold
        (fun (t: string) (o, n, all) ->
            if o = "" then t
            elif all then t.Replace(o, n)
            else
                match t.IndexOf(o, StringComparison.Ordinal) with
                | -1 -> t
                | i -> t.Substring(0, i) + n + t.Substring(i + o.Length))
        text

let private secretsNode (text: string) : Result<JsonNode option, unit> =
    try
        match JsonNode.Parse(text, documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)) with
        | :? JsonObject as o ->
            match o["orchestration"] with
            | :? JsonObject as orch -> Ok(match orch["secrets"] with null -> None | n -> Some n)
            | _ -> Ok None
        | _ -> Error()
    with _ -> Error()

/// The manifest's `orchestration.secrets` differs between two texts (an unparsable result that mentions "secrets"
/// counts as changed).
let secretsSectionChanged (before: string) (after: string) : bool =
    match secretsNode before, secretsNode after with
    | Ok a, Ok b ->
        match a, b with
        | None, None -> false
        | Some x, Some y -> not (JsonNode.DeepEquals(x, y))
        | _ -> true
    | _, Error() -> after.Contains("\"secrets\"")
    | Error(), Ok b -> b.IsSome

// ---------------------------------------------------------------------------
// The accepted allowlist snapshot (per-user state, F2)
//
// `<state>/runs/<project-id>/secrets-allowlist/`:
//   accepted.json      what was accepted: hashes of the project's .gitleaks.toml, the configs it extends and
//                      .gitleaksignore, the normal form of orchestration.secrets, when and by what (apply, update,
//                      secrets accept)
//   config.toml        the --config of every scan: the accepted .gitleaks.toml with its [extend] path pointed at the
//                      snapshot copy (extend-1.toml, extend-2.toml), or the default rules when the project has none
//   ignore/.gitleaksignore   the accepted .gitleaksignore (the --gitleaks-ignore-path folder)
//   accept.log         one JSON line per accept (what changed, counts; never a value)
// Written only by apply/update when none exists yet and by `reins secrets accept`; never by a hook or step done.
// ---------------------------------------------------------------------------

/// The project's id in the per-user state: the same text as `RunGuard.projectId` (RunGuard compiles after this module;
/// a unit test keeps the two equal).
let projectKey (root: string) : string =
    let real = try PathSafety.onDiskCase (PathSafety.realPath root) with _ -> Path.GetFullPath root
    let canon = real.Normalize(NormalizationForm.FormC).Replace('\\', '/').TrimEnd('/')
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes canon)).ToLowerInvariant().Substring(0, 32)

let snapshotDir (project: string) : string = Path.Combine(Registry.userRunsDirectory (), projectKey project, "secrets-allowlist")

let private maxAllowlistBytes = 1024L * 1024L

let private shaText (s: string) : string = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes s)).ToLowerInvariant()

/// An allowlist file's text (None: absent, a link, over 1 MB or unreadable).
let private readAllowFile (path: string) : string option =
    try
        if File.Exists path && not (PathSafety.isLink path) && FileInfo(path).Length <= maxAllowlistBytes then Some(File.ReadAllText path)
        else None
    with _ -> None

let private extendHeaderRx = Regex(@"^\[\s*extend\s*\]", RegexOptions.CultureInvariant)
let private extendPathRx = Regex(@"^path\s*=\s*(?:""((?:[^""\\]|\\.)*)""|'([^']*)')", RegexOptions.CultureInvariant)
let private useDefaultRx = Regex(@"^useDefault\s*=\s*true\b", RegexOptions.CultureInvariant)

/// The `[extend]` table of a gitleaks config: (path as written, useDefault = true).
let extendOf (toml: string) : string option * bool =
    let mutable inExtend = false
    let mutable path = None
    let mutable useDefault = false
    for raw in toml.Replace("\r\n", "\n").Split('\n') do
        let l = raw.Trim()
        if l.StartsWith("[") then inExtend <- extendHeaderRx.IsMatch l
        elif inExtend then
            let m = extendPathRx.Match l
            if m.Success then
                path <- Some(if m.Groups[1].Success then m.Groups[1].Value.Replace("\\\\", "\\").Replace("\\\"", "\"") else m.Groups[2].Value)
            if useDefaultRx.IsMatch l then useDefault <- true
    path, useDefault

/// The config text with its `[extend] path` replaced by `newPath`.
let withExtendPath (toml: string) (newPath: string) : string =
    let esc = newPath.Replace("\\", "\\\\").Replace("\"", "\\\"")
    let mutable inExtend = false
    let lines =
        toml.Replace("\r\n", "\n").Split('\n')
        |> Array.map (fun raw ->
            let l = raw.Trim()
            if l.StartsWith("[") then
                inExtend <- extendHeaderRx.IsMatch l
                raw
            elif inExtend && extendPathRx.IsMatch l then $"path = \"{esc}\""
            else raw)
    String.Join("\n", lines)

/// gitleaks resolves a relative `[extend] path` against the folder it is started in; the human runs it in the project
/// root, so the snapshot resolves it there.
let private resolveExtend (project: string) (p: string) : string =
    if Path.IsPathRooted p then Path.GetFullPath p else Path.GetFullPath(Path.Combine(project, p))

/// The project's allowlist as it is now (read only).
type AllowState =
    { Toml: string option
      /// The configs `[extend] path` names, in order (at most 2 levels): resolved path and text (None: missing).
      Extends: (string * string option) list
      Ignore: string option
      Section: JsonObject option }

let currentAllowlist (project: string) : AllowState =
    let toml = readAllowFile (Path.Combine(project, ".gitleaks.toml"))
    let extends =
        let rec chain (text: string option) (depth: int) =
            match text with
            | Some t when depth < 2 ->
                match fst (extendOf t) with
                | Some p ->
                    let full = resolveExtend project p
                    let body = readAllowFile full
                    (full, body) :: chain body (depth + 1)
                | None -> []
            | _ -> []
        chain toml 0
    { Toml = toml
      Extends = extends
      Ignore = readAllowFile (Path.Combine(project, ".gitleaksignore"))
      Section = normalSection (readManifest project) }

/// The default rules apply: the config is absent, or it (or the config it extends, one level, as gitleaks 8.30.1 merges
/// them) sets `[extend] useDefault = true`.
let usesDefaultRules (s: AllowState) : bool =
    match s.Toml with
    | None -> true
    | Some t ->
        snd (extendOf t)
        || (match s.Extends with
            | (_, Some body) :: _ -> snd (extendOf body)
            | _ -> false)

let private ignoreEntries (text: string option) : string list =
    match text with
    | None -> []
    | Some t -> t.Replace("\r\n", "\n").Split('\n') |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "" && not (l.StartsWith("#"))) |> Array.toList

let private lineCount (text: string option) = match text with None -> 0 | Some t -> t.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Length

let private optSha (t: string option) : JsonNode | null = match t with Some x -> JsonValue.Create(shaText x) :> JsonNode | None -> null

let private metaOf (s: AllowState) (by: string) (now: DateTime) : JsonObject =
    let o = JsonObject()
    o["v"] <- JsonValue.Create(1)
    o["accepted_at"] <- JsonValue.Create(now.ToUniversalTime().ToString("o"))
    o["by"] <- JsonValue.Create(by)
    o["toml_sha"] <- optSha s.Toml
    let ex = JsonArray()
    for (p, body) in s.Extends do
        let e = JsonObject()
        e["path"] <- JsonValue.Create(p)
        e["sha"] <- optSha body
        ex.Add(e)
    o["extends"] <- ex
    o["ignore_sha"] <- optSha s.Ignore
    o["section"] <- (match s.Section with Some x -> x.DeepClone() | None -> null)
    o["uses_default"] <- JsonValue.Create(usesDefaultRules s)
    o["ignore_entries"] <- JsonValue.Create((ignoreEntries s.Ignore).Length)
    o["toml_lines"] <- JsonValue.Create(lineCount s.Toml)
    o

let private metaStr (o: JsonObject) (k: string) : string option =
    match o[k] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None)
    | _ -> None

/// What differs between the accepted snapshot (`accepted.json`) and the project now: the names of the changed items.
let allowlistDiff (meta: JsonObject) (now: AllowState) : string list =
    let sha (t: string option) = t |> Option.map shaText
    let exBefore =
        match meta["extends"] with
        | :? JsonArray as a -> [ for e in a do match e with :? JsonObject as o -> yield (defaultArg (metaStr o "path") ""), metaStr o "sha" | _ -> () ]
        | _ -> []
    let exNow = now.Extends |> List.map (fun (p, b) -> p, sha b)
    let sectionText (n: JsonNode | null) = match n with null -> "" | n -> n.ToJsonString()
    [ if metaStr meta "toml_sha" <> sha now.Toml then yield ".gitleaks.toml"
      if exBefore <> exNow then
          let names = (exBefore @ exNow) |> List.map fst |> List.distinct |> List.filter (fun p -> List.tryFind (fun (q, _) -> q = p) exBefore <> List.tryFind (fun (q, _) -> q = p) exNow)
          yield $"""the config .gitleaks.toml extends ({String.Join(", ", names)})"""
      if metaStr meta "ignore_sha" <> sha now.Ignore then yield ".gitleaksignore"
      if sectionText meta["section"] <> sectionText (match now.Section with Some s -> s :> JsonNode | None -> null) then
          yield "orchestration.secrets in pipeline.manifest.json" ]

/// The accepted snapshot of a project.
type Snapshot =
    { Dir: string
      Meta: JsonObject
      Config: Config
      /// The `--config` file of every scan.
      ConfigToml: string
      /// The `--gitleaks-ignore-path` folder (holds `.gitleaksignore` when one was accepted).
      IgnoreDir: string }

let readSnapshot (project: string) : Snapshot option =
    try
        let dir = snapshotDir project
        let metaPath = Path.Combine(dir, "accepted.json")
        let cfg = Path.Combine(dir, "config.toml")
        if File.Exists metaPath && File.Exists cfg && (Registry.userStateProblem metaPath).IsNone then
            match JsonNode.Parse(File.ReadAllText metaPath) with
            | :? JsonObject as m ->
                let section = match m["section"] with :? JsonObject as s -> Some s | _ -> None
                Some
                    { Dir = dir
                      Meta = m
                      Config = configOf (sectionManifest section)
                      ConfigToml = cfg
                      IgnoreDir = Path.Combine(dir, "ignore") }
            | _ -> None
        else None
    with _ -> None

/// The configuration every check uses: the accepted snapshot's `orchestration.secrets`; no snapshot (or no project):
/// the built-in defaults with no allowlist. Never the manifest as it is now.
let loadConfig (project: string option) : Config =
    match project |> Option.bind readSnapshot with
    | Some s -> s.Config
    | None -> emptyConfig

let acceptCommand = "reins secrets accept"

/// The line added to a block or refusal when the project's allowlist differs from the accepted one (None: no difference).
let allowlistNoteOf (project: string) : string option =
    try
        let now = currentAllowlist project
        match readSnapshot project with
        | Some s ->
            match allowlistDiff s.Meta now with
            | [] -> None
            | changed ->
                Some $"""the allowlist changed since the human last accepted it ({String.Join("; ", changed)}); the change is not in effect until the human runs {acceptCommand} in a terminal"""
        | None ->
            if now.Toml.IsSome || now.Ignore.IsSome || now.Section.IsSome then
                Some $"no allowlist has been accepted for this project yet, so .gitleaks.toml, .gitleaksignore and orchestration.secrets are not in effect until the human runs {acceptCommand} in a terminal"
            else None
    with _ -> None

let allowlistNote (project: string option) : string option = project |> Option.bind allowlistNoteOf

/// What `secrets accept` (or the first apply/update) prints about each allowlist item: names and counts, never a value.
let private describeChange (before: JsonObject option) (oldIgnore: string option) (now: AllowState) : string list =
    let wasToml = before |> Option.bind (fun m -> metaStr m "toml_sha")
    let wasLines = before |> Option.bind (fun m -> match m["toml_lines"] with :? JsonValue as v -> Some(v.GetValue<int>()) | _ -> None) |> Option.defaultValue 0
    let tomlLine =
        match wasToml, now.Toml with
        | None, None -> ".gitleaks.toml: none"
        | None, Some t -> $"""{".gitleaks.toml"}: added ({lineCount (Some t)} lines)"""
        | Some _, None -> ".gitleaks.toml: removed"
        | Some a, Some t when a = shaText t -> $".gitleaks.toml: unchanged ({lineCount (Some t)} lines)"
        | Some _, Some t -> $".gitleaks.toml: changed ({lineCount (Some t)} lines, was {wasLines})"
    let extLines =
        now.Extends |> List.map (fun (p, b) -> match b with Some t -> $"extended config {p}: {lineCount (Some t)} lines" | None -> $"extended config {p}: MISSING")
    let oldE = ignoreEntries oldIgnore
    let newE = ignoreEntries now.Ignore
    let added = newE |> List.filter (fun e -> not (List.contains e oldE)) |> List.length
    let removed = oldE |> List.filter (fun e -> not (List.contains e newE)) |> List.length
    let ignoreLine =
        match oldIgnore, now.Ignore with
        | None, None -> ".gitleaksignore: none"
        | _ when added = 0 && removed = 0 && (oldIgnore |> Option.map shaText) = (now.Ignore |> Option.map shaText) -> $".gitleaksignore: unchanged ({newE.Length} entries)"
        | _ -> $".gitleaksignore: {newE.Length} entries, was {oldE.Length} ({added} added, {removed} removed)"
    let count (s: JsonNode | null) (path: string list) =
        let mutable n = s
        for k in path do n <- (match n with :? JsonObject as o -> o[k] | _ -> null)
        match n with :? JsonArray as a -> a.Count | :? JsonValue -> 1 | _ -> 0
    let secBefore = before |> Option.map (fun m -> m["section"]) |> Option.defaultValue null
    let secNow: JsonNode | null = match now.Section with Some s -> s | None -> null
    let keys = [ [ "allow"; "paths" ], "allow.paths"; [ "allow"; "patterns" ], "allow.patterns"; [ "protected_files" ], "protected_files"; [ "readable_files" ], "readable_files"; [ "strict_firebase" ], "strict_firebase" ]
    let parts = keys |> List.choose (fun (p, name) -> let a, b = count secBefore p, count secNow p in if a <> b then Some $"{name} {a} -> {b}" else None)
    let same = (match secBefore with null -> "" | n -> n.ToJsonString()) = (match secNow with null -> "" | n -> n.ToJsonString())
    let sectionLine =
        if same then "orchestration.secrets: unchanged"
        elif parts.IsEmpty then "orchestration.secrets: changed (same counts, different entries)"
        else $"""orchestration.secrets: changed ({String.Join(", ", parts)})"""
    [ tomlLine ] @ extLines @ [ ignoreLine; sectionLine ]

/// The WARN lines about an allowlist: a config that replaces the default rules, an extended config that is missing.
let allowlistWarnings (s: AllowState) : string list =
    [ if s.Toml.IsSome && not (usesDefaultRules s) then
          yield "WARN .gitleaks.toml does not extend the default rules ([extend] useDefault = true is missing): gitleaks then uses only the rules written in this file, so every default detection (cloud keys, tokens, private keys and the rest) is switched off at step done and at commit. Add [extend] useDefault = true unless that is what you want."
      for (p, b) in s.Extends do
          if b.IsNone then yield $"WARN .gitleaks.toml extends {p}, which does not exist (or is a link or over 1 MB): every step done and commit scan fails until it is there" ]

/// Write the snapshot of the project's allowlist as it is now (by: "apply" | "update" | "secrets accept"). Returns the
/// lines describing what was accepted.
let takeSnapshot (project: string) (by: string) (now: DateTime) : Result<string list, string> =
    let dir = snapshotDir project
    let before = readSnapshot project
    let oldIgnore = before |> Option.bind (fun s -> readAllowFile (Path.Combine(s.IgnoreDir, ".gitleaksignore")))
    let state = currentAllowlist project
    let w (name: string) (text: string) = Registry.writeUserState (Path.Combine(dir, name)) text
    let results = ResizeArray<Result<unit, string>>()
    // The extended configs, deepest first, each pointed at the next snapshot copy.
    let extendCopies = state.Extends |> List.mapi (fun i (_, b) -> Path.Combine(dir, $"extend-{i + 1}.toml"), b)
    let rewritten (text: string) (next: int) =
        match List.tryItem next extendCopies with
        | Some(copy, Some _) -> withExtendPath text copy
        | _ -> text
    extendCopies
    |> List.iteri (fun i (copy, body) ->
        match body with
        | Some t -> results.Add(Registry.writeUserState copy (rewritten t (i + 1)))
        | None -> results.Add(Registry.deleteUserState copy))
    for i in extendCopies.Length + 1 .. 3 do results.Add(Registry.deleteUserState (Path.Combine(dir, $"extend-{i}.toml")))
    let configText =
        match state.Toml with
        | Some t -> rewritten t 0
        | None -> "# reins: the project has no accepted .gitleaks.toml; gitleaks' default rules apply\n[extend]\nuseDefault = true\n"
    results.Add(w "config.toml" configText)
    match state.Ignore with
    | Some t -> results.Add(w (Path.Combine("ignore", ".gitleaksignore")) t)
    | None ->
        results.Add(Registry.deleteUserState (Path.Combine(dir, "ignore", ".gitleaksignore")))
        results.Add(w (Path.Combine("ignore", "README.txt")) "reins: no .gitleaksignore was accepted for this project.\n")
    match results |> Seq.tryPick (fun r -> match r with Error e -> Some e | Ok() -> None) with
    | Some e -> Error e
    | None ->
        let meta = metaOf state by now
        match w "accepted.json" (meta.ToJsonString(JsonSerializerOptions(WriteIndented = true))) with
        | Error e -> Error e
        | Ok() ->
            let changed = match before with Some b -> allowlistDiff b.Meta state | None -> [ "first snapshot" ]
            let log = JsonObject()
            log["at"] <- JsonValue.Create(now.ToUniversalTime().ToString("o"))
            log["by"] <- JsonValue.Create(by)
            let ch = JsonArray()
            for c in changed do ch.Add(JsonValue.Create(c))
            log["changed"] <- ch
            log["ignore_entries"] <- JsonValue.Create((ignoreEntries state.Ignore).Length)
            log["toml_lines"] <- JsonValue.Create(lineCount state.Toml)
            log["uses_default"] <- JsonValue.Create(usesDefaultRules state)
            Registry.appendUserState (Path.Combine(dir, "accept.log")) (log.ToJsonString()) |> ignore
            Ok(describeChange (before |> Option.map (fun b -> b.Meta)) oldIgnore state)

/// apply/update: take the first snapshot when none exists yet (an existing one is never refreshed). Lines to print.
let ensureSnapshot (project: string) (by: string) (now: DateTime) : string list =
    match readSnapshot project with
    | Some _ ->
        match allowlistNoteOf project with
        | Some note -> [ $"WARN secret allowlist: {note}" ]
        | None -> []
    | None ->
        match takeSnapshot project by now with
        | Ok _ -> [ "OK secret allowlist: took the first snapshot of .gitleaks.toml, .gitleaksignore and orchestration.secrets (later changes need reins secrets accept, run by the human)" ] @ allowlistWarnings (currentAllowlist project)
        | Error e -> [ $"WARN secret allowlist: could not take the snapshot ({e}); the checks use the default rules with no allowlist until reins secrets accept succeeds" ]

/// `reins secrets accept [--target DIR]` (human-only): show what changed and take the snapshot. Exit code.
let acceptCli (project: string) (now: DateTime) : int =
    let before = readSnapshot project
    let state = currentAllowlist project
    let unchanged = match before with Some b -> (allowlistDiff b.Meta state).IsEmpty | None -> false
    if unchanged then
        let at = before |> Option.bind (fun b -> metaStr b.Meta "accepted_at") |> Option.defaultValue "?"
        printfn "OK secret allowlist: nothing changed since it was accepted (%s); the snapshot stays as it is" at
        for w in allowlistWarnings state do eprintfn "%s" w
        0
    else
        match takeSnapshot project "secrets accept" now with
        | Error e ->
            eprintfn "reins secrets accept: the snapshot could not be written (%s); the previous one stays in effect" e
            1
        | Ok lines ->
            printfn "reins secrets accept: the allowlist now in effect for %s:" project
            for l in lines do printfn "  %s" l
            for w in allowlistWarnings state do eprintfn "%s" w
            printfn "OK accepted; recorded in the per-user state (%s)" (Path.Combine(snapshotDir project, "accept.log"))
            0

// ---------------------------------------------------------------------------
// gitleaks
// ---------------------------------------------------------------------------

let gitleaksMinVersion = "8.20.0"

/// One gitleaks finding: file (project-relative, `/`), start line, end line (gitleaks' `EndLine`; a multi-line finding
/// such as a PEM key spans several; 0 when the report has none), rule id, and the commit for a history scan. Never a value.
type Finding = { File: string; Line: int; EndLine: int; Rule: string; Commit: string option }

type ScanOutcome =
    | Clean
    | Findings of Finding list
    | ScanFailed of string
    | ScannerMissing

/// Start a program with an argument list (no shell) in `cwd` with extra environment variables (an empty value removes the
/// variable): exit code, or None when it did not start or timed out. Its output is read and dropped (gitleaks' own logs
/// never reach a message). GITLEAKS_CONFIG / GITLEAKS_CONFIG_TOML are removed from its environment, so only the
/// accepted snapshot's config (passed with --config) applies.
type Runner = string -> string list -> string -> (string * string) list -> int -> int option

let realRunner : Runner =
    fun exe args cwd env timeoutMs ->
        try
            let psi = ProcessStartInfo(exe)
            for a in args do psi.ArgumentList.Add(a)
            psi.UseShellExecute <- false
            psi.CreateNoWindow <- true
            psi.RedirectStandardInput <- true
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            if Directory.Exists cwd then psi.WorkingDirectory <- cwd
            psi.Environment.Remove("GITLEAKS_CONFIG") |> ignore
            psi.Environment.Remove("GITLEAKS_CONFIG_TOML") |> ignore
            psi.Environment["NO_COLOR"] <- "1"
            for (k, v) in env do
                if v = "" then psi.Environment.Remove(k) |> ignore else psi.Environment[k] <- v
            match Process.Start(psi) with
            | null -> None
            | proc ->
                use p = proc
                (try p.StandardInput.Close() with _ -> ())
                let o = p.StandardOutput.ReadToEndAsync()
                let e = p.StandardError.ReadToEndAsync()
                let exited = p.WaitForExit(timeoutMs)
                if not exited then (try p.Kill(true) with _ -> ())
                Threading.Tasks.Task.WaitAll([| o :> Threading.Tasks.Task; e |], 2000) |> ignore
                if exited then Some p.ExitCode else None
        with _ -> None

/// Exit code gitleaks is told to use for findings (its own errors exit 1, an unknown flag 126).
let findingsExit = 3

let scanTimeoutMs = 10 * 60 * 1000

/// Parse a gitleaks JSON report: `File`, `StartLine`, `EndLine`, `RuleID` (and `Commit`) of each finding.
let parseReport (json: string) : Result<Finding list, string> =
    try
        match JsonNode.Parse(json) with
        | :? JsonArray as a ->
            Ok
                [ for n in a do
                      match n with
                      | :? JsonObject as o ->
                          let s (k: string) =
                              match o[k] with
                              | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, x -> Some x | _ -> None)
                              | _ -> None
                          let num (k: string) = match o[k] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, x -> x | _ -> 0) | _ -> 0
                          let line = num "StartLine"
                          yield
                              { File = (defaultArg (s "File") "?").Replace('\\', '/')
                                Line = line
                                EndLine = num "EndLine"
                                Rule = defaultArg (s "RuleID") "?"
                                Commit = s "Commit" |> Option.filter (fun c -> c <> "") }
                      | _ -> () ]
        | _ -> Error "the gitleaks report is not a JSON array"
    with ex -> Error $"the gitleaks report does not parse ({ex.GetType().Name})"

/// Map a gitleaks exit code and report to an outcome.
let outcomeOf (exit: int option) (report: string option) : ScanOutcome =
    match exit with
    | None -> ScanFailed "gitleaks did not start or timed out"
    | Some 126 -> ScanFailed $"gitleaks rejected an option (reins needs gitleaks >= {gitleaksMinVersion})"
    | Some code when code = 0 || code = findingsExit ->
        match report with
        | None -> ScanFailed $"gitleaks exited {code} without writing its report"
        | Some text ->
            match parseReport text with
            | Error e -> ScanFailed e
            | Ok [] when code = 0 -> Clean
            | Ok [] -> ScanFailed $"gitleaks exited {code} with an empty report"
            | Ok fs -> Findings fs
    | Some code -> ScanFailed $"gitleaks exited {code} (a gitleaks error, not a finding)"

let private scanDir () = Path.Combine(Registry.userRunsDirectory (), "secret-scan")

let private readReport (path: string) =
    try (if File.Exists path then Some(File.ReadAllText path) else None) with _ -> None

let private defaultToml = "# reins: no accepted allowlist; gitleaks' default rules apply\n[extend]\nuseDefault = true\n"

/// The `--config` file and the `--gitleaks-ignore-path` folder of a scan under `root`, and the configuration: the
/// accepted snapshot; with none yet, the default rules and an empty ignore folder written under `root`. Never the
/// project's own `.gitleaks.toml` / `.gitleaksignore` (gitleaks would also load them by itself from a source folder, so
/// no scan uses the project folder as its source).
let private scanInputs (project: string) (root: string) : Result<string list * Config, string> =
    let empty = Path.Combine(root, "noignore")
    let emptyIgnore () = Registry.writeUserState (Path.Combine(empty, "README.txt")) "no .gitleaksignore accepted\n"
    match readSnapshot project with
    | Some s ->
        let ignoreDir =
            if File.Exists(Path.Combine(s.IgnoreDir, ".gitleaksignore")) then Ok s.IgnoreDir
            else emptyIgnore () |> Result.map (fun () -> empty)
        ignoreDir |> Result.map (fun d -> [ "--gitleaks-ignore-path"; d; "--config"; s.ConfigToml ], s.Config)
    | None ->
        let cfg = Path.Combine(root, "default.toml")
        match Registry.writeUserState cfg defaultToml, emptyIgnore () with
        | Ok(), Ok() -> Ok([ "--gitleaks-ignore-path"; empty; "--config"; cfg ], emptyConfig)
        | Error e, _
        | _, Error e -> Error e

/// F5: a Google API key finding in a Firebase client configuration file is public by design and dropped, unless the
/// accepted `orchestration.secrets.strict_firebase` is true.
let dropFirebase (cfg: Config) (fs: Finding list) : Finding list =
    if cfg.StrictFirebase then fs else fs |> List.filter (fun f -> not (f.Rule = gitleaksGoogleRule && isFirebaseFile f.File))

let private withFirebase (cfg: Config) (o: ScanOutcome) : ScanOutcome =
    match o with
    | Findings fs ->
        match dropFirebase cfg fs with
        | [] -> Clean
        | kept -> Findings kept
    | other -> other

let private hashLineRx = Regex(@"^\s*""[^""]{1,300}""\s*:\s*""[0-9a-f]{64}""\s*,?\s*$", RegexOptions.CultureInvariant)

/// The tool's own lock files (`.agents/*.lock.json`, written by apply/update) map file names to their SHA-256: gitleaks'
/// generic-api-key fires on a name such as `scaffold-openapi.ps1` next to a hash. A finding there is dropped only when its
/// line (read from `baseDir`) is exactly a `"name": "<64 hex>"` hash line.
let dropToolHashes (baseDir: string) (fs: Finding list) : Finding list =
    fs
    |> List.filter (fun f ->
        let rel = f.File.Replace('\\', '/')
        let rel = if rel.StartsWith("./") then rel.Substring(2) else rel
        if not (Regex.IsMatch(rel, @"^\.agents/[^/]+\.lock\.json$")) then true
        else
            try
                let lines = File.ReadAllLines(Path.Combine(baseDir, rel))
                not (f.Line >= 1 && f.Line <= lines.Length && hashLineRx.IsMatch lines[f.Line - 1])
            with _ -> true)

let private withToolHashes (baseDir: string) (o: ScanOutcome) : ScanOutcome =
    match o with
    | Findings fs ->
        match dropToolHashes baseDir fs with
        | [] -> Clean
        | kept -> Findings kept
    | other -> other

/// A git command in `cwd` (stdout trimmed), or None.
let private gitOut (cwd: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        match Tools.runArgvStdout exe args cwd 15_000 with
        | Some 0, out -> Some(out.Trim())
        | _ -> None

/// Largest protected file whose content is checked by pre-read / pre-bash (bigger: blocked).
let private maxReadCheckBytes = 1024L * 1024L

/// Most hops of a link chain walked by `protectedReadOf` (a longer chain counts as a loop).
let maxLinkHops = 40

/// F6 (IO): the protected-file glob that blocks reading `path` now, else None. On top of the name rules
/// (`protectedFileOf`), inside the project only (not outside the project root, the file exists):
///  - `*.pem`, `*.crt`, `*.cer`, `*.key`: readable when the content (at most 1 MB) holds a PEM block and no private-key
///    block (a public certificate or CA bundle); a key file without any PEM block is blocked (its format is unknown);
///  - `.env*`, `.envrc`, `.npmrc`, `.pypirc`, `*.tfvars*`: readable when git tracks the file and the built-in patterns
///    find nothing in it (git is started only after a name match; content is read only after git said it is tracked).
/// Anything else that matches a name rule, a path outside the project, `~/…`, an unreadable or oversized file: blocked by
/// name, never opened.
///
/// Links: when the given path is itself a link (symbolic link, junction or other reparse point, via the .NET link APIs;
/// only then is the chain walked), the decision is made on the given name AND on every hop of its link chain (at most
/// `maxLinkHops`) AND on the fully resolved target. When none of them matches a name rule the path is readable (an
/// ordinary link to an ordinary file, even a dangling, looping or outside link). When one matches, the content/tracked
/// exceptions above are judged on the resolved target file (by the target's own rule when its name matches one); a target
/// that cannot be resolved, loops, is missing or lies outside the project is blocked. A hard link cannot be told apart
/// from an ordinary file and is judged by its own name only.
let protectedReadOf (cfg: Config) (project: string option) (cwd: string option) (path: string) : string option =
    let p = path.Trim().Trim('"', '\'')
    // The given path made absolute, or None when that is not possible (`~/…`, empty, a bad path).
    let full =
        if p = "" || p.StartsWith("~") then None
        else
            try
                let baseDir = cwd |> Option.orElse project |> Option.defaultWith Directory.GetCurrentDirectory
                Some(Path.GetFullPath(if Path.IsPathRooted p then p else Path.Combine(baseDir, p)))
            with _ -> None
    // The link chain of `full` when it is a link: the hops (absolute) and the resolved target (None: dangling, loop, too
    // deep or an error). Not a link: None (the only cost on that path is the one link test).
    let chain =
        match full with
        | Some f when PathSafety.isLink f ->
            let hops = ResizeArray<string>()
            let seen = HashSet<string>(StringComparer.Ordinal)
            seen.Add f |> ignore
            let mutable cur = Some f
            let mutable ok = true
            let mutable go = true
            while go do
                match cur |> Option.bind PathSafety.linkTarget with
                | Some t when hops.Count < maxLinkHops && seen.Add t ->
                    hops.Add t
                    cur <- Some t
                | Some _ ->
                    ok <- false // a loop or too many hops
                    go <- false
                | None -> go <- false
            let target =
                if not ok then None
                else
                    try
                        let real = PathSafety.realPath f
                        if File.Exists real && not (PathSafety.isLink real) then Some real else None
                    with _ -> None
            Some(List.ofSeq hops, target)
        | _ -> None
    let given = protectedFileOf cfg path
    let targetRule = chain |> Option.bind snd |> Option.bind (protectedFileOf cfg)
    let hopRule = chain |> Option.bind (fun (hops, _) -> hops |> List.tryPick (protectedFileOf cfg))
    match given |> Option.orElse hopRule |> Option.orElse targetRule with
    | None -> None
    | Some firstRule ->
        // The rule whose exception is judged: the resolved target's own rule when it has one, else the first match.
        let g = defaultArg targetRule firstRule
        let contentRule = contentCheckedFiles |> List.contains g
        let trackedRule = trackedCheckedFiles |> List.contains g
        // The file whose content and git state are judged: the resolved target for a link, else the given path.
        let file =
            match chain, full with
            | Some(_, target), _ -> target
            | None, f -> f
        match project, file with
        | Some pr, Some file when contentRule || trackedRule ->
            try
                let rootReal = PathSafety.realPath pr
                let real = PathSafety.realPath file
                let inside =
                    File.Exists file
                    && (chain.IsSome || not (PathSafety.isLink file))
                    && PathSafety.isUnder rootReal real
                    && FileInfo(real).Length <= maxReadCheckBytes
                if not inside then Some g
                elif contentRule then
                    let text = File.ReadAllText real
                    if text.Contains("-----BEGIN ") && not (text.Contains(pk)) && not (text.Contains("PRIVATE KEY BLOCK")) then None else Some g
                else
                    let rel = Path.GetRelativePath(rootReal, real).Replace('\\', '/')
                    match Tools.resolveExecutable "git" with
                    | None -> Some g
                    | Some exe ->
                        match Tools.runArgvStdout exe [ "ls-files"; "--error-unmatch"; "--"; rel ] pr 3_000 with
                        | Some 0, _ ->
                            if (scanWith cfg (Some rel) (fun _ -> false) (File.ReadAllText real)).IsEmpty then None else Some g
                        | _ -> Some g
            with _ -> Some g
        | _ -> Some g

let private commonArgs (report: string) =
    [ "--no-banner"; "--redact"; "--exit-code"; string findingsExit; "--report-format"; "json"; "--report-path"; report; "--log-level"; "error" ]

/// Largest file staged for a scan (bigger files are listed as not scanned).
let maxScanBytes = 50L * 1024L * 1024L

/// Scan project files (project-relative paths) with `gitleaks dir`: the files are copied (never through a link) into a
/// staging folder under the per-user state, scanned as one source with `--ignore-gitleaks-allow` (inline markers are
/// judged by `honour`, given the path and the line text) and the ACCEPTED allowlist (snapshot config and ignore file).
/// The staging copy keeps the project-relative layout and line numbers, so a 3-part `.gitleaksignore` entry
/// (`file:rule:line`) matches.
let scanFiles (runner: Runner) (exe: string option) (project: string) (rels: string list) (honour: string -> string -> bool) : ScanOutcome =
    let rels = rels |> List.map (fun r -> r.Replace('\\', '/')) |> List.filter (fun r -> r <> "" && not (isAllowlistFile r)) |> List.distinct
    let usable =
        rels
        |> List.filter (fun r ->
            let full = Path.Combine(project, r)
            try
                File.Exists full && not (PathSafety.isLink full) && not (PathSafety.escapesProject project r) && FileInfo(full).Length <= maxScanBytes
            with _ -> false)
    if usable.IsEmpty then Clean
    else
        match exe with
        | None -> ScannerMissing
        | Some exe ->
            let root = Path.Combine(scanDir (), Guid.NewGuid().ToString("N"))
            let src = Path.Combine(root, "src")
            let report = Path.Combine(root, "report.json")
            try
                let staged = usable |> List.filter (fun r -> Registry.stageUserFile (Path.Combine(project, r)) (Path.Combine(src, r)) |> Result.isOk)
                match staged.IsEmpty, scanInputs project root with
                | true, _ -> ScanFailed "no file could be staged for the scan"
                | _, Error e -> ScanFailed $"the scan could not prepare its inputs ({e})"
                | _, Ok(inputs, cfg) ->
                    let args = [ "dir"; "."; "--ignore-gitleaks-allow" ] @ inputs @ commonArgs report
                    let exit = runner exe args src [] scanTimeoutMs
                    match withFirebase cfg (outcomeOf exit (readReport report)) with
                    | Findings fs ->
                        let norm (f: string) =
                            let f = f.Replace('\\', '/')
                            let srcN = src.Replace('\\', '/').TrimEnd('/') + "/"
                            let f = if f.StartsWith(srcN, StringComparison.OrdinalIgnoreCase) then f.Substring(srcN.Length) else f
                            if f.StartsWith("./") then f.Substring(2) else f
                        let lineText (rel: string) (n: int) =
                            try
                                let lines = File.ReadAllLines(Path.Combine(project, rel))
                                if n >= 1 && n <= lines.Length then Some lines[n - 1] else None
                            with _ -> None
                        let kept =
                            fs
                            |> List.map (fun f -> { f with File = norm f.File })
                            |> List.filter (fun f ->
                                match lineText f.File f.Line with
                                | Some t when t.Contains(allowMarker) -> not (honour f.File t)
                                | _ -> true)
                            |> dropToolHashes project
                        if kept.IsEmpty then Clean else Findings kept
                    | other -> other
            finally
                Registry.deleteUserStateTree root

/// The folder a `gitleaks git` scan runs in: empty, under the scan root, so gitleaks finds no `.gitleaksignore` or
/// `.gitleaks.toml` of the project there; the repository is named by GIT_DIR.
let private gitScanCwd (root: string) : Result<string, string> =
    let d = Path.Combine(root, "git-source")
    Registry.writeUserState (Path.Combine(d, ".keep")) "" |> Result.map (fun () -> d)

/// Scan the commits `head..HEAD` (an agent step that committed) with `gitleaks git --log-opts`, the repository named by
/// GIT_DIR and an empty source folder (so the project's own `.gitleaksignore` is not loaded); inline markers are not
/// honoured here (the step wrote these commits).
let scanHistory (runner: Runner) (exe: string option) (project: string) (head: string) : ScanOutcome =
    match exe with
    | None -> ScannerMissing
    | Some exe ->
        let root = Path.Combine(scanDir (), Guid.NewGuid().ToString("N"))
        let report = Path.Combine(root, "report.json")
        try
            match Registry.writeUserState report "", gitOut project [ "rev-parse"; "--absolute-git-dir" ], gitScanCwd root with
            | Error e, _, _
            | _, _, Error e -> ScanFailed e
            | _, None, _ -> ScanFailed "git rev-parse --absolute-git-dir failed in the project"
            | Ok(), Some gitDir, Ok cwd ->
                match scanInputs project root with
                | Error e -> ScanFailed $"the scan could not prepare its inputs ({e})"
                | Ok(inputs, cfg) ->
                    let args = [ "git"; "."; "--log-opts"; $"{head}..HEAD"; "--ignore-gitleaks-allow" ] @ inputs @ commonArgs report
                    outcomeOf (runner exe args cwd [ "GIT_DIR", gitDir; "GIT_WORK_TREE", "" ] scanTimeoutMs) (readReport report)
                    |> withFirebase cfg
                    |> withToolHashes project
        finally
            Registry.deleteUserStateTree root

/// `gitleaks` on PATH.
let gitleaksExe () : string option = Tools.resolveExecutable "gitleaks"

// ---------------------------------------------------------------------------
// step done (pure parts)
// ---------------------------------------------------------------------------

let findingText (f: Finding) : string =
    match f.Commit with
    | Some c -> $"secret_detected: {f.File}:{f.Line} ({f.Rule}, in commit {c.Substring(0, min 7 c.Length)})"
    | None -> $"secret_detected: {f.File}:{f.Line} ({f.Rule})"

/// The comparison key of a line for `isNewFinding`: the line without surrounding white space (so re-indenting a line is
/// not a change). The key stays in memory only; it is never printed or stored.
let lineKey (line: string) : string = line.Trim()

/// The baseline key set of a file's text (as `lineKey`), for `isNewFinding`.
let baselineKeys (text: string) : Set<string> = text.Replace("\r\n", "\n").Split('\n') |> Array.map lineKey |> Set.ofArray

/// Most lines of one multi-line finding compared with the baseline (a longer span counts as new).
let private maxSpanLines = 400

/// Spec 019 (step done): a working-tree finding counts only when it is new relative to the card's dispatch baseline.
///  - a finding of a history scan (`Commit` set), or in a file `alwaysCounted` (the step's own session files): counted;
///  - `baseline file` None (the file did not exist at the baseline commit, or no baseline was recorded): counted;
///  - otherwise counted unless EVERY line of the finding (`Line`..`EndLine`) is read from the working tree (`lineOf`) and
///    its `lineKey` occurs somewhere in the baseline version of that file. So a changed value on the same line is new, a
///    pre-existing line moved elsewhere in the file is not, and an unreadable line or a bad line number is new.
let isNewFinding (alwaysCounted: string -> bool) (baseline: string -> Set<string> option) (lineOf: string -> int -> string option) (f: Finding) : bool =
    if f.Commit.IsSome || alwaysCounted f.File || f.Line < 1 then true
    else
        match baseline f.File with
        | None -> true
        | Some keys ->
            let last = max f.Line f.EndLine
            if last - f.Line >= maxSpanLines then true
            else
                seq { f.Line .. last }
                |> Seq.exists (fun n ->
                    match lineOf f.File n with
                    | Some t -> not (keys.Contains(lineKey t))
                    | None -> true)

/// `isNewFinding` over an outcome: findings that are not new are dropped (all dropped: Clean).
let newOnly (alwaysCounted: string -> bool) (baseline: string -> Set<string> option) (lineOf: string -> int -> string option) (o: ScanOutcome) : ScanOutcome =
    match o with
    | Findings fs ->
        match fs |> List.filter (isNewFinding alwaysCounted baseline lineOf) with
        | [] -> Clean
        | kept -> Findings kept
    | other -> other

/// The 3-part `.gitleaksignore` line of a finding (`file:rule:line`), the form that matches the step done and pre-commit
/// scans. (A 4-part `commit:file:rule:line` fingerprint from a `gitleaks git` report does not match them.)
let fingerprint (f: Finding) : string = $"{f.File}:{f.Rule}:{f.Line}"

/// The remedy line after the findings: remove the secret; a false positive is allowlisted by the human with the exact
/// `.gitleaksignore` lines named, then `reins secrets accept`.
let remedyFor (fs: Finding list) : string =
    let fps = fs |> List.truncate 20 |> List.map fingerprint |> List.distinct
    let lines = if fps.IsEmpty then "" else $""" (for the findings above: {String.Join(", ", fps)})"""
    "secret_remedy: remove the secret from the file(s) named above (the program reads it at run time from an environment variable or a secret store) and tell the human, who rotates it if it was real; an inline gitleaks:allow added by the step does not count. "
    + $"A false positive is allowlisted only by the human: add one line file:rule:line per finding to .gitleaksignore{lines}, then run {acceptCommand} in a terminal (the edited file alone is not in effect)"

let remedyText = remedyFor []

/// Refusal reasons for findings (at most 20 named), plus the remedy line.
let findingReasons (fs: Finding list) : string list =
    let shown = fs |> List.truncate 20 |> List.map findingText
    let more = if fs.Length > 20 then [ $"secret_detected: and {fs.Length - 20} more finding(s)" ] else []
    shown @ more @ [ remedyFor fs ]

/// The refusal line when the project's allowlist differs from the accepted snapshot.
let allowlistReason (project: string) : string list =
    match allowlistNoteOf project with
    | Some n -> [ $"secret_allowlist_changed: {n}" ]
    | None -> []

let unavailableText =
    $"secret_scan_unavailable: gitleaks is not on PATH, so step done cannot check the step's files for secrets; nothing is accepted and the attempt is not counted. The human installs gitleaks >= {gitleaksMinVersion} (skill gitleaks-install), then step done is run again"

let failedText (why: string) =
    $"secret_scan_failed: {why}; step done cannot check the step's files for secrets, so nothing is accepted and the attempt is not counted. Fix gitleaks (reins tools check), then run step done again"

/// The `secret_detected` event payload: key and [{file, line, rule}].
let findingsPayload (key: string) (fs: Finding list) : JsonObject =
    let o = JsonObject()
    o["key"] <- JsonValue.Create(key)
    let arr = JsonArray()
    for f in fs do
        let x = JsonObject()
        x["file"] <- JsonValue.Create(f.File)
        x["line"] <- JsonValue.Create(f.Line)
        x["rule"] <- JsonValue.Create(f.Rule)
        match f.Commit with
        | Some c -> x["commit"] <- JsonValue.Create(c)
        | None -> ()
        arr.Add(x)
    o["findings"] <- arr
    o

/// SHA-256 of a file (hex), or None.
let fileSha (path: string) : string option =
    try
        use s = File.OpenRead path
        Some(Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant())
    with _ -> None

// ---------------------------------------------------------------------------
// git pre-commit hook (install, status, and the hook itself)
// ---------------------------------------------------------------------------

let blockBegin = "# >>> reins secret scan >>>"
let blockEnd = "# <<< reins secret scan <<<"
let hookLine = "reins hook git-pre-commit"

/// The names the block and the hook line had before the command became `reins`; `update` replaces such a block, and a
/// hand-added old line still counts as the scan.
let legacyBlockBegin = "# >>> agentic-tool secret scan >>>"
let legacyBlockEnd = "# <<< agentic-tool secret scan <<<"
let legacyHookLine = "agentic-tool hook git-pre-commit"
let private hasHookLine (text: string) = text.Contains(hookLine) || text.Contains(legacyHookLine)

/// The tool's block in `.git/hooks/pre-commit` (POSIX sh, LF only; Git for Windows runs it through its sh).
let hookBlock =
    String.Join(
        "\n",
        [ blockBegin + " (managed by reins apply/update; edits inside this block are replaced)"
          "if command -v reins >/dev/null 2>&1; then"
          "  " + hookLine + " || exit 1"
          "else"
          "  echo \"reins: commit blocked: reins is not on PATH, so the staged changes cannot be scanned for secrets (fix PATH or install reins)\" >&2"
          "  exit 1"
          "fi"
          blockEnd ]
    )

let private shebangRx = Regex(@"^#!\s*(?:/usr/bin/env\s+)?(?:/usr/local/bin/|/usr/bin/|/bin/)?(?:sh|bash|dash)\b", RegexOptions.CultureInvariant)

let private managerMarks = [ "lefthook", "lefthook"; "husky", "husky"; "pre-commit.com", "the pre-commit framework"; "generated by pre-commit", "the pre-commit framework" ]

/// What to do with an existing pre-commit hook text (None: no hook yet): Ok (new content, what was done) or Error why it
/// cannot be done safely. Never drops a line of the user's hook.
let chainHook (existing: string option) : Result<string * string, string> =
    match existing with
    | None -> Ok("#!/bin/sh\n" + hookBlock + "\n", "installed")
    | Some text ->
        let t = text.Replace("\r\n", "\n")
        let find (a: string) (b: string) = let i = t.IndexOf(a, StringComparison.Ordinal) in if i >= 0 then i, a.Length else t.IndexOf(b, StringComparison.Ordinal), b.Length
        let b, _ = find blockBegin legacyBlockBegin
        let e, eLen = find blockEnd legacyBlockEnd
        if b >= 0 && e > b then
            let updated = t.Substring(0, b) + hookBlock + t.Substring(e + eLen)
            if updated = t then Ok(t, "current") else Ok(updated, "updated")
        elif b >= 0 || e >= 0 then Error "the reins block in the existing pre-commit hook is damaged (one marker line is missing)"
        else
            match managerMarks |> List.tryFind (fun (m, _) -> t.Contains(m, StringComparison.OrdinalIgnoreCase)) with
            | Some(_, who) -> Error $"the existing pre-commit hook is managed by {who}"
            | None ->
                let first = (t.Split('\n')[0]).TrimEnd('\r')
                if not (shebangRx.IsMatch first) then Error "the existing pre-commit hook is not a sh/bash script"
                else
                    let nl = t.IndexOf('\n')
                    let head, rest = if nl < 0 then t + "\n", "" else t.Substring(0, nl + 1), t.Substring(nl + 1)
                    Ok(head + hookBlock + "\n" + rest, "chained")

type HookPlan =
    | NotGit of string
    | Unsafe of why: string * places: string list
    | Write of path: string * content: string * what: string
    | Current of path: string

let private git (cwd: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        match Tools.runArgvStdout exe args cwd 15_000 with
        | Some 0, out -> Some(out.Trim())
        | _ -> None

/// Where a user may have added the hook line by hand (hook managers and hooksPath folders).
let private managerFiles (top: string) (hooksPath: string option) =
    [ match hooksPath with
      | Some hp -> yield (if Path.IsPathRooted hp then Path.Combine(hp, "pre-commit") else Path.Combine(top, hp, "pre-commit"))
      | None -> ()
      yield Path.Combine(top, ".husky", "pre-commit")
      for n in [ "lefthook.yml"; ".lefthook.yml"; "lefthook.yaml"; ".lefthook.yaml"; "lefthook.json" ] do yield Path.Combine(top, n)
      yield Path.Combine(top, ".pre-commit-config.yaml") ]

/// Plan the pre-commit hook of `target` (IO: git and the file system; writes nothing).
let planPreCommit (target: string) : HookPlan =
    match Tools.resolveExecutable "git" with
    | None -> Unsafe("git is not on PATH", [])
    | Some _ ->
    match git target [ "rev-parse"; "--show-toplevel" ] with
    | None -> NotGit "not a git work tree"
    | Some top ->
        let top = Path.GetFullPath top
        let hooksPath = git target [ "config"; "--get"; "core.hooksPath" ] |> Option.filter (fun s -> s <> "")
        let places = managerFiles top hooksPath
        match hooksPath with
        | Some hp -> Unsafe($"core.hooksPath is set ({hp}), so git does not run .git/hooks", places)
        | None ->
        let manager =
            [ ".husky", "husky"; "lefthook.yml", "lefthook"; ".lefthook.yml", "lefthook"; "lefthook.yaml", "lefthook"; ".lefthook.yaml", "lefthook"
              "lefthook.json", "lefthook"; ".pre-commit-config.yaml", "the pre-commit framework" ]
            |> List.tryFind (fun (f, _) -> File.Exists(Path.Combine(top, f)) || Directory.Exists(Path.Combine(top, f)))
        match manager with
        | Some(_, who) -> Unsafe($"{who} manages the git hooks of this repository", places)
        | None ->
        match git target [ "rev-parse"; "--git-path"; "hooks" ] with
        | None -> Unsafe("git rev-parse --git-path hooks failed", places)
        | Some hp ->
            let hooksDir = Path.GetFullPath(if Path.IsPathRooted hp then hp else Path.Combine(target, hp))
            let hook = Path.Combine(hooksDir, "pre-commit")
            let rootReal = PathSafety.realPath target
            if not (PathSafety.isUnder rootReal (PathSafety.realPath hooksDir)) then
                Unsafe($"the hooks folder {hooksDir} is outside the project (a git worktree or submodule, or a project inside a larger repository)", hook :: places)
            elif PathSafety.isLink hook then Unsafe($"{hook} is a link", hook :: places)
            else
                let existing = try (if File.Exists hook then Some(File.ReadAllText hook) else None) with _ -> None
                match chainHook existing with
                | Error why -> Unsafe(why, hook :: places)
                | Ok(_, "current") -> Current hook
                | Ok(content, what) -> Write(hook, content, what)

let warnLine (why: string) =
    $"WARN git pre-commit hook not installed: {why}; commits are not scanned for secrets until you add this line to your pre-commit hook: {hookLine}"

/// `apply`/`update`: install or chain the hook (journaled write through PathSafety, exec bit set). Lines to print.
let installPreCommit (target: string) : string list =
    try
        match planPreCommit target with
        | NotGit _ -> [ "INFO git pre-commit hook: not a git repository, nothing installed (run reins update after git init)" ]
        | Current _ -> []
        | Unsafe(why, places) ->
            let added = places |> List.tryFind (fun f -> try File.Exists f && hasHookLine (File.ReadAllText f) with _ -> false)
            match added with
            | Some f -> [ $"OK git pre-commit hook: {why}; your {f} runs {hookLine}" ]
            | None -> [ warnLine why ]
        | Write(path, content, what) ->
            PathSafety.SafeFile.WriteAllText(path, content)
            if not (OperatingSystem.IsWindows()) then
                (try
                    let mode = File.GetUnixFileMode path
                    File.SetUnixFileMode(path, mode ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute ||| UnixFileMode.OtherExecute)
                 with _ -> ())
            let rel = Path.GetRelativePath(target, path).Replace('\\', '/')
            match what with
            | "chained" -> [ $"OK git pre-commit hook: added the reins secret scan block at the top of your existing {rel} (your hook is kept and runs after it)" ]
            | "updated" -> [ $"OK git pre-commit hook: updated the reins secret scan block in {rel}" ]
            | _ -> [ $"OK git pre-commit hook: installed the reins secret scan ({rel} runs {hookLine})" ]
    with ex -> [ warnLine $"could not write the hook ({ex.Message})" ]

/// `verify`: (severity "pass" | "warn" | "fail", message) for the pre-commit hook.
let preCommitStatus (target: string) : string * string =
    try
        match planPreCommit target with
        | NotGit why -> "warn", $"git pre-commit secret scan: {why}; nothing to install"
        | Current hook -> "pass", $"git pre-commit secret scan installed ({Path.GetRelativePath(target, hook).Replace('\\', '/')})"
        | Unsafe(why, places) ->
            match places |> List.tryFind (fun f -> try File.Exists f && hasHookLine (File.ReadAllText f) with _ -> false) with
            | Some f -> "pass", $"git pre-commit secret scan: {why}; {f} runs {hookLine}"
            | None -> "warn", $"git pre-commit secret scan not installed: {why}; add this line to your pre-commit hook: {hookLine}"
        | Write(_, _, "chained") -> "fail", "git pre-commit secret scan missing from your existing pre-commit hook; run reins apply (it adds a marked block and keeps your hook)"
        | Write _ -> "fail", "git pre-commit secret scan not installed; run reins apply"
    with ex -> "warn", $"git pre-commit secret scan: status unknown ({ex.Message})"

/// `reins hook git-pre-commit` (run by the git hook): gitleaks over the staged changes. (exit code, stderr text).
/// Never time-boxed into a pass: a missing or failing gitleaks blocks the commit.
let gitPreCommitWith (runner: Runner) (exe: string option) (cwd: string) : int * string =
    let top = git cwd [ "rev-parse"; "--show-toplevel" ] |> Option.defaultValue cwd
    match exe with
    | None ->
        1, $"reins: commit blocked: gitleaks is not installed, so the staged changes cannot be scanned for secrets. Install gitleaks >= {gitleaksMinVersion} (skill gitleaks-install: .agents/skills/gitleaks-install/SKILL.md), then commit again."
    | Some exe ->
        let root = Path.Combine(scanDir (), Guid.NewGuid().ToString("N"))
        let report = Path.Combine(root, "report.json")
        // The project whose accepted allowlist applies: the nearest folder with pipeline.manifest.json from cwd up to the
        // top of the work tree (else the top).
        let project =
            let topFull = Path.GetFullPath top
            let rec up (d: string) =
                if File.Exists(Path.Combine(d, "pipeline.manifest.json")) then d
                elif d.TrimEnd('/', '\\').Length <= topFull.TrimEnd('/', '\\').Length then topFull
                else
                    match Path.GetDirectoryName(d.TrimEnd('/', '\\')) with
                    | null -> topFull
                    | p -> up p
            try up (Path.GetFullPath cwd) with _ -> topFull
        // git runs the hook with GIT_INDEX_FILE (and sometimes GIT_DIR) set, possibly relative to the work tree: gitleaks
        // runs in an empty folder, so both are made absolute.
        let absEnv (name: string) =
            match Environment.GetEnvironmentVariable name with
            | null | "" -> []
            | v -> [ name, (if Path.IsPathRooted v then v else Path.GetFullPath(Path.Combine(cwd, v))) ]
        try
            match Registry.writeUserState report "", git cwd [ "rev-parse"; "--absolute-git-dir" ], gitScanCwd root with
            | Error e, _, _
            | _, _, Error e -> 1, $"reins: commit blocked: the secret scan could not prepare its report file ({e})."
            | _, None, _ -> 1, "reins: commit blocked: the secret scan could not find the repository (git rev-parse --absolute-git-dir failed)."
            | Ok(), Some gitDir, Ok scanCwd ->
              match scanInputs project root with
              | Error e -> 1, $"reins: commit blocked: the secret scan could not prepare its inputs ({e})."
              | Ok(inputs, cfg) ->
                let args = [ "git"; "."; "--pre-commit"; "--staged" ] @ inputs @ commonArgs report
                let env = [ "GIT_DIR", gitDir; "GIT_WORK_TREE", "" ] @ absEnv "GIT_INDEX_FILE" @ absEnv "GIT_OBJECT_DIRECTORY"
                let note = match allowlistNoteOf project with Some n -> [ $"Note: {n}." ] | None -> []
                match outcomeOf (runner exe args scanCwd env scanTimeoutMs) (readReport report) |> withFirebase cfg |> withToolHashes top with
                | Clean -> 0, ""
                | Findings fs ->
                    let lines = fs |> List.truncate 30 |> List.map (fun f -> $"  {f.File}:{f.Line} ({f.Rule})")
                    let more = if fs.Length > 30 then [ $"  … and {fs.Length - 30} more" ] else []
                    let fps = fs |> List.truncate 30 |> List.map fingerprint |> List.distinct
                    1,
                    String.Join(
                        "\n",
                        [ $"reins: commit blocked: gitleaks found {fs.Length} secret(s) in the staged changes:" ]
                        @ lines
                        @ more
                        @ [ "Remove the secret (read it at run time from an environment variable or a secret store), rotate it if it was real, stage again and commit. "
                            + $"""A false positive is allowlisted by the human: add these lines to .gitleaksignore ({String.Join(", ", fps)}), then run {acceptCommand} in a terminal, or put a gitleaks:allow comment on that line.""" ]
                        @ note
                    )
                | ScanFailed why -> 1, $"reins: commit blocked: the secret scan failed ({why}); fix gitleaks (reins tools check), then commit again."
                | ScannerMissing -> 1, "reins: commit blocked: gitleaks is not installed."
        finally
            Registry.deleteUserStateTree root

let gitPreCommit (cwd: string) : int * string = gitPreCommitWith realRunner (gitleaksExe ()) cwd
