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
    // what a write that was cut off left holds what the file was to hold
    let p = PathSafety.becomes p |> Option.defaultValue p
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
///
/// `brackets`: `(` and `)` become segments of their own, so that a subshell can be told.
let private segmentsWith (brackets: bool) (c: string) : string list list =
    let segs = ResizeArray<string list>()
    let words = ResizeArray<string>()
    let cur = StringBuilder()
    let mutable inWord = false
    let mutable signs = 0
    let mutable q = '\000'
    let ansi = '\001'
    let endWord () =
        if inWord then
            words.Add(cur.ToString())
            cur.Clear() |> ignore
            signs <- 0
            inWord <- false
    let endSeg () =
        endWord ()
        if words.Count > 0 then segs.Add(words |> Seq.toList)
        words.Clear()
    let mutable i = 0
    while i < c.Length do
        let ch = c[i]
        if q <> '\000' then
            if (ch = q && q <> ansi) || (q = ansi && ch = '\'') then q <- '\000'
            elif q = ansi && ch = '\\' && i + 1 < c.Length then
                cur.Append(c[i + 1]) |> ignore
                i <- i + 1
            elif q = '"' && ch = '\\' && i + 1 < c.Length && (c[i + 1] = '"' || c[i + 1] = '\\' || c[i + 1] = '$' || c[i + 1] = '`') then
                // an escaped quote does not end the string: what follows it is no command of its own
                cur.Append(if c[i + 1] = '$' then literalDollar else c[i + 1]) |> ignore
                i <- i + 1
            elif ch = '$' && q <> '"' then cur.Append(literalDollar) |> ignore
            else cur.Append(ch) |> ignore
            i <- i + 1
        elif ch = '$' && i + 1 < c.Length && (c[i + 1] = '\'' || c[i + 1] = '"') then
            // `$'...'` and `$"..."` are strings: the sign is no part of the word. In the first a backslash takes the meaning from
            // a quote; which character `\x6b` stands for is not read.
            q <- if c[i + 1] = '"' then '"' else ansi
            inWord <- true
            i <- i + 2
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
            // (each sign is looked at once: a word can be as long as the command)
            while signs < cur.Length && (Char.IsDigit cur[signs] || cur[signs] = '<' || cur[signs] = '>') do signs <- signs + 1
            if inWord && signs < cur.Length then endWord ()
            cur.Append(ch) |> ignore
            inWord <- true
            i <- i + 1
        elif ch = ';' || ch = '|' || ch = '&' || ch = '\n' || ch = '(' || ch = ')' then
            endSeg ()
            if brackets && (ch = '(' || ch = ')') then segs.Add [ string ch ]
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

/// `segmentsWith` without the brackets.
let commandSegments (c: string) : string list list = segmentsWith false c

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

let cmdName (w: string) =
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

// ---------------------------------------------------------------------------
// Text that is only text, and the commands of the human (pure)
// ---------------------------------------------------------------------------

/// The program is named as such or lies where the system keeps its own: not a script of that name.
let private isSystemProgram (word: string) =
    not (word.Contains '/') || [ "/usr/bin/"; "/bin/"; "/opt/homebrew/bin/" ] |> List.exists (fun d -> word = d + cmdName word)

/// The command is one plain search, echo or commit message, so words in it are text and call nothing. Anything the shell
/// could read another way is not: what looks like text there has been read wrongly before.
let isOnlyText (command: string) : bool =
    command.Trim().IndexOfAny(";&|<>()`$#{}\\\n\r".ToCharArray()) < 0
    && (match commandSegments command with
        | [ program :: args ] when isSystemProgram program ->
            let has (option: string) = args |> List.exists (fun a -> Regex.IsMatch(a, "^(?:" + option + ")"))
            // but for the options that name a program to run or a file to write (git takes shortened ones)
            (match cmdName program, args with
             | ("grep" | "egrep" | "fgrep" | "echo"), _ -> true
             | "rg", _ -> not (has "--pre|--hostname-bin")
             | "git", "commit" :: _ -> has "--message|-[A-Za-z]*m"
             | "git", "grep" :: _ -> not (has "--op|-[A-Za-z]*O")
             | "git", "log" :: _ -> has "--grep" && args |> List.forall (fun a -> not (a.StartsWith '-') || Regex.IsMatch(a, "^(?:--grep(?:=.*)?|--oneline|--all|-i|-n|-[0-9]+)$"))
             | _ -> false)
        | _ -> false)

/// How to go on when the words of a blocked command are only text.
let onlyTextHint =
    "If the words are only text: search for them with one plain grep or rg, with no pipe and nothing around it; write a commit message that holds them to a file with the edit tool and run git commit -F <file>."

/// A line that goes on after a backslash, as the shell joins it.
let joinedLines (command: string) : string = command.Replace("\\\r\n", "").Replace("\\\n", "")

/// `reins <area> ... <verb>` in any spelling (a path-qualified binary, `dotnet ... Agentic.Tool.dll`, quoted words, behind
/// `xargs`), anywhere in the text: a command of the human, always blocked from the agent's Bash. `free`: what is free to use
/// in that area, as the word right after its name (behind an option it could be the value of that option). `verb` "": any form.
let private namesHumanCommand (area: string) (verb: string) (free: string list) (command: string) : bool =
    let c = joinedLines command
    let toolNames = set [ "reins"; "agentic-tool"; "agentic.tool"; "agentic.tool.dll" ]
    let tool = @"(?:agentic[-.]tool|reins)(?:\.exe|\.dll)?['""]?"
    let matches (pattern: string) = Regex.IsMatch(c, pattern, RegexOptions.IgnoreCase)
    let rec called (words: string list) =
        match words with
        | w :: rest when toolNames.Contains(cmdName w) ->
            (match rest |> List.skipWhile (fun a -> a.StartsWith "-") with
             | a :: t when a = area ->
                 (match t with
                  | first :: _ when List.contains first free -> false
                  | _ -> verb = "" || List.contains verb t)
             | _ -> called rest)
        | _ :: rest -> called rest
        | [] -> false
    not (isOnlyText command)
    && (commandSegments c |> List.exists called
        || matches (tool + $@"\s+(?:--\s+)?['""]?{area}" + (if verb = "" then @"(?![\w-])" else $@"['""]?\s+['""]?{verb}"))
        || (matches ($@"\bxargs\b[^;&|\n]*{tool}") && matches $@"\b{area}\b" && matches $@"(?<!\w){verb}\b"))

let runsSecretsAccept (command: string) : bool = namesHumanCommand "secrets" "accept" [] command

/// The human's answer to the prior-work gate (spec 016 Q-P11).
let runsPriorWorkAnswer (command: string) : bool = namesHumanCommand "prior-work" "answer" [] command

/// Spec 021 FR-027.
let runsWorktreeRemove (command: string) : bool = namesHumanCommand "worktree" "remove" [ "add"; "list" ] command

/// Spec 025: the rule, and the bypass of a chat. Only the look at them is free.
let runsLaneOnly (command: string) : bool =
    [ "on"; "off"; "bypass"; "end" ] |> List.exists (fun verb -> namesHumanCommand "lane-only" verb [ "show" ] command)

let private reviewFree = [ "open"; "submit"; "verdict"; "lessons"; "triage"; "findings"; "parts" ]

/// The one form of `reins review answer` that an agent may run: it can only take the answer the human typed in the chat.
let private takesChatAnswerRx =
    // a folder: plain, or in quotes; a backslash (Windows) never before a quote, which it would take the meaning from
    let folder = @"(?:[\w./~:\\-]+|""(?:[^""$`\\\r\n]|\\[^""$`\r\n])*"")"
    Regex($@"\A\s*(?:cd\s+{folder}\s+&&\s+)?reins\s+review\s+answer\s+[A-Za-z0-9_][A-Za-z0-9_.-]*(?:\s+--round\s+\d+)?(?:\s+--target\s+{folder})?\s*\z", RegexOptions.CultureInvariant)

/// Spec 022: an answer to a review given as text, from a file or from standard input. That is the human's.
let runsReviewAnswer (command: string) : bool =
    namesHumanCommand "review" "answer" reviewFree command && not (takesChatAnswerRx.IsMatch command)

/// Spec 022 FR-014: only the human allows a round after the limit.
let runsReviewMore (command: string) : bool = namesHumanCommand "review" "more" (reviewFree @ [ "answer" ]) command

/// Spec 022 FR-022: the keys that sign the human's answers. Only the list is free.
let runsKeyChange (command: string) : bool =
    [ "add"; "remove"; "reset" ] |> List.exists (fun verb -> namesHumanCommand "key" verb [ "list" ] command)

/// Spec 022 FR-033: how fast the human answers is the human's own, also to look at.
let runsPace (command: string) : bool = namesHumanCommand "pace" "" [] command

/// Spec 022: an answer that the human signs, for a gate or for a review.
let runsSigned (command: string) : bool =
    [ "step", "done"; "review", "(?:answer|verdict)" ]
    |> List.exists (fun (area, verb) -> namesHumanCommand area "--sign" [] command || namesHumanCommand area (verb + @"\b[^;&|\n]*--sign") [] command)

/// The commands that only read the files they name, but for `runsOrWritesRx`. (`sort -o`, `less -o` and `uniq a b` write.)
let private onlyReads =
    set [ "cat"; "ls"; "head"; "tail"; "grep"; "egrep"; "fgrep"; "rg"; "wc"; "cut"; "tr"; "stat"; "jq"; "diff"; "cmp"; "shasum"; "sha256sum"; "md5"; "md5sum"; "echo"; "du"; "cd"; "pwd" ]

/// `find` that only lists, and the history of git.
let private onlyLists (words: string list) : bool =
    match words with
    | w :: args when cmdName w = "find" -> not (args |> List.exists (fun a -> [ "-delete"; "-exec"; "-ok"; "-fprint"; "-fls" ] |> List.exists (fun x -> a.StartsWith(x, StringComparison.Ordinal))))
    | w :: "log" :: args when cmdName w = "git" -> not (args |> List.exists (fun a -> a.StartsWith("--ext-diff", StringComparison.Ordinal) || a.StartsWith("--textconv", StringComparison.Ordinal)))
    | _ -> false

/// An option that names a program to run (`rg --pre`) or a file to write (`diff --output`).
let private runsOrWritesRx = Regex(@"(?:^|\s)['""]?--(?:pre|hostname-bin|ou)", RegexOptions.CultureInvariant)

/// Output that goes to no file.
let private toNoFileRx = Regex(@"(?:\d?>&[12]|[12&]?>\s*/dev/null)(?=\s|$|[;&|])", RegexOptions.CultureInvariant)

/// Every command of the line is a plain reader, and nothing in it hides another one or a file it writes.
let private readsOnly (command: string) : bool =
    let c = toNoFileRx.Replace(command.Trim(), " ")
    c.IndexOfAny("<>()`$#{}\\\n\r".ToCharArray()) < 0
    && not (runsOrWritesRx.IsMatch c)
    && commandSegments c |> List.forall (fun words -> isSystemProgram words.Head && (onlyReads.Contains(cmdName words.Head) || onlyLists words))

// ---------------------------------------------------------------------------

/// Why a Bash command prints secret// ---------------------------------------------------------------------------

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

/// The subcommand of a call of git and its arguments: the first word after git's own options (`-C dir`, `-c k=v`, `--git-dir=…`).
let rec private gitSub (args: string list) : (string * string list) option =
    match args with
    | ("-C" | "-c") :: _ :: t -> gitSub t
    | w :: t when w.StartsWith("-") -> gitSub t
    | w :: t -> Some(w, t)
    | [] -> None

let private heredocStart = lazy (Regex(@"(?<!<)<<(-?)[ \t]*(['""]?)([A-Za-z_][A-Za-z0-9_]*)\2", RegexOptions.CultureInvariant))

/// The command without the lines of its heredocs, which are input and no commands, unless a shell reads them.
let private withoutHeredocs (command: string) : string =
    let lines = command.Replace("\r\n", "\n").Split '\n'
    let shell = set [ "sh"; "bash"; "zsh"; "dash"; "ksh"; "ssh"; "pwsh" ]
    let rec go (kept: string list) (i: int) =
        if i >= lines.Length then List.rev kept
        else
            let line = lines[i]
            let ends =
                if commandSegments line |> List.exists (fun seg -> match commandWords seg with w :: _ -> shell.Contains(cmdName w) | [] -> false) then i
                else
                    // several on one line follow each other; without its last line it is no heredoc
                    heredocStart.Value.Matches line
                    |> Seq.fold (fun at m ->
                        let isEnd (l: string) = (if m.Groups[1].Value = "-" then l.TrimStart '\t' else l) = m.Groups[3].Value
                        match [ at + 1 .. lines.Length - 1 ] |> List.tryFind (fun n -> isEnd lines[n]) with Some n -> n | None -> at) i
            go (line :: kept) (ends + 1)
    String.Join("\n", go [] 0)

/// `commandWords`, also after the words of a shell that a command can follow, and after `env` and `timeout` with their arguments.
let rec private launched (seg: string list) : string list =
    match commandWords seg with
    | ("then" | "do" | "else" | "elif" | "if" | "while" | "until" | "!" | "{") :: rest -> launched rest
    | w :: rest when cmdName w = "env" -> launched (rest |> List.skipWhile (fun x -> x.StartsWith '-'))
    | w :: rest when cmdName w = "timeout" || cmdName w = "gtimeout" -> (match rest |> List.skipWhile (fun x -> x.StartsWith '-') with _ :: rest -> launched rest | [] -> [])
    | ws -> ws

/// `git push` or `gh pr create` in a command, by its text only: an alias or a script is not seen. Not when it only asks for the help
/// or for a trial run.
let sendsWork (command: string) : string option =
    let isTrial (more: string list) (args: string list) = args |> List.exists (fun a -> List.contains a ([ "--help"; "-h"; "--dry-run" ] @ more))
    if isOnlyText command then None
    else
        commandSegments (withoutHeredocs command)
        |> List.tryPick (fun seg ->
            match launched seg with
            | g :: args when cmdName g = "git" -> (match gitSub args with Some("push", rest) when not (isTrial [ "-n" ] rest) -> Some "git push" | _ -> None)
            | g :: args when cmdName g = "gh" && isTrial [] args -> None
            | g :: args when cmdName g = "gh" ->
                let rec plain (ws: string list) = match ws with ("-R" | "--repo") :: _ :: t -> plain t | w :: t when w.StartsWith("-") -> plain t | w :: t -> w :: plain t | [] -> []
                (match plain args with "pr" :: ("create" | "new") :: _ -> Some "gh pr create" | _ -> None)
            | _ -> None)

/// Why a git command skips the pre-commit secret scan (`git commit --no-verify` / `-n`, `-c core.hooksPath=`), else None.
let skipsPreCommit (command: string) : string option =
    commandSegments command
    |> List.tryPick (fun seg ->
        match commandWords seg with
        | g :: args when cmdName g = "git" ->
            let hooksPath = args |> List.pairwise |> List.exists (fun (a, b) -> a = "-c" && b.ToLowerInvariant().StartsWith("core.hookspath"))
            if hooksPath then Some "git -c core.hooksPath=… replaces the hooks folder"
            else
                match gitSub args with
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

/// The first path one command writes that `target` names (redirect target, `tee`, the target of `cp`/`mv`/`install`/`ln`/
/// `rsync`, a file edited in place by `sed -i`/`perl -i`, `truncate`; with `removal` also what `rm` and `mv` take away), else
/// None. `target` gets the words as they are written.
let private writesTo (removal: bool) (target: string -> string option) (seg: string list) : string option =
    // what `<` names is only read
    let seg = "" :: seg |> List.pairwise |> List.choose (fun (before, w) -> if before = "<" || w.StartsWith '<' then None else Some w)
    let byRedirect =
        seg |> List.pairwise |> List.tryPick (fun (a, b) -> if a = ">" || a = ">>" || a = ">|" then target b else None)
        |> Option.orElse (seg |> List.tryPick (fun w -> if w.StartsWith(">") && w.TrimStart('>', '|').Length > 0 then target (w.TrimStart('>', '|')) else None))
    match byRedirect with
    | Some f -> Some f
    | None ->
        match commandWords seg with
        | t :: args when cmdName t = "tee" -> args |> List.tryPick target
        | t :: args when removal && List.contains (cmdName t) [ "rm"; "rmdir"; "unlink"; "mv"; "move"; "move-item"; "remove-item"; "del" ] -> args |> List.tryPick target
        | t :: args when List.contains (cmdName t) [ "cp"; "mv"; "install"; "ln"; "rsync"; "copy-item"; "move-item"; "copy"; "move" ] ->
            let ops = args |> List.filter (fun a -> not (a.StartsWith("-")))
            // the destination (last operand), or the folder of `-t DIR`
            let folder = args |> List.pairwise |> List.tryPick (fun (a, b) -> if a = "-t" || a = "--target-directory" then target b else None)
            folder |> Option.orElse (List.tryLast ops |> Option.bind target)
        | t :: args when (cmdName t = "sed" || cmdName t = "perl") && args |> List.exists (fun a -> a.StartsWith("-i") || a = "--in-place" || a.StartsWith("--in-place=") || (a.StartsWith("-") && not (a.StartsWith("--")) && a.Contains('i') && cmdName t = "perl")) ->
            args |> List.tryPick target
        | t :: args when List.contains (cmdName t) [ "truncate"; "set-content"; "add-content"; "out-file" ] -> args |> List.tryPick target
        | _ -> None

/// The allowlist file a Bash command writes, else None. A cheap extra check: the accepted snapshot is the real control (a change
/// made by any other means is not in effect until the human runs `reins secrets accept`).
let writesAllowlist (command: string) : string option =
    let target (w: string) =
        let n = w.TrimStart('>').Replace('\\', '/')
        let b = n.Substring(n.LastIndexOf('/') + 1).ToLowerInvariant()
        if b = ".gitleaksignore" || b = ".gitleaks.toml" then Some b else None
    commandSegments command |> List.tryPick (writesTo false target)

/// A Bash command writes, moves or takes away a file with this name, in the plain forms of `writesTo` only.
let writesNamed (name: string) (command: string) : bool =
    let target (w: string) =
        let path = w.TrimStart('>').Replace('\\', '/')
        if path.Substring(path.LastIndexOf('/') + 1).Equals(name, StringComparison.OrdinalIgnoreCase) then Some w else None
    commandSegments (joinedLines command) |> List.exists (writesTo true target >> Option.isSome)

let private reviewRoundRx = Regex(@"(?:^|/)_code_agent/[^/]+/(?:review(?:/?$|/round-|/owner(?:/?$|/reasons(?:/|$)|/(?:requests|accepted-unknown)\.json|/[^/]*[*?\[]))|prior-work(?:/?$|/answer\.json|/[^/]*[*?\[]))", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

/// `path` as seen from `folder`; both may be relative to where the shell started, which is not known here ("").
let private seenFrom (folder: string) (path: string) : string =
    let whole = if path.StartsWith '/' || path.StartsWith '~' || path.StartsWith '$' || folder = "" then path else folder + "/" + path
    let parts =
        (([]: string list), whole.Split('/', StringSplitOptions.RemoveEmptyEntries))
        ||> Array.fold (fun before part ->
            match part, before with
            | ".", _ -> before
            | "..", last :: rest when last <> ".." -> rest
            | _ -> part :: before)
    (if whole.StartsWith '/' then "/" else "") + String.Join("/", List.rev parts)

/// A Bash command writes into the folder of a review round or what the human answered (`Protected.isHumanAnswer`), or takes it away. Only the plain forms: `step done` finds the rest.
/// A path is read from the folder of the last `cd` before it.
let writesReviewRound (command: string) : bool =
    let command = joinedLines command
    let slashed (w: string) = w.Replace('\\', '/')
    // an unquoted backslash is part of the path on Windows, and the shell here takes it away
    let texts = if command.Contains "_code_agent\\" then [ command; slashed command ] else [ command ]
    let rec found (folder: string) (segs: string list list) =
        match segs with
        | [] -> false
        | (cd :: args) :: rest when List.contains (cmdName cd) [ "cd"; "pushd"; "popd" ] ->
            match args |> List.filter (fun a -> a <> "--") with
            | target :: _ when cmdName cd <> "popd" && target <> "-" -> found (seenFrom folder (slashed target)) rest
            | _ -> found "" rest
        | seg :: rest ->
            let isThere (w: string) = reviewRoundRx.IsMatch(if w.StartsWith '-' then slashed w else seenFrom folder (slashed w))
            (writesTo true (fun w -> if isThere w then Some w else None) seg).IsSome || found folder rest
    texts |> List.exists (commandSegments >> found "")

/// A word that begins with the home folder, with its path.
let private fromHome (w: string) : string =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    [ "~"; "$HOME"; "${HOME}" ]
    |> List.tryPick (fun h -> if w = h then Some home elif w.StartsWith(h + "/", StringComparison.Ordinal) then Some(home + w.Substring h.Length) else None)
    |> Option.defaultValue w

/// Where the shell stands, and every folder a literal `cd` of the command leads to.
let private standsFrom (cwd: string option) (segments: string list list) : string list =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    let slashed (s: string) = s.Replace('\\', '/').Replace(string literalDollar, "$")
    (Option.toList cwd, segments)
    ||> List.fold (fun dirs seg ->
        match seg |> List.map (fun w -> w.TrimStart '(') |> List.filter (fun w -> w <> "" && w <> "{") |> commandWords with
        | cmd :: rest when List.contains (cmdName cmd) [ "cd"; "pushd" ] ->
            let into = rest |> List.tryFind (fun w -> not (w.StartsWith '-')) |> Option.map (fun w -> fromHome (slashed (w.TrimEnd ')'))) |> Option.defaultValue home
            (match (try (if Path.IsPathRooted into then Some(Path.GetFullPath into) else dirs |> List.tryHead |> Option.map (fun d -> Path.GetFullPath(Path.Combine(d, into)))) with _ -> None) with
             | Some d -> d :: dirs
             | None -> dirs)
        | _ -> dirs)

let private standsOf (cwd: string option) (command: string) : string list = standsFrom cwd (commandSegments command)

/// The words of a command that can be a path, from every folder it stands in.
let private pathsFrom (stands: string list) (command: string) : string seq =
    seq {
        for word in List.concat (commandSegments command) do
            let w = word.TrimStart('>', '<', '&', '(').TrimEnd(')')
            if w <> "" && w.IndexOfAny [| ' '; '\n'; '\t' |] < 0 && not (w.StartsWith '-') then
                for d in stands do Path.Combine(d, w)
    }

let private writingRx = Regex(@"\bwrite|open\s*\([^)]*['""]\s*,\s*['""][rb]*[wax]|mkdir|copy|\bmove|rename|replace\(|symlink|unlink|rmtree|rmSync|\b(?:cp|mv|rm)\b", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

/// Every segment with the folder it runs in. A subshell gives its folder back, and `popd` does.
let private withFolders (cwd: string option) (segments: string list list) : (string option * string list) list =
    ((cwd, []), segments)
    ||> List.mapFold (fun (stands, left) seg ->
        let after = standsFrom stands [ seg ] |> List.tryHead
        (stands, seg),
        match seg, left with
        | [ "(" ], _ -> stands, stands :: left
        | "pushd" :: _, _ -> after, stands :: left
        | ([ ")" ] | "popd" :: _), before :: rest -> before, rest
        | _ -> after, left)
    |> fst

let private assignedRx = Regex(@"\A([A-Za-z_]\w*)=(.*)\z", RegexOptions.Singleline ||| RegexOptions.CultureInvariant)

/// `$NAME` and `${NAME}` with the value that a plain `NAME=value` of the same command gives it.
let private withValues (segments: string list list) : string list list =
    let given =
        [ for seg in segments do
              let words = match seg with "export" :: rest -> rest | _ -> seg
              if words |> List.forall assignedRx.IsMatch then
                  for w in words do (let m = assignedRx.Match w in $@"\$(?:{m.Groups[1].Value}(?!\w)|\{{{m.Groups[1].Value}\}})", m.Groups[2].Value) ]
        |> List.rev // a value can name one that was given before it
    if given.IsEmpty then segments
    else segments |> List.map (List.map (fun w -> if w.Contains '$' then (w, given) ||> List.fold (fun w (name, value) -> Regex.Replace(w, name, value.Replace("$", "$$"))) else w))

/// Looked for from every quote, also from one that ends another text: which one opens cannot be told here.
let private quotedRx = Regex(@"(?=(['""`])((?:(?!\1)\S)+)\1)", RegexOptions.CultureInvariant)

/// An address, or a file on another machine; `C:\` is none.
let private elsewhereRx = Regex(@"\A[\w.+@-]{2,}:", RegexOptions.CultureInvariant)

/// A Bash command writes, unpacks, moves or takes away something at a path for which `isThere` says yes: the plain forms of
/// `writesTo`, a folder copied beside it under its name, `git clone`, `curl -o`, `tar -x` and the like, and a script given in the
/// command that writes and holds a quoted text without spaces for which `isNamed` says yes. Running a program that lies there is
/// none of it. Not seen: a script file, and a path made in parts or of a variable that gets its value in another way.
///
/// `wide`: the place is a whole workspace, and there every word would be a path in it. So of a command only the words that name what it
/// writes are looked at, a path with a variable or on another machine is none, and of `reins`, `git` and `br` only the redirects count.
let rec private writesIntoWith (wide: bool) (isNamed: string -> bool) (isThere: string -> bool) (cwd: string option) (command: string) : bool =
    let command = joinedLines command
    let segments = segmentsWith true (withoutHeredocs command) |> withValues
    let isOption (w: string) = w.StartsWith '-' && w <> "-"
    let namesPlace () = quotedRx.Matches(command.Replace('\\', '/')) |> Seq.exists (fun m -> isNamed m.Groups[2].Value)
    withFolders cwd segments
    |> List.exists (fun (stands, seg) ->
        let stands = defaultArg stands ""
        let path (w: string) = Path.Combine(stands, fromHome (w.Replace('\\', '/').Replace(string literalDollar, "$").TrimEnd ')'))
        let isElsewhere (w: string) = wide && (w.StartsWith '-' || elsewhereRx.IsMatch w || (fromHome w).IndexOfAny [| '$'; '`' |] >= 0)
        let there (w: string) = w <> "" && not (isElsewhere w) && (try isThere (path w) with _ -> false)
        let words = launched seg
        let program = match words with w :: _ -> cmdName w | [] -> ""
        // the script of `sed` and the size of `truncate` stand among the files
        let mustBeThere = wide && List.contains program [ "sed"; "perl"; "truncate" ]
        let target (w: string) = if (not mustBeThere || Path.Exists(path w) || w.Contains '*') && there w then Some w else None
        let beside (ops: string list) =
            match List.rev ops with
            | into :: (_ :: _ as from) -> from |> List.exists (fun f -> there (into.TrimEnd '/' + "/" + Path.GetFileName((f.Replace('\\', '/')).TrimEnd '/')))
            | _ -> false
        /// The folder something is unpacked into, by the options that name it; without one it is where the shell stands.
        let into (name: string) (long: string) (args: string list) =
            [ for a, b in List.pairwise args do if a = long || (isOption a && not (a.StartsWith "--") && a.EndsWith name) then b
              for a in args do
                  if a.StartsWith(long + "=") then a.Substring(long.Length + 1)
                  elif a.StartsWith("-" + name) && a.Length > 2 then a.Substring 2 ]
        let anyOf (args: string list) = args |> List.exists (fun a -> not (isOption a) && there (a.Substring(a.IndexOf '=' + 1)) || a.Contains '=' && there (a.Substring(a.IndexOf '=' + 1)))
        /// What `curl` and `wget` write into: what an option names, else for a name of the server the folder.
        let outputs (program: string) (args: string list) =
            let after, long, here =
                if program = "curl" then @"\A-[fgikLsSv#]*o\z", [ "--output"; "--output-dir" ], args |> List.exists (fun a -> a = "--remote-name" || Regex.IsMatch(a, @"\A-[fgikLsSv#]*O[fgikLsSv#]*\z"))
                else @"\A-[cnNqv]*[OP]\z", [ "--output-document"; "--directory-prefix" ], not (List.contains "--spider" args)
            let named =
                [ for a, b in List.pairwise args do if List.contains a long || Regex.IsMatch(a, after) then b
                  for a in args do
                      match a.IndexOf '=' with
                      | i when i > 0 && List.contains (a.Substring(0, i)) long -> a.Substring(i + 1)
                      | _ -> if program = "wget" && Regex.IsMatch(a, @"\A-[cnNqv]*O.") then a.Substring(a.IndexOf 'O' + 1) ]
            if named.IsEmpty && here then [ "." ] else named
        // the shell writes what `>` names, whichever the program
        if wide && List.contains program [ "reins"; "agentic-tool"; "git"; "br" ] then (writesTo true target seg).IsSome
        else
        (writesTo true target seg).IsSome
        || (writesTo true target words).IsSome
        || match words with
           | [] -> false
           | w :: args ->
               match cmdName w with
               | "cp" | "mv" | "rsync" | "ditto" | "ln" | "install" as c -> beside (args |> List.filter (isOption >> not)) || (c = "ditto" && List.tryLast args |> Option.exists there)
               | "curl" | "wget" as c when wide -> outputs c args |> List.exists there
               | "mkdir" when wide -> false // git does not see an empty folder
               | "mkdir" | "touch" | "curl" | "wget" -> anyOf args
               | "dd" -> args |> List.exists (fun a -> a.StartsWith "of=" && there (a.Substring 3))
               | "unzip" ->
                   // -l, -t, -v, -Z, -z show what is in it, -p and -c write it out
                   not (args |> List.exists (fun a -> isOption a && not (a.StartsWith "-d") && a.IndexOfAny [| 'l'; 't'; 'v'; 'Z'; 'z'; 'p'; 'c' |] > 0))
                   && (match into "d" "-d" args with [] -> there "." | folders -> folders |> List.exists there)
               | "tar" ->
                   args |> List.exists (fun a -> a = "--extract" || (not (a.StartsWith "--") && a.Contains 'x' && (a.StartsWith '-' || a = args.Head)))
                   && (match into "C" "--directory" args with [] -> there "." || anyOf args | folders -> folders |> List.exists there)
               | "git" ->
                   (match gitSub args with
                    | Some(("clone" | "worktree" | "init"), rest) -> anyOf rest
                    | Some(("pull" | "checkout" | "switch" | "restore" | "reset" | "merge" | "rebase" | "apply" | "am" | "stash" | "submodule" | "cherry-pick" | "clean"), _) ->
                        there "." || args |> List.pairwise |> List.exists (fun (a, b) -> a = "-C" && there b)
                    | _ -> false)
               | "sh" | "bash" | "zsh" | "dash" | "ksh" ->
                   args |> List.pairwise |> List.exists (fun (a, b) -> isOption a && not (a.StartsWith "--") && a.EndsWith 'c' && writesIntoWith wide isNamed isThere (Some stands) b)
               | name when Regex.IsMatch(name, @"\A(?:python[\d.]*|node|ruby|perl|osascript|bun)\z") ->
                   let isCode (a: string) = Regex.IsMatch(a, @"\A(?:-[cepE]|-[np]e|--eval|--print)\z")
                   let given =
                       match args |> List.skipWhile (fun a -> isOption a && not (isCode a)) with
                       | a :: _ -> a = "-" || a.StartsWith "<<" || isCode a
                       | [] -> false
                   given && writingRx.IsMatch command && namesPlace ()
               | _ -> false)

let writesInto = writesIntoWith false

/// `writesInto` for a whole workspace (spec 025 FR-003).
let writesIntoWorkspace = writesIntoWith true

/// Where `GateRecords` keeps the decisions of the human, in any project; for a text also the folder around it.
let private decisionsRx = Regex(@"(?:^|/)(?:agentic|\.agents)/+gate-decisions(?:/|$)|(?:^|/)\.git/(?:.+/)?agentic/*$", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)
let private decisionsNamedRx = Regex(@"(?:\bagentic|\.agents)/+gate-decisions(?![\w-])|\.git/(?:[^\s'""]+/)?agentic(?![\w-])", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

/// Spec 022: a decision record is written by `reins` alone. `path`: a full path.
let isDecisionRecord (path: string) : bool =
    let slashed (s: string) = s.Replace('\\', '/')
    decisionsRx.IsMatch(slashed path) || (try decisionsRx.IsMatch(slashed (PathSafety.realPath path)) with _ -> false)

/// The folders around the records of the project the shell stands in.
type private Around =
    /// `.git` or `.agents` of the project, of its main checkout or of a listed repo, or one with records in it.
    | Holder
    /// The project or its main checkout, or a folder above them.
    | Above
    | Elsewhere

let private recordFolders = [ ".git"; ".agents" ]

/// The project of `cwd` and its main checkout, and the repos listed there with theirs.
let private foldersOfRecords (cwd: string option) : {| Projects: string list; Repos: string list |} =
    try
        let rec above (d: string | null) = match d with null -> [] | d -> d :: above (Path.GetDirectoryName d)
        let all = cwd |> Option.map (Path.GetFullPath >> above) |> Option.defaultValue []
        let holds (names: string list) (d: string) = names |> List.exists (fun n -> let p = Path.Combine(d, n) in Directory.Exists p || File.Exists p)
        let withMain (ds: string list) = ds |> List.collect (fun d -> [ d; Repos.ownerOf d ]) |> List.distinct
        // the shell can stand in a listed repo, and the workspace is a folder above it
        let projects = [ holds recordFolders; holds [ "pipeline.manifest.json" ] ] |> List.choose (fun test -> List.tryFind test all) |> withMain
        {| Projects = projects; Repos = [ for d in projects do for r in Repos.listed d -> Repos.folderOf d r ] |> withMain |}
    with _ -> {| Projects = []; Repos = [] |}

let private aroundRecords (folders: {| Projects: string list; Repos: string list |}) (path: string) : Around =
    // the links on the way are followed; the last one is what a command takes away
    let real (p: string) =
        let full = try Path.TrimEndingDirectorySeparator(Path.GetFullPath p) with _ -> p
        (match Path.GetDirectoryName full with
         | null -> full
         | dir -> try Path.Combine(PathSafety.realPath dir, Path.GetFileName full) with _ -> full).Replace('\\', '/')
    let same (a: string) (b: string) = a.Equals(b, StringComparison.OrdinalIgnoreCase)
    let path = real path
    let isHolder (name: string) =
        path.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase)
        && (path.Contains '$' // which folder it is, is not known
            || Directory.Exists(path + "/agentic/gate-decisions")
            || Directory.Exists(path + "/gate-decisions")
            || folders.Projects @ folders.Repos |> List.exists (fun d -> same (real d + "/" + name) path))
    if recordFolders |> List.exists isHolder then Holder
    elif folders.Projects |> List.exists (fun d -> (real d + "/").StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) then Above
    else Elsewhere

/// A plain copy, move or removal of whole folders that takes the records away or puts others there, without naming their folder:
/// `rm -rf .git`, `cp -R x .git/`, `mv ../project away`. What is copied into the project itself is judged by its name; when that
/// is not told (`cp -R x/. .`) it counts.
let private movesFolderOfRecords (cwd: string option) (command: string) : bool =
    let folders = lazy (foldersOfRecords cwd)
    let around (path: string) = aroundRecords folders.Value path
    // where the shell stands, as it is written in a command
    let command = [ "$(pwd)"; "`pwd`"; "${PWD}" ] |> List.fold (fun (c: string) (w: string) -> c.Replace(w, "$PWD")) command
    let place (stands: string list) (w: string) =
        let w = if w = "$PWD" || w.StartsWith("$PWD/", StringComparison.Ordinal) then "." + w.Substring 4 else w
        [ for d in stands -> Path.Combine(d, w) ]
    let isOption (a: string) = a.StartsWith '-'
    let short (letters: string) (args: string list) = args |> List.exists (fun a -> isOption a && not (a.StartsWith "--") && a.IndexOfAny(letters.ToCharArray()) > 0)
    let isWild (w: string) = w.IndexOfAny [| '*'; '?'; '[' |] >= 0
    /// A path that goes away; of a pattern the files it stands for.
    let taken (path: string) =
        let name = Path.GetFileName path
        if not (isWild name) then around path <> Elsewhere
        else
            match around ((Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue "") + "/") with
            | Holder -> true
            // the shell gives a name with a dot in front only to a pattern with one
            | Above -> name.StartsWith '.' && recordFolders |> List.exists (fun n -> IO.Enumeration.FileSystemName.MatchesSimpleExpression(name, n))
            | Elsewhere -> false
    /// What is put into a folder; `names`: what it is called there, "" when it is the content of a folder.
    let put (names: string list) (folder: string) =
        match around folder with
        | Holder -> true
        | Above -> names |> List.exists (fun n -> n = "" || n = "." || isWild n && n.StartsWith '.' || around (Path.Combine(folder, n)) <> Elsewhere)
        | Elsewhere -> false
    let segments = commandSegments command
    segments
    |> List.indexed
    |> List.exists (fun (i, seg) ->
        // where the shell stands after the `cd` before this one
        let stands = standsFrom cwd (List.take i segments) |> List.truncate 1
        match commandWords seg with
        | cmd :: args ->
            let ops = args |> List.filter (isOption >> not)
            let anyOf (test: string -> bool) (ws: string list) = ws |> List.collect (place stands) |> List.exists test
            let nameOf (contentOnSlash: bool) (w: string) = if w.EndsWith "/." || w = "." || (contentOnSlash && w.EndsWith '/') then "" else Path.GetFileName(w.TrimEnd '/')
            let into (contentOnSlash: bool) (whole: bool) =
                match args |> List.pairwise |> List.tryPick (fun (a, b) -> if a = "-t" then Some b else None), List.tryLast ops with
                | Some folder, _ -> whole && anyOf (put (ops |> List.filter ((<>) folder) |> List.map (nameOf contentOnSlash))) [ folder ]
                | None, Some last when ops.Length > 1 -> whole && anyOf (put (ops |> List.take (ops.Length - 1) |> List.map (nameOf contentOnSlash))) [ last ]
                | _ -> false
            match cmdName cmd with
            | "rm" -> (short "rR" args || List.contains "--recursive" args) && anyOf taken ops
            | "mv" -> anyOf taken (if ops.Length > 1 then List.take (ops.Length - 1) ops else ops) || into false true
            | "cp" -> into false (short "rRa" args || List.contains "--recursive" args || List.contains "--archive" args)
            | "rsync" -> into true (short "ra" args || List.contains "--recursive" args || List.contains "--archive" args)
            | "ditto" -> into true true
            | "find" when not (onlyLists (cmd :: args)) ->
                let removes = args |> List.exists (fun a -> a = "-delete" || List.contains (cmdName a) [ "rm"; "mv" ])
                // `-name .git`, and neither `! -name .git` nor `-name .git -prune`
                let named =
                    ("" :: args @ [ "" ])
                    |> List.windowed 4
                    |> List.exists (fun w ->
                        (w[1] = "-name" || w[1] = "-iname") && w[0] <> "!" && w[0] <> "-not" && w[3] <> "-prune"
                        && recordFolders |> List.exists (fun n -> IO.Enumeration.FileSystemName.MatchesSimpleExpression(w[2], n)))
                ops
                |> List.takeWhile (fun w -> not (w.StartsWith '(' || w = "!"))
                |> List.truncate 1
                |> anyOf (fun p -> match around p with Holder -> true | Above -> removes && named | Elsewhere -> false)
            | "tar" | "unzip" ->
                [ for a, b in List.pairwise args do if List.contains a [ "-C"; "-d"; "--directory" ] then b
                  for a in args do for o in [ "--directory="; "-C" ] do if a.StartsWith(o, StringComparison.Ordinal) && a.Length > o.Length then a.Substring o.Length ]
                |> anyOf (fun p -> around p = Holder)
            | "git" when List.tryHead args = Some "clean" && (short "f" args || List.contains "--force" args) && not (short "n" args || List.contains "--dry-run" args) ->
                ops.Tail |> anyOf (fun p -> around p = Holder)
            | _ -> false
        | [] -> false)

/// True when a Bash command may write there. As `writesRunState`: one that names the folder passes only when all of it reads.
let writesDecisionRecords (cwd: string option) (command: string) : bool =
    let command = joinedLines command
    movesFolderOfRecords cwd command
    || (cwd |> Option.exists isDecisionRecord
     || decisionsNamedRx.IsMatch(command.Replace('\\', '/'))
     || pathsFrom (standsOf cwd command) command |> Seq.exists isDecisionRecord)
    && not (isOnlyText command || readsOnly command)

/// The command stands in the per-user state, or names a path there, for which `leadsThere` says yes (its path below that folder).
/// `stateDirs`: the spellings of the state directory; `cwd`: where the shell stands.
let private namesState (leadsThere: string list -> bool) (stateDirs: string list) (cwd: string option) (command: string) : bool =
    let slashed (s: string) = s.Replace('\\', '/').Replace(string literalDollar, "$")
    let starts = stateDirs |> List.map (fun s -> (slashed s).TrimEnd '/') |> List.distinct
    let leadsThere (below: string) = below.Split([| '/' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList |> List.filter (fun s -> s <> ".") |> leadsThere
    /// The text, which may be a whole script (`bash -c '...'`), names it.
    let names (text: string) : bool =
        let w = slashed text
        let isEnd (i: int) = i >= w.Length || not (Char.IsLetterOrDigit w[i] || w[i] = '-' || w[i] = '_' || w[i] = '.')
        starts
        |> List.exists (fun s ->
            let rec from (i: int) =
                match (if i >= w.Length then -1 else w.IndexOf(s, i, StringComparison.OrdinalIgnoreCase)) with
                | -1 -> false
                | at when not (isEnd (at + s.Length)) -> from (at + 1)
                | at ->
                    let rest = w.Substring(at + s.Length)
                    // up to the end of the path in a longer text
                    let stop = rest.IndexOfAny [| ' '; '\t'; '\n'; ';'; '&'; '|'; ')'; '"'; '\''; '<'; '>'; ',' |]
                    leadsThere (if stop < 0 then rest else rest.Substring(0, stop)) || from (at + 1)
            from 0)
        || Regex.IsMatch(w, @"(?:[$%]\{?(?:env:)?AGENTIC_PIPELINE_HOME)|\.agentic[-_a-z]*[*?\[]", RegexOptions.IgnoreCase)
    /// A path leads there from where it is.
    let isThere (path: string) : bool =
        match starts |> List.tryFind (fun s -> s.StartsWith '/' || (s.Length > 1 && s[1] = ':')) with
        | None -> false
        | Some state ->
            let full (path: string) = try slashed (PathSafety.realPath path) with _ -> slashed (Path.GetFullPath path)
            let state, path = full state, (try full path with _ -> "")
            path.Equals(state, StringComparison.OrdinalIgnoreCase)
            || (path.StartsWith(state + "/", StringComparison.OrdinalIgnoreCase) && leadsThere (path.Substring(state.Length + 1)))
    cwd |> Option.exists isThere || names command || pathsFrom (standsOf cwd command) command |> Seq.exists isThere

let private wildcards = [| '*'; '?'; '['; '{'; '$'; '`' |]

/// True when a Bash command may write what the per-user state keeps about the runs of all projects (`runs/`: run locks, the
/// human's answers, the journal of the tool's writes, prints, the accepted allowlist) or its `config.toml`. Blocked from the
/// agent's Bash at all times: a check of the next session trusts them. `stateDirs`: the spellings of the state directory;
/// `cwd`: where the shell stands. A command that names one of the two, or the folder around them, passes only when every
/// command in it reads: what cannot be read here counts as a write.
let writesRunState (stateDirs: string list) (cwd: string option) (command: string) : bool =
    let command = joinedLines command
    /// It leads to one of the two, or may.
    let leadsThere (below: string list) =
        match below with
        | [] -> true
        | segs when List.contains ".." segs -> true
        | first :: _ -> first.IndexOfAny wildcards >= 0 || [ "runs"; "config.toml" ] |> List.exists (fun n -> first.Equals(n, StringComparison.OrdinalIgnoreCase))
    namesState leadsThere stateDirs cwd command && not (isOnlyText command || readsOnly command)

/// What `Pace` keeps in its folder.
let paceNames = [ "answers.jsonl"; "answers.jsonl.tmp"; "shown"; "seen"; "off"; ".lock" ]

/// True when a Bash command may read what is kept of how fast the human answers (`runs/pace/`): it names the folder, or one above
/// it in the state, and does more than list names. A pattern for the folder of a project (`runs/*/s1/r1.json`) names it only when a
/// file of the list can match. Blocked at all times, also a plain search, which prints lines of it. The parameters: `namesState`.
let readsPace (stateDirs: string list) (cwd: string option) (command: string) : bool =
    let command = joinedLines command
    let mayBe (name: string) (segment: string) =
        segment.Equals(name, StringComparison.OrdinalIgnoreCase)
        || (segment.IndexOfAny [| '['; '{'; '$'; '`' |] >= 0)
        || (segment.IndexOfAny wildcards >= 0 && IO.Enumeration.FileSystemName.MatchesSimpleExpression(segment, name))
    let leadsThere (below: string list) =
        match below with
        | segs when List.contains ".." segs -> true
        | first :: second :: third :: _ when not (second.Equals("pace", StringComparison.OrdinalIgnoreCase)) ->
            mayBe "runs" first && mayBe "pace" second && paceNames |> List.exists (fun name -> mayBe name third)
        | first :: second :: _ -> mayBe "runs" first && mayBe "pace" second
        | [ first ] -> mayBe "runs" first
        | [] -> true
    let onlyNames (words: string list) = set([ "ls"; "cd"; "pwd"; "echo"; "du"; "stat" ]).Contains(cmdName words.Head) || onlyLists words
    namesState leadsThere stateDirs cwd command && not (readsOnly command && commandSegments command |> List.forall onlyNames)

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

let private ownSnapshotDir (project: string) : string = Path.Combine(Registry.userRunsDirectory (), projectKey project, "secrets-allowlist")

/// Whose accepted allowlist counts in `project`: its own, and in a session copy that of its workspace (spec 021, FR-026).
/// There is nothing to accept in a copy: its files come from a branch, and the human accepted those of the workspace. The
/// `.git` file that makes a folder a copy is the agent's to write, so `reins` has to have noted the copy too (`copy.json` in
/// the per-user state), and a folder with an allowlist accepted for itself is no copy.
let allowlistOwner (project: string) : string =
    let noted (workspace: string) =
        match Settings.tryParseObject (Path.Combine(Registry.userRunsDirectory (), projectKey project, "copy.json")) with
        | Some note -> (match note["workspace"] with :? JsonValue as v -> projectKey (v.ToString()) = projectKey workspace | _ -> false)
        | None -> false
    match Repos.workspaceOfCopy project with
    | Some workspace when not (File.Exists(Path.Combine(ownSnapshotDir project, "accepted.json"))) && noted workspace -> workspace
    | _ -> project

let snapshotDir (project: string) : string = ownSnapshotDir (allowlistOwner project)

/// The workspace whose allowlist counts here, when it is not the project's own.
let private sharedFrom (project: string) : string option = let owner = allowlistOwner project in if owner = project then None else Some owner

/// FR-024: a worktree of the workspace that `reins` did not note, as a host makes one, with no allowlist of its own.
let unnotedCopyText (project: string) : string option =
    match Repos.workspaceOfCopy project with
    | Some workspace when allowlistOwner project = project && not (File.Exists(Path.Combine(ownSnapshotDir project, "accepted.json"))) ->
        Some $"this folder is a worktree of the workspace {workspace} that reins did not make, so the allowlist accepted there does not count here and the checks use the default rules. Before the session starts, run in this folder: reins worktree add <session>"
    | _ -> None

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
    // in a session copy a file of its own is the one the workspace has at that place
    let named (full: string) =
        match sharedFrom project with
        | Some workspace when PathSafety.isUnder project full -> Path.GetFullPath(Path.Combine(workspace, Path.GetRelativePath(project, full)))
        | _ -> full
    let extends =
        let rec chain (text: string option) (depth: int) =
            match text with
            | Some t when depth < 2 ->
                match fst (extendOf t) with
                | Some p ->
                    let full = resolveExtend project p
                    let body = readAllowFile full
                    (named full, body) :: chain body (depth + 1)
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
    // one file, however its folder was named (a link such as /tmp on macOS)
    let real (p: string) = try PathSafety.onDiskCase (PathSafety.realPath p) with _ -> p
    let exBefore =
        match meta["extends"] with
        | :? JsonArray as a -> [ for e in a do match e with :? JsonObject as o -> yield real (defaultArg (metaStr o "path") ""), metaStr o "sha" | _ -> () ]
        | _ -> []
    let exNow = now.Extends |> List.map (fun (p, b) -> real p, sha b)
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
                match sharedFrom project with
                | Some workspace ->
                    Some $"""the allowlist of this copy differs from the one the human accepted in the workspace {workspace} ({String.Join("; ", changed)}); the accepted one is in effect. The human makes the change in the workspace and runs {acceptCommand} there"""
                | None -> Some $"""the allowlist changed since the human last accepted it ({String.Join("; ", changed)}); the change is not in effect until the human runs {acceptCommand} in a terminal"""
        | None ->
            if now.Toml.IsSome || now.Ignore.IsSome || now.Section.IsSome then
                match unnotedCopyText project with
                | Some text -> Some text
                | None ->
                let place = match sharedFrom project with Some workspace -> $" in the workspace {workspace}" | None -> " in a terminal"
                Some $"no allowlist has been accepted for this project yet, so .gitleaks.toml, .gitleaksignore and orchestration.secrets are not in effect until the human runs {acceptCommand}{place}"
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
    match Settings.fault project "pipeline.manifest.json" with
    | Some f -> Error f // its rules would count as taken away
    | None ->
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
    | None when (Repos.workspaceOfCopy project).IsSome ->
        match allowlistNoteOf project with
        | Some note -> [ $"WARN secret allowlist: {note}" ]
        | None -> []
    | None ->
        match takeSnapshot project by now with
        | Ok _ -> [ "OK secret allowlist: took the first snapshot of .gitleaks.toml, .gitleaksignore and orchestration.secrets (later changes need reins secrets accept, run by the human)" ] @ allowlistWarnings (currentAllowlist project)
        | Error e -> [ $"WARN secret allowlist: could not take the snapshot ({e}); the checks use the default rules with no allowlist until reins secrets accept succeeds" ]

/// `reins secrets accept [--target DIR]` (human-only): show what changed and take the snapshot. Exit code.
let acceptCli (project: string) (now: DateTime) : int =
    match sharedFrom project with
    | Some workspace ->
        eprintfn "reins secrets accept: this folder is a copy of the workspace %s, and the allowlist accepted there counts here too; nothing was accepted. Make the change there and run: cd %s && %s" workspace (PipelineHome.quote workspace) acceptCommand
        1
    | None ->
    match Settings.fault project "pipeline.manifest.json" with
    | Some f ->
        eprintfn "reins secrets accept: %s, so its orchestration.secrets are not known; nothing was accepted. Correct the file, then run the command again" f
        1
    | None ->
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

/// Exit code gitleaks is told to use for findings (its own errors exit 1, an unknown flag 126).
let findingsExit = 3

/// In place of the exit code of a scan that ended, when what gitleaks wrote about errors could not be read: only that text tells
/// whether everything was scanned. No program exits with it.
let private errorsUnread = Int32.MinValue

let private gitErrorRx = Regex(@"\[git\] (fatal|error):", RegexOptions.CultureInvariant)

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
                Piped.text p.StandardOutput |> ignore
                let e = Piped.text p.StandardError
                let exited = p.WaitForExit(timeoutMs)
                if not exited then (try p.Kill(true) with _ -> ())
                // All of it is there when gitleaks ended, unless a program it started keeps the pipe open.
                let read = e.Wait 10_000
                // gitleaks reports what it got from a git call that failed as a clean scan (exit 0): that is its error exit.
                if not exited then None
                elif not read && (p.ExitCode = 0 || p.ExitCode = findingsExit) then Some errorsUnread
                elif read && gitErrorRx.IsMatch e.Result then Some 1
                else Some p.ExitCode
        with _ -> None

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
    | Some code when code = errorsUnread ->
        ScanFailed "gitleaks ended, but what it wrote about errors could not be read, so whether it scanned everything is not known"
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
/// that cannot be resolved, loops, is missing or lies outside the project (and its linked repos) is blocked. A hard link cannot be told apart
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
                let rel =
                    if PathSafety.isUnder rootReal real then Some(Path.GetRelativePath(rootReal, real).Replace('\\', '/'))
                    else Repos.throughLink (Repos.linked pr) real
                let inside =
                    File.Exists file
                    && (chain.IsSome || not (PathSafety.isLink file))
                    && rel.IsSome
                    && FileInfo(real).Length <= maxReadCheckBytes
                if not inside then Some g
                elif contentRule then
                    let text = File.ReadAllText real
                    if text.Contains("-----BEGIN ") && not (text.Contains(pk)) && not (text.Contains("PRIVATE KEY BLOCK")) then None else Some g
                else
                    let rel = defaultArg rel ""
                    match Repos.repoOf rootReal (Repos.read pr).Repos rel with
                    | Some r ->
                        // Spec 021 FR-013: tracked is decided in the listed repo that holds the file.
                        let folder = Repos.folderOf rootReal r
                        match Repos.runGit folder [ "--literal-pathspecs"; "ls-files"; "-z"; "--"; Path.GetRelativePath(folder, Path.Combine(rootReal, rel)).Replace('\\', '/') ] 3_000 with
                        | Ok listed when listed <> "" && (scanWith cfg (Some rel) (fun _ -> false) (File.ReadAllText real)).IsEmpty -> None
                        | _ -> Some g
                    | None ->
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

/// SHA-256 of a file (hex), also of one another program is writing; None when it cannot be read.
let fileSha (path: string) : string option =
    try
        use s = Registry.openShared path
        Some(Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant())
    with _ -> None

/// Content hashes are taken of files up to this size; a larger one is compared by size and time.
let private maxMarkedBytes = 5L * 1024L * 1024L

/// What a path holds, to compare later: `missing`, a link's target, a file's hash (`hash`, up to 5 MB) or its size and time.
/// None for a folder and for a file that cannot be read: not known.
let contentMark (hash: bool) (path: string) : string option =
    try
        if PathSafety.isLink path then Some("link:" + defaultArg (PathSafety.linkTarget path) "?")
        elif File.Exists path then
            let f = FileInfo path
            if hash && f.Length <= maxMarkedBytes then fileSha path else Some $"size:{f.Length}:{f.LastWriteTimeUtc.Ticks}"
        elif Directory.Exists path then None
        else Some "missing"
    with _ ->
        None

/// Largest file staged for a scan (bigger files are listed as not scanned).
let maxScanBytes = 50L * 1024L * 1024L

/// Scan project files (project-relative paths) with `gitleaks dir`: the files are copied (never through a link) into a
/// staging folder under the per-user state, scanned as one source with `--ignore-gitleaks-allow` (inline markers are
/// judged by `honour`, given the path and the line text) and the ACCEPTED allowlist (snapshot config and ignore file).
/// The staging copy keeps the project-relative layout and line numbers, so a 3-part `.gitleaksignore` entry
/// (`file:rule:line`) matches.
let scanFiles (runner: Runner) (exe: string option) (project: string) (rels: string list) (honour: string -> string -> bool) : ScanOutcome =
    let rels = rels |> List.map (fun r -> r.Replace('\\', '/')) |> List.filter (fun r -> r <> "" && not (isAllowlistFile r)) |> List.distinct
    let escapes = Repos.escapes project
    let judged =
        rels
        |> List.map (fun r ->
            let full = Path.Combine(project, r)
            try
                r, Ok(File.Exists full && not (PathSafety.isLink full) && not (PathSafety.isSpecialFile full) && not (escapes r) && FileInfo(full).Length <= maxScanBytes)
            with ex -> r, Error ex.Message)
    let usable = judged |> List.choose (fun (r, ok) -> if ok = Ok true then Some r else None)
    let unreadable (rel: string) (why: string) =
        ScanFailed $"{HandoffRules.oneLine rel} could not be read, so it was not scanned ({HandoffRules.oneLine why}); make it readable, close the program that holds it, or remove it"
    match judged |> List.tryPick (fun (r, ok) -> match ok with Error why -> Some(r, why) | Ok _ -> None) with
    | Some(r, why) -> unreadable r why
    | None ->
    if usable.IsEmpty then Clean
    else
        match exe with
        | None -> ScannerMissing
        | Some exe ->
            let root = Path.Combine(scanDir (), Guid.NewGuid().ToString("N"))
            let src = Path.Combine(root, "src")
            let report = Path.Combine(root, "report.json")
            try
                let staged = usable |> List.map (fun r -> r, Registry.stageUserFile (Path.Combine(project, r)) (Path.Combine(src, r)))
                let failed = staged |> List.tryPick (fun (r, s) -> match s with Error why when File.Exists(Path.Combine(project, r)) -> Some(r, why) | _ -> None)
                match failed, scanInputs project root with
                | Some(r, why), _ -> unreadable r why
                // each of them was deleted since
                | None, _ when staged |> List.forall (snd >> Result.isError) -> Clean
                | _, Error e -> ScanFailed $"the scan could not prepare its inputs ({e})"
                | None, Ok(inputs, cfg) ->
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

/// `gitleaks` on PATH.
let gitleaksExe () : string option = Tools.resolveExecutable "gitleaks"

// ---------------------------------------------------------------------------
// step done (pure parts)
// ---------------------------------------------------------------------------

let findingText (f: Finding) : string =
    match f.Commit with
    | Some c -> $"secret_detected: {HandoffRules.oneLine f.File}:{f.Line} ({f.Rule}, in commit {c.Substring(0, min 7 c.Length)})"
    | None -> $"secret_detected: {HandoffRules.oneLine f.File}:{f.Line} ({f.Rule})"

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

/// Git reads the prefix settings of `scanEnv` from 2.45 on.
let private prefixFromConfig () = match Repos.gitVersion () with Some v -> v >= (2, 45) | None -> false

/// The environment of a gitleaks scan that reads git: the repository, and settings that win over the user's, so git prints
/// the plain diff gitleaks parses (colours alone make it find nothing). `prefix`: the path of the repo in the workspace (""
/// for the root), printed before each path, so the findings, the accepted allowlist and its `file:rule:line` entries all
/// use one form of path (spec 021, FR-012). `emptyFolder` stands in for the work tree.
let private scanEnv (gitDir: string) (emptyFolder: string) (prefix: string) : (string * string) list =
    let below = if prefix = "" then "" else prefix + "/"
    let settings =
        [ "color.ui", "false"; "color.diff", "false"
          "diff.srcPrefix", "a/" + below; "diff.dstPrefix", "b/" + below; "diff.noprefix", "false"; "diff.mnemonicPrefix", "false"
          "diff.submodule", "short"; "format.pretty", "medium"; "log.showRoot", "true"; "log.showSignature", "false"
          "core.commitGraph", "false" ]
    (GitEnv.gitVariables |> List.filter (fun v -> v <> "GIT_DIR" && v <> "GIT_WORK_TREE") |> List.map (fun v -> v, ""))
    @ [ "GIT_DIR", gitDir; "GIT_WORK_TREE", emptyFolder; "GIT_NO_REPLACE_OBJECTS", "1"; "LC_ALL", "C" ]
    @ GitEnv.gitConfigVariables (GitEnv.keptGitConfig () @ settings)

/// A finding of a repo scan under its workspace path (already so when git printed the prefix).
let private inRepo (prefix: string) (f: Finding) : Finding =
    if prefix = "" || f.File.StartsWith(prefix + "/", StringComparison.Ordinal) then f else { f with File = prefix + "/" + f.File }

/// The scan inputs without the accepted ignore file, for a scan whose paths or lines are not those of its entries; `ignored`
/// then reads the entries.
let private withoutIgnore (emptyFolder: string) (inputs: string list) : string list =
    inputs |> List.mapi (fun i a -> if i > 0 && inputs[i - 1] = "--gitleaks-ignore-path" then emptyFolder else a)

/// Drops the findings the accepted `.gitleaksignore` names (`file:rule:line` or `commit:file:rule:line`), as gitleaks does.
let private ignored (project: string) (fs: Finding list) : Finding list =
    let entries =
        match readSnapshot project with
        | None -> Set.empty
        | Some s ->
            let file = Path.Combine(s.IgnoreDir, ".gitleaksignore")
            (if File.Exists file then File.ReadAllLines file else [||])
            |> Array.map (fun l -> l.Trim().Replace('\\', '/'))
            |> Array.filter (fun l -> l <> "" && not (l.StartsWith '#'))
            |> Set.ofArray
    fs
    |> List.filter (fun f ->
        let short = $"{f.File}:{f.Rule}:{f.Line}"
        not (entries.Contains short || (match f.Commit with Some c -> entries.Contains $"{c}:{short}" | None -> false)))

/// The accepted gitleaks configuration allows or limits something by path.
let private configNamesPaths (project: string) : bool =
    match readSnapshot project with
    | None -> false
    | Some s ->
        try Directory.GetFiles(s.Dir, "*.toml") |> Array.exists (fun f -> Regex.IsMatch(File.ReadAllText f, @"(?m)^[^#\n]*\bpaths?\s*="))
        with _ -> true

/// Spec 021: why the commits of the repo at `path` cannot be scanned with the accepted allowlist; None when they can.
/// gitleaks splits its git options at blanks, and only git 2.45 and newer takes the prefix of the paths another way.
let cannotScanRepo (project: string) (path: string) : string option =
    if path.Contains ' ' && not (prefixFromConfig ()) && configNamesPaths project then
        Some $"the commits of the repo at '{path}' cannot be scanned for secrets: its path holds a blank, the accepted .gitleaks.toml has rules about paths, and both together need git 2.45 or newer; update git, rename the folder, or take the path rules out of .gitleaks.toml and run {acceptCommand}"
    else None

let private bothOutcomes (a: ScanOutcome) (b: ScanOutcome) : ScanOutcome =
    match a, b with
    | (ScannerMissing | ScanFailed _), _ -> a
    | _, (ScannerMissing | ScanFailed _) -> b
    | Findings x, Findings y -> Findings(List.distinctBy (fun f -> f.File, f.Line, f.Rule, f.Commit) (x @ y))
    | Findings _, Clean -> a
    | Clean, _ -> b

/// A version of a file in the changes git lists.
type private Version = { Commit: string option; Path: string; Blob: string }

/// `git log|diff --raw --numstat -z --no-abbrev [--format=format:commit:%H]`: every version a change wrote.
let private parseVersions (text: string) : Version list =
    let rec go (tokens: string list) (commit: string option) (acc: Version list) =
        match tokens with
        | [] -> List.rev acc
        | t :: rest ->
            let t = t.TrimStart '\n'
            if t.StartsWith("commit:", StringComparison.Ordinal) then
                let head = t.Split('\n', 2)
                go ((if head.Length > 1 then [ head[1] ] else []) @ rest) (Some(head[0].Substring "commit:".Length)) acc
            elif t.StartsWith ':' then
                let f = t.Split ' '
                match rest with
                | path :: rest when f.Length >= 5 && f[1].StartsWith("100", StringComparison.Ordinal) ->
                    go rest commit ({ Commit = commit; Path = path; Blob = f[3] } :: acc)
                | _ :: rest -> go rest commit acc // deleted, a link or a commit of another repository
                | [] -> List.rev acc
            else go rest commit acc // the numbers
    go (text.Split '\000' |> Array.toList) None []

let private gitLimitMs = 120_000

/// Text files whose content git keeps out of a diff (an attribute `-diff`, a `binary` driver) or rewrites for it
/// (`textconv`): gitleaks, which reads the diff, cannot see a secret in them.
let private hiddenVersions (env: (string * string) list) (folder: string) (versions: Version list) : Result<(Version * string) list, string> =
    let git args = Repos.runGitFor env folder args gitLimitMs
    let failed, attributes =
        versions
        |> List.map (fun v -> v.Path)
        |> List.distinct
        |> List.chunkBySize 200
        |> List.map (fun paths -> git ([ "check-attr"; "--cached"; "-z"; "diff"; "--" ] @ paths))
        |> List.partition Result.isError
    match failed with
    | Error e :: _ -> Error e
    | _ ->
        let valueOf =
            [ for a in attributes do
                  match a with
                  | Ok text -> yield! text.Split '\000' |> Array.chunkBySize 3 |> Array.filter (fun f -> f.Length = 3) |> Array.map (fun f -> f[0], f[2])
                  | Error _ -> () ]
            |> Map.ofList
        let drivers = Collections.Generic.Dictionary<string, bool>()
        let hides (value: string) =
            match value with
            | "unspecified"
            | "set" -> false
            | "unset" -> true
            | driver ->
                match drivers.TryGetValue driver with
                | true, h -> h
                | _ ->
                    let set (key: string) = match git [ "config"; "--get"; $"diff.{driver}.{key}" ] with Ok v -> v.Trim() <> "" | Error _ -> false
                    let h = set "textconv" || set "binary"
                    drivers[driver] <- h
                    h
        let wanted = versions |> List.filter (fun v -> valueOf |> Map.tryFind v.Path |> Option.exists hides) |> List.distinctBy (fun v -> v.Path, v.Blob)
        let rec read (left: Version list) (acc: (Version * string) list) =
            match left with
            | [] -> Ok(List.rev acc)
            | v :: rest ->
                match Repos.blobFor env folder v.Blob gitLimitMs with
                | Error e -> Error e
                // what git itself calls binary: a NUL byte near the start
                | Ok bytes when int64 bytes.Length > maxScanBytes || Array.IndexOf(bytes, 0uy, 0, min 8000 bytes.Length) >= 0 -> read rest acc
                | Ok bytes -> read rest ((v, Text.Encoding.UTF8.GetString bytes) :: acc)
        read wanted []

/// Scans those hidden versions as files: all versions of a file in one staged file, so the accepted configuration sees the
/// real path. A line that was in the file before (`before`) is not new, as in the diff.
let private scanHidden
    (runner: Runner)
    (exe: string)
    (project: string)
    (root: string)
    (emptyFolder: string)
    (inputs: string list)
    (honourInline: bool)
    (prefix: string)
    (before: string -> string option)
    (hidden: (Version * string) list)
    : ScanOutcome =
    if hidden.IsEmpty then Clean
    else
        let src = Path.Combine(root, "hidden")
        let report = Path.Combine(root, "hidden.json")
        let lines = Dictionary<string, (Version * int * string)[]>()
        let taken = HashSet<string>()
        let failed =
            hidden
            |> List.groupBy (fun (v, _) -> v.Path)
            |> List.tryPick (fun (path, versions) ->
                let rel = if prefix = "" then path else prefix + "/" + path
                let all =
                    [| for (v, text) in versions do
                           for (i, l) in Array.indexed (text.Replace("\r\n", "\n").Split '\n') -> v, i + 1, l |]
                // two names that differ in case only are one file on some disks
                let staged = if taken.Add(HandoffRules.pathKey rel) then rel else $"other-{taken.Count}-{lines.Count}/{rel}"
                lines[staged] <- all
                match Registry.writeUserState (Path.Combine(src, staged)) (String.Join("\n", all |> Array.map (fun (_, _, l) -> l))) with
                | Error e -> Some e
                | Ok() -> None)
        match failed with
        | Some e -> ScanFailed $"a version of a file could not be staged for the scan ({e})"
        | None ->
            let marks = if honourInline then [] else [ "--ignore-gitleaks-allow" ]
            let args = [ "dir"; "." ] @ marks @ withoutIgnore emptyFolder inputs @ commonArgs report
            match outcomeOf (runner exe args src [] scanTimeoutMs) (readReport report) with
            | Findings fs ->
                let fs = fs |> List.map (fun f -> { f with File = (if f.File.StartsWith "./" then f.File.Substring 2 else f.File); Commit = None })
                let at (file: string) (n: int) =
                    match lines.TryGetValue file with
                    | true, ls when n >= 1 && n <= ls.Length -> Some ls[n - 1]
                    | _ -> None
                let known (file: string) = at file 1 |> Option.bind (fun (v, _, _) -> before v.Path) |> Option.map baselineKeys
                match newOnly (fun _ -> false) known (fun file n -> at file n |> Option.map (fun (_, _, l) -> l)) (Findings fs) with
                | Findings fs ->
                    fs
                    |> List.map (fun f ->
                        match at f.File f.Line with
                        | Some(v, n, _) -> inRepo prefix { f with File = v.Path; Line = n; EndLine = n + (f.EndLine - f.Line); Commit = v.Commit }
                        | None -> f)
                    |> ignored project
                    |> function [] -> Clean | kept -> Findings kept
                | other -> other
            | other -> other

/// Scan the commits reachable from `head` and not from `baseline` (every commit of `head` without one) of the repository at
/// `gitDir`: gitleaks over what `git log -p` prints, with an empty source folder (so no allowlist file of the project is
/// loaded), then the versions a diff hides. Inline markers are not honoured (the step wrote these commits). The range is
/// read with git first: gitleaks reports one git cannot read as clean.
let private scanCommits (runner: Runner) (exe: string) (project: string) (prefix: string) (gitDir: string) (baseline: string option) (head: string) : ScanOutcome =
    let range = match baseline with Some b -> $"{b}..{head}" | None -> head
    let whose = if prefix = "" then "" else $" of the repo '{prefix}'"
    let root = Path.Combine(scanDir (), Guid.NewGuid().ToString("N"))
    let report = Path.Combine(root, "report.json")
    try
        match Registry.writeUserState report "", gitScanCwd root, scanInputs project root with
        | Error e, _, _
        | _, Error e, _ -> ScanFailed e
        | _, _, Error e -> ScanFailed $"the scan could not prepare its inputs ({e})"
        | Ok(), Ok cwd, Ok(inputs, cfg) ->
            let env = scanEnv gitDir cwd prefix
            let list = [ "log"; "--no-textconv"; "--no-ext-diff"; "--no-renames"; "--raw"; "--numstat"; "--no-abbrev"; "-z"; "--format=format:commit:%H"; range; "--" ]
            match Repos.runGitFor env cwd list gitLimitMs |> Result.bind (fun text -> hiddenVersions env cwd (parseVersions text) |> Result.map (fun h -> text, h)) with
            | Error e -> ScanFailed $"git could not read the new commits{whose} ({e})"
            | Ok(text, _) when text.Trim() = "" -> Clean
            | Ok(_, hidden) ->
                // The options work with every git; gitleaks splits them at blanks, so a path with a blank needs the settings.
                let options = if prefix = "" || prefix.Contains ' ' then [] else [ $"--src-prefix=a/{prefix}/"; $"--dst-prefix=b/{prefix}/" ]
                let printed = prefix = "" || not options.IsEmpty || prefixFromConfig ()
                let used = if printed then inputs else withoutIgnore cwd inputs
                let args = [ "git"; "."; "--log-opts"; String.Join(' ', options @ [ range ]); "--ignore-gitleaks-allow" ] @ used @ commonArgs report
                let seen =
                    match outcomeOf (runner exe args cwd env scanTimeoutMs) (readReport report) with
                    | Findings fs ->
                        let fs = fs |> List.map (inRepo prefix)
                        (match (if printed then fs else ignored project fs) with [] -> Clean | kept -> Findings kept)
                    | other -> other
                let before (path: string) =
                    baseline |> Option.bind (fun b -> Repos.runGitFor env cwd [ "cat-file"; "blob"; $"{b}:{path}" ] gitLimitMs |> Result.toOption)
                scanHidden runner exe project root cwd inputs false prefix before hidden |> bothOutcomes seen |> withFirebase cfg
    finally
        Registry.deleteUserStateTree root

/// Scan the commits `head..HEAD` of the workspace's own repository (an agent step that committed).
let scanHistory (runner: Runner) (exe: string option) (project: string) (head: string) : ScanOutcome =
    match exe, gitOut project [ "rev-parse"; "--absolute-git-dir" ] with
    | None, _ -> ScannerMissing
    | _, None -> ScanFailed "git rev-parse --absolute-git-dir failed in the project"
    | Some exe, Some gitDir -> scanCommits runner exe project "" gitDir (Some head) "HEAD" |> withToolHashes project

/// Spec 021 (FR-012): scan the new commits of the repo at `prefix` (relative to the workspace `project`), those of `head`
/// that `baseline` does not reach. The accepted allowlist is the workspace's; findings carry workspace-relative paths.
let scanRepoHistory (runner: Runner) (exe: string option) (project: string) (prefix: string) (baseline: string option) (head: string) : ScanOutcome =
    match exe, cannotScanRepo project prefix, Repos.runGit (Path.Combine(project, prefix)) [ "rev-parse"; "--absolute-git-dir" ] 15_000 with
    | None, _, _ -> ScannerMissing
    | _, Some why, _ -> ScanFailed why
    | _, _, Error e -> ScanFailed $"git could not read the new commits of the repo '{prefix}' ({e})"
    | Some exe, None, Ok gitDir -> scanCommits runner exe project prefix (gitDir.TrimEnd('\r', '\n')) baseline head

/// The 3-part `.gitleaksignore` line of a finding (`file:rule:line`), the form that matches the step done and pre-commit
/// scans. (A 4-part `commit:file:rule:line` fingerprint from a `gitleaks git` report does not match them.)
let fingerprint (f: Finding) : string = $"{f.File}:{f.Rule}:{f.Line}"

/// The remedy line after the findings: remove the secret; a false positive is allowlisted by the human with the exact
/// `.gitleaksignore` lines named, then `reins secrets accept`.
let remedyFor (fs: Finding list) : string =
    // A .gitleaksignore entry is one line, so a file name with a line break has none.
    let named, unnamed = fs |> List.truncate 20 |> List.partition (fun f -> not (HandoffRules.hasControlChar f.File))
    let fps = named |> List.map fingerprint |> List.distinct
    let lines =
        (if fps.IsEmpty then "" else $""" (for the findings above: {String.Join(", ", fps)})""")
        + (if unnamed.IsEmpty then "" else " (a file whose name holds a line break cannot be allowlisted: rename it)")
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
    /// A linked worktree (a session copy, FR-021): git runs the hook of the repository in its main folder, which the tool
    /// does not write from here. `fault`: why that hook does not scan, None when it does.
    | OfMain of path: string * fault: string option

let private git (cwd: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        match Tools.runArgvInHook exe args cwd 15_000 with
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

/// Git runs a hook only when it is executable (Windows has no such bit).
let private runsAsHook (path: string) : bool =
    OperatingSystem.IsWindows() || (try File.GetUnixFileMode path &&& UnixFileMode.UserExecute <> UnixFileMode.None with _ -> false)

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
            let ofMain =
                match Repos.mainOf top with
                | Some main when PathSafety.realPath hooksDir = PathSafety.realPath (Path.Combine(main, ".git", "hooks")) -> Some main
                | _ -> None
            if ofMain.IsSome && not (PathSafety.isUnder rootReal (PathSafety.realPath hooksDir)) then
                let text = try (if File.Exists hook then Some(File.ReadAllText hook) else None) with _ -> None
                match text with
                | Some t when hasHookLine t -> OfMain(hook, (if runsAsHook hook then None else Some "the file is not executable, so git does not run it"))
                | Some _ -> OfMain(hook, Some "the pre-commit hook there does not run the scan")
                | None -> OfMain(hook, Some "there is no pre-commit hook")
            elif not (PathSafety.isUnder rootReal (PathSafety.realPath hooksDir)) then
                Unsafe($"the hooks folder {hooksDir} is outside the project (a git worktree or submodule, or a project inside a larger repository)", hook :: places)
            elif PathSafety.isLink hook then Unsafe($"{hook} is a link", hook :: places)
            else
                let existing = try (if File.Exists hook then Some(File.ReadAllText hook) else None) with _ -> None
                match chainHook existing with
                | Error why -> Unsafe(why, hook :: places)
                | Ok(_, "current") -> Current hook
                | Ok(content, what) -> Write(hook, content, what)

let private makeExecutable (path: string) : unit =
    if not (OperatingSystem.IsWindows()) then
        (try
            let mode = File.GetUnixFileMode path
            File.SetUnixFileMode(path, mode ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute ||| UnixFileMode.OtherExecute)
         with _ -> ())

let warnLine (why: string) =
    $"WARN git pre-commit hook not installed: {why}; commits are not scanned for secrets until you add this line to your pre-commit hook: {hookLine}"

/// `apply`/`update`: install or chain the hook (journaled write through PathSafety, exec bit set). Lines to print.
let installPreCommit (target: string) : string list =
    try
        match planPreCommit target with
        | NotGit _ -> [ "INFO git pre-commit hook: not a git repository, nothing installed (run reins update after git init)" ]
        | Current hook when not (runsAsHook hook) ->
            makeExecutable hook
            [ "OK git pre-commit hook: made executable again, git had not run it" ]
        | Current _ -> []
        | OfMain(_, None) -> []
        | OfMain(hook, Some why) -> [ $"WARN git pre-commit hook: git runs the one of the main folder for this worktree ({hook}), and {why}; commits here are not scanned until the human runs reins apply (in a listed repo: reins repos add --hook) in the workspace" ]
        | Unsafe(why, places) ->
            let added = places |> List.tryFind (fun f -> try File.Exists f && hasHookLine (File.ReadAllText f) with _ -> false)
            match added with
            | Some f -> [ $"OK git pre-commit hook: {why}; your {f} runs {hookLine}" ]
            | None -> [ warnLine why ]
        | Write(path, content, what) ->
            PathSafety.SafeFile.WriteAllText(path, content)
            makeExecutable path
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
        | Current hook when not (runsAsHook hook) ->
            "fail", $"git pre-commit secret scan installed in {Path.GetRelativePath(target, hook).Replace('\\', '/')}, but the file is not executable, so git does not run it; run chmod +x on it, or reins apply"
        | Current hook -> "pass", $"git pre-commit secret scan installed ({Path.GetRelativePath(target, hook).Replace('\\', '/')})"
        | OfMain(hook, None) -> "pass", $"git pre-commit secret scan installed in the main folder of this worktree ({hook})"
        | OfMain(hook, Some why) ->
            "warn", $"git pre-commit secret scan: git runs the hook of the main folder of this worktree ({hook}), and {why}; the human runs reins apply (in a listed repo: reins repos add --hook) in the workspace"
        | Unsafe(why, places) ->
            match places |> List.tryFind (fun f -> try File.Exists f && hasHookLine (File.ReadAllText f) with _ -> false) with
            | Some f -> "pass", $"git pre-commit secret scan: {why}; {f} runs {hookLine}"
            | None -> "warn", $"git pre-commit secret scan not installed: {why}; add this line to your pre-commit hook: {hookLine}"
        | Write(_, _, "chained") -> "fail", "git pre-commit secret scan missing from your existing pre-commit hook; run reins apply (it adds a marked block and keeps your hook)"
        | Write _ -> "fail", "git pre-commit secret scan not installed; run reins apply"
    with ex -> "warn", $"git pre-commit secret scan: status unknown ({ex.Message})"

/// Spec 021: the workspace above `top` (the top of a git work tree) whose table lists it as a repo, with the repo's path in
/// that workspace; None for any other repository.
let private workspaceOf (top: string) : (string * string) option =
    let rec up (folder: string | null) =
        match folder with
        | null -> None
        | d ->
            match Repos.repoOf d (Repos.read d).Repos top with
            | Some r when PathSafety.isUnder (PathSafety.realPath top) (PathSafety.realPath (Repos.folderOf d r)) -> Some(d, r.Path)
            | _ -> up (Path.GetDirectoryName d)
    try up (Path.GetDirectoryName(top.TrimEnd('/', '\\'))) with _ -> None

/// `reins repos add --hook`: `installPreCommit` with whether the hook is in place afterwards.
let installRepoHook (folder: string) : bool * string list =
    let lines = installPreCommit folder
    match preCommitStatus folder with
    | "pass", text -> true, (if lines.IsEmpty then [ "OK " + text ] else lines)
    | _, text -> false, (if lines.IsEmpty then [ "WARN " + text ] else lines)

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
        // Spec 021 (D2): run in a repo that a workspace above it lists, the accepted allowlist is the workspace's, and the
        // paths are relative to the workspace, as in step done.
        let listedIn = workspaceOf (Path.GetFullPath top)
        // Else the project whose accepted allowlist applies: the nearest folder with pipeline.manifest.json from cwd up to
        // the top of the work tree (else the top).
        let project =
            let topFull = Path.GetFullPath top
            match listedIn with
            | Some(workspace, _) -> workspace
            | None ->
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
                let prefix = match listedIn with Some(_, repo) -> repo | None -> ""
                // An older git prints paths relative to the repo: gitleaks would read the entries of the ignore file for the
                // wrong files, so they are applied to its findings.
                let oldGit = listedIn.IsSome && not (prefixFromConfig ())
                let used = if oldGit then withoutIgnore scanCwd inputs else inputs
                let args = [ "git"; "."; "--pre-commit"; "--staged" ] @ used @ commonArgs report
                let env = scanEnv gitDir scanCwd prefix @ absEnv "GIT_INDEX_FILE" @ absEnv "GIT_OBJECT_DIRECTORY"
                let note =
                    (match allowlistNoteOf project with Some n -> [ $"Note: {n}." ] | None -> [])
                    @ (if oldGit && configNamesPaths project then [ "Note: the path rules of .gitleaks.toml do not match in a repo of a workspace with this git; git 2.45 or newer is needed for them." ] else [])
                let named (o: ScanOutcome) =
                    match o with
                    | Findings fs when listedIn.IsSome ->
                        let fs = fs |> List.map (inRepo prefix)
                        (match (if oldGit then ignored project fs else fs) with [] -> Clean | kept -> Findings kept)
                    | _ -> withToolHashes top o
                let hidden () =
                    let list = [ "diff"; "--cached"; "--no-textconv"; "--no-ext-diff"; "--no-renames"; "--raw"; "--numstat"; "--no-abbrev"; "-z" ]
                    match Repos.runGitFor env scanCwd list gitLimitMs |> Result.bind (parseVersions >> hiddenVersions env scanCwd) with
                    | Error e -> ScanFailed $"git could not read the staged changes ({e})"
                    | Ok versions ->
                        let before (path: string) = Repos.runGitFor env scanCwd [ "cat-file"; "blob"; $"HEAD:{path}" ] gitLimitMs |> Result.toOption
                        scanHidden runner exe project root scanCwd inputs true prefix before versions
                let seen = outcomeOf (runner exe args scanCwd env scanTimeoutMs) (readReport report) |> named
                let outcome = match seen with ScanFailed _ | ScannerMissing -> seen | _ -> bothOutcomes seen (hidden ())
                match outcome |> withFirebase cfg with
                | Clean -> 0, ""
                | Findings fs ->
                    let lines = fs |> List.truncate 30 |> List.map (fun f -> $"  {f.File}:{f.Line} ({f.Rule})")
                    let more = if fs.Length > 30 then [ $"  … and {fs.Length - 30} more" ] else []
                    let fps = fs |> List.truncate 30 |> List.map fingerprint |> List.distinct
                    let ignoreFileOf = if listedIn.IsSome then " of the workspace" else ""
                    1,
                    String.Join(
                        "\n",
                        [ $"reins: commit blocked: gitleaks found {fs.Length} secret(s) in the staged changes:" ]
                        @ lines
                        @ more
                        @ [ "Remove the secret (read it at run time from an environment variable or a secret store), rotate it if it was real, stage again and commit. "
                            + $"""A false positive is allowlisted by the human: add these lines to .gitleaksignore{ignoreFileOf} ({String.Join(", ", fps)}), then run {acceptCommand} in a terminal, or put a gitleaks:allow comment on that line.""" ]
                        @ note
                    )
                | ScanFailed why -> 1, $"reins: commit blocked: the secret scan failed ({why}); fix gitleaks (reins tools check), then commit again."
                | ScannerMissing -> 1, "reins: commit blocked: gitleaks is not installed."
        finally
            Registry.deleteUserStateTree root

let gitPreCommit (cwd: string) : int * string = gitPreCommitWith realRunner (gitleaksExe ()) cwd
