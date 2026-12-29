module Agentic.Tool.MarkRules

// Spec 022 step 4 (FR-028, FR-034): what in a changed file wants a look of its own, found by plain rules. Pure: texts in, hits out.
//
// - It reads the whole file and not the diff, so a statement over several lines is one statement. A hit counts when the change touched
//   one of its lines, or when the file did not have it before (the comment around it was removed, say).
// - Comments do not count, strings do: they hold the SQL and the commands of a program. What language a file is in, its name says.
// - The patterns run in linear time (`NonBacktracking`), so a long line costs nothing special.
// - What it cannot see: a statement put together at run time, a deletion under the name of a function of the project, SQL that a
//   library makes. `docs/lanes-and-checkpoints.md` says so to the human.

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// Something in a file that has a mark: its lines, and the text by which it is found again in the file as it was.
type Hit =
    { Kind: string
      /// For a destructive one what is lost, else what was found.
      Why: string
      What: string
      From: int
      Until: int }

// Literals: a value of this file would make all its patterns when it is read, a third of a second for whoever only wants the word.
[<Literal>]
let destructive = "destructive"
[<Literal>]
let access = "access"
[<Literal>]
let structure = "structure"
[<Literal>]
let migration = "migration"

let private rx (pattern: string) = Regex(pattern, RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)
let private rxi (pattern: string) = Regex(pattern, RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant ||| RegexOptions.IgnoreCase)

/// A text without the characters that nobody sees.
let visible (s: string) : string =
    let hidden (c: char) = Char.GetUnicodeCategory c = UnicodeCategory.Format || (c >= '\uFE00' && c <= '\uFE0F')
    if s |> Seq.exists hidden then String.Concat(s |> Seq.filter (hidden >> not)) else s

// ---------------------------------------------------------------------------
// Names
// ---------------------------------------------------------------------------

let private wordRx = Regex(@"\p{Lu}+(?!\p{Ll})|\p{Lu}?\p{Ll}+|\p{Lo}+", RegexOptions.CultureInvariant)

/// The whole words of a name, also of one like AuthStore: `author` does not hold `auth`.
let words (s: string) : string list = [ for m in wordRx.Matches(visible s) -> m.Value.ToLowerInvariant() ]

let private partsOf (path: string) : string array = (visible path).Replace('\\', '/').ToLowerInvariant().Split '/'
let private nameOf (path: string) : string = Array.last (partsOf path)
let private folders (path: string) : string array = let p = partsOf path in p[.. p.Length - 2]
let private extOf (path: string) : string = Path.GetExtension(nameOf path)

let private documents =
    set [ ".md"; ".markdown"; ".mdx"; ".txt"; ".rst"; ".adoc"; ".org"; ".csv"; ".tsv"; ".log"; ".patch"; ".diff"; ".pdf"; ".svg"; ".snap" ]

/// Text for people, where a command is only spoken about.
let isDocument (path: string) : bool =
    documents.Contains(extOf path) || List.contains (nameOf path) [ "license"; "readme"; "changelog"; "notice"; "authors"; "codeowners" ]

/// A file that a database runs as it is.
let isSql (path: string) : bool = List.contains (extOf path) [ ".sql"; ".ddl"; ".psql"; ".pgsql" ]

/// A file of a tool that changes a database: a program or SQL below a folder with one of the usual names.
let isMigration (path: string) : bool =
    let above = folders path
    (above |> Array.exists (fun f -> f = "migrations" || f = "migration" || f = "migrate") || (Array.contains "alembic" above && Array.contains "versions" above))
    && (isSql path || List.contains (extOf path) [ ".cs"; ".fs"; ".vb"; ".py"; ".rb"; ".ts"; ".js"; ".mjs"; ".cjs"; ".java"; ".kt"; ".php"; ".go"; ".rs"; ".ex"; ".exs"; ".xml" ])

/// By its folder, or by the first or last word of its name (`test_cart.py`, `CartTests.cs`, `cart.spec.ts`). A migration and an SQL
/// file are one by the folder only: `0003_drop_test_results.sql` is none.
let isTest (path: string) : bool =
    folders path |> Array.exists (fun f -> List.contains f [ "test"; "tests"; "__tests__"; "spec"; "testdata" ] || f.EndsWith ".tests" || f.EndsWith ".test")
    || (not (isSql path) && not (isMigration path)
        && (match words (Path.GetFileNameWithoutExtension((visible path).Replace('\\', '/'))) with
            | [] -> false
            | all -> List.contains (List.head all) [ "test"; "tests" ] || List.contains (List.last all) [ "test"; "tests"; "spec"; "specs" ]))

/// A program, a script or a configuration that is no test.
let isCode (path: string) : bool = not (isDocument path) && not (isTest path)

let private accessWords =
    set [ "auth"; "oauth"; "authn"; "authz"; "webauthn"; "authentication"; "authorization"; "secret"; "secrets"; "credential"; "credentials"; "password"; "passwords"; "passkey"; "passkeys"
          "permission"; "permissions"; "acl"; "rbac"; "signing"; "keys" ]

let private settings = set [ ".yml"; ".yaml"; ".json"; ".env"; ".tf"; ".tfvars"; ".toml"; ".ini"; ".config"; ".conf"; ".cfg"; ".properties"; ".xml" ]
let private projectFiles = set [ "package.json"; "go.mod"; "cargo.toml"; "pyproject.toml"; "pom.xml"; "build.gradle"; "build.gradle.kts"; "gemfile"; "composer.json" ]

/// What the name alone says: a kind and the reason. `inRepo`: the path relative to its own repository. `isNew`: it was not there before.
let byName (path: string) (inRepo: string) (isNew: bool) (isRemoved: bool) : (string * string) list =
    let name, ext, above = nameOf path, extOf path, folders inRepo
    let has (f: string) = Array.contains f above
    [ match HandoffRules.protectedAreaOf (visible path) |> Option.orElseWith (fun () -> HandoffRules.protectedAreaOf (visible inRepo)) with
      | Some area -> access, $"it lies in the protected area {area}"
      | None -> ()
      if List.contains ext [ ".pem"; ".key"; ".pfx"; ".p12" ] || name.StartsWith ".env" || name.StartsWith "id_rsa" || name.StartsWith "id_ed25519" then
          access, "its name is that of a file with a key or a secret"
      elif isCode path then
          match words inRepo |> List.filter accessWords.Contains |> List.distinct with
          | [] -> ()
          | found -> access, $"""its name says {String.Join(", ", found)}"""
      if (has ".github" && (has "workflows" || has "actions")) || has ".circleci" || List.contains name [ ".gitlab-ci.yml"; "jenkinsfile"; "azure-pipelines.yml"; "bitbucket-pipelines.yml" ] then
          access, "the server that builds and releases runs it"
      if isMigration path && not (name.EndsWith ".designer.cs" || name.EndsWith "modelsnapshot.cs") then migration, "it changes a database"
      // what a removed file held is in git
      if not isRemoved && settings.Contains ext && not (isTest path) && (partsOf inRepo |> Array.exists (fun p -> words p |> List.exists (fun w -> w = "prod" || w = "production"))) then
          destructive, "how production runs until now: " + (if isNew then "the file is new, and what held before is not known" else "its settings change when this is applied")
      if isNew && isCode path && (projectFiles.Contains name || List.contains ext [ ".csproj"; ".fsproj"; ".vbproj" ]) then structure, "a new project" ]

// ---------------------------------------------------------------------------
// Dependencies
// ---------------------------------------------------------------------------

let private goRx = rx @"^\s*(?:require\s+)?([\w./~-]+\.[\w./~-]+)\s+(v[0-9]\S*)"
let private pipRx = rx @"^\s*([A-Za-z0-9][\w.\[\],-]*)\s*([=<>!~][^#;]*)?"
let private quotedPipRx = rx "[\"']([A-Za-z0-9][\\w.-]*(?:\\[[\\w,-]*\\])?)\\s*([=<>!~][^\"']*)?[\"']"
let private tomlRx = rx "^\\s*[\"']?([\\w.-]+)[\"']?\\s*=\\s*(.+)$"
let private gemRx = rx "^\\s*gem\\s*\\(?\\s*[\"']([^\"']+)[\"']\\s*(?:,\\s*[\"']([^\"']+)[\"'])?"
let private gradleRx = rx "[\"']([\\w.-]+:[\\w.-]+):([\\w.+-]+)[\"']"

/// The packages a project file names, each with its version as it is written. Empty for a file that is none, or that cannot be read.
let dependencies (path: string) (text: string) : Map<string, string> =
    let name, ext = nameOf path, extOf path
    let lines = text.Split '\n'
    let json (sections: string list) =
        match (try JsonNode.Parse(text, documentOptions = Text.Json.JsonDocumentOptions(CommentHandling = Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true)) with _ -> null) with
        | :? JsonObject as o ->
            [ for s in sections do
                  match o[s] with
                  | :? JsonObject as x -> for KeyValue(k, v) in x do k, string v
                  | _ -> () ]
        | _ -> []
    let xml () =
        match (try Xml.Linq.XDocument.Parse text |> Some with _ -> None) with
        | None -> []
        | Some doc ->
            let child (e: Xml.Linq.XElement) (n: string) = e.Elements() |> Seq.tryFind (fun x -> x.Name.LocalName = n) |> Option.map (fun x -> x.Value.Trim()) |> Option.defaultValue ""
            let attribute (e: Xml.Linq.XElement) (n: string) = e.Attributes() |> Seq.tryFind (fun a -> a.Name.LocalName = n) |> Option.map (fun a -> a.Value.Trim()) |> Option.defaultValue ""
            [ for e in doc.Descendants() do
                  match e.Name.LocalName with
                  | "PackageReference" | "PackageVersion" | "GlobalPackageReference" ->
                      match attribute e "Include" + attribute e "Update" with
                      | "" -> ()
                      | id -> id, (match attribute e "Version" with "" -> child e "Version" | v -> v)
                  | "dependency" when child e "artifactId" <> "" -> child e "groupId" + ":" + child e "artifactId", child e "version"
                  | _ -> () ]
    let byLine (r: Regex) = [ for m in Seq.map r.Match lines do if m.Success then m.Groups[1].Value, m.Groups[2].Value.Trim() ]
    let toml () =
        let mutable section = ""
        let mutable inList = false
        [ for l in lines do
              let l = l.Trim()
              if l.StartsWith '#' then ()
              elif l.StartsWith '[' && not inList then section <- l.Trim('[', ']', ' ')
              elif inList || (section = "project" && l.StartsWith "dependencies") || section = "project.optional-dependencies" then
                  for m in quotedPipRx.Matches l do m.Groups[1].Value, m.Groups[2].Value.Trim()
                  inList <- section = "project" && not (l.EndsWith ']')
              elif section.EndsWith "dependencies" then
                  let m = tomlRx.Match l
                  if m.Success then m.Groups[1].Value, m.Groups[2].Value.Trim() ]
    (if name = "package.json" then json [ "dependencies"; "devDependencies"; "peerDependencies"; "optionalDependencies" ]
     elif name = "composer.json" then json [ "require"; "require-dev" ]
     elif name = "pom.xml" || List.contains ext [ ".csproj"; ".fsproj"; ".vbproj"; ".props"; ".targets" ] then xml ()
     elif name = "go.mod" then byLine goRx
     elif name.StartsWith "requirements" && ext = ".txt" then byLine pipRx |> List.filter (fun (n, _) -> n <> "")
     elif name = "cargo.toml" || name = "pyproject.toml" then toml ()
     elif name = "gemfile" then byLine gemRx
     elif name.StartsWith "build.gradle" then [ for m in gradleRx.Matches text -> m.Groups[1].Value, m.Groups[2].Value ]
     else [])
    |> Map.ofList

/// The packages that are new or have another version than before.
let newDependencies (path: string) (before: string) (after: string) : string list =
    let was = dependencies path before
    [ for KeyValue(name, version) in dependencies path after do
          match was.TryFind name with
          | None -> $"{name} {version}".Trim()
          | Some old when old <> version -> $"{name} {old} to {version}"
          | Some _ -> () ]

// ---------------------------------------------------------------------------
// The text of a file, without its comments
// ---------------------------------------------------------------------------

type private Style =
    { Line: string list
      Block: (string * string) list
      Quotes: string list
      /// A plain string may go over the end of a line.
      Long: bool }

let private cLike = { Line = [ "//" ]; Block = [ "/*", "*/" ]; Quotes = [ "\"\"\""; "\""; "'"; "`" ]; Long = false }
let private hash = { Line = [ "#" ]; Block = []; Quotes = [ "\"\"\""; "'''"; "\""; "'" ]; Long = false }
let private markup = { Line = []; Block = [ "<!--", "-->" ]; Quotes = []; Long = false }

/// Not known: nothing is taken for a comment.
let private plain = { Line = []; Block = []; Quotes = []; Long = false }

let private styleOf (path: string) : Style =
    let name = nameOf path
    match extOf path with
    | ".fs" | ".fsx" | ".fsi" | ".ml" -> { cLike with Block = [ "(*", "*)" ]; Quotes = [ "\"\"\""; "\"" ]; Long = true }
    | ".rs" -> { cLike with Quotes = [ "\"" ]; Long = true }
    | ".php" -> { cLike with Line = [ "//"; "#" ]; Quotes = [ "\""; "'" ]; Long = true }
    | ".json" | ".jsonc" -> { cLike with Quotes = [ "\"" ] }
    | ".cs" | ".ts" | ".tsx" | ".js" | ".jsx" | ".mjs" | ".cjs" | ".java" | ".kt" | ".kts" | ".scala" | ".go" | ".swift" | ".dart" | ".c" | ".h" | ".cc" | ".cpp" | ".hpp" | ".m" | ".groovy" | ".gradle" | ".prisma" | ".proto" ->
        cLike
    | ".csproj" | ".fsproj" | ".vbproj" | ".props" | ".targets" | ".xml" | ".html" | ".htm" | ".cshtml" | ".razor" | ".config" | ".xaml" -> markup
    | ".vue" | ".svelte" -> { cLike with Block = [ "/*", "*/"; "<!--", "-->" ] }
    | ".sh" | ".bash" | ".zsh" | ".rb" -> { hash with Long = true; Quotes = [ "\""; "'" ] }
    | ".ps1" | ".psm1" -> { hash with Block = [ "<#", "#>" ]; Quotes = [ "\""; "'" ]; Long = true }
    | ".py" | ".yml" | ".yaml" | ".toml" | ".tf" | ".tfvars" | ".ini" | ".cfg" | ".conf" | ".properties" | ".env" | ".ex" | ".exs" | ".r" | ".pl" -> hash
    | ".lua" | ".hs" | ".elm" -> { cLike with Line = [ "--" ]; Block = [] }
    | ".bat" | ".cmd" -> { Line = [ "::" ]; Block = []; Quotes = []; Long = false }
    | ".vb" -> { cLike with Line = [ "'" ]; Block = []; Quotes = [ "\"" ] }
    | _ when name.StartsWith "dockerfile" || name.StartsWith "makefile" || name.StartsWith ".env" || List.contains name [ "gemfile"; "rakefile"; "containerfile"; "justfile" ] -> hash
    | _ when name = "jenkinsfile" -> cLike
    | _ -> plain

/// `Text` has blanks for every comment, `Code` also for the content of every string, so a place in one is the same place in the
/// others. `Strings`: where the content of each begins and ends.
type private Source = { Text: string; Code: string; Strings: (int * int) list }

/// A sign that ends a line for a database or a language, and not for git: it ends a comment and counts as no line, as \f.
let private linesOf (raw: string) : string =
    (visible raw).Replace("\r\n", "\n").Replace('\v', ' ').Replace('\f', ' ').Replace('\r', '\f').Replace('\u2028', '\f').Replace('\u2029', '\f').Replace('\u0085', '\f')

/// What one database reads differently from another: \' in a text, -- without a blank, a quote in a comment with # or in a name in [ ].
let private unclearSqlRx = rx @"\\'|\w--\w|[\w)][ \t]*--\d|#[^\n]*'|\[\w[^\]\n']*'[^\]\n]*\]"
let private tagRx = Regex(@"\G\$(?:[A-Za-z_]\w*)?\$", RegexOptions.CultureInvariant)

/// A file of SQL, read with its texts ('' and "" in them are a sign), its names in quotes and the bodies in $$. When it ends inside
/// something that is open, or when databases read it differently, it is there a second time as it stands, with its comments: what is
/// not surely a comment hides nothing.
let private sqlSources (raw: string) : Source list =
    let s = linesOf raw
    let text, code = StringBuilder s, StringBuilder s
    let strings = List<int * int>()
    let at (word: string) (i: int) = String.CompareOrdinal(s, i, word, 0, word.Length) = 0
    let blank (sb: StringBuilder) (a: int) (b: int) = for i in a .. b - 1 do if s[i] <> '\n' && s[i] <> '\f' then sb[i] <- ' '
    let mutable isOpen = false
    let mutable tags = true
    let rec read (from: int) (until: int) =
        let mutable i = from
        while i < until do
            match s[i] with
            | '-' when at "--" i ->
                let e = match s.IndexOfAny([| '\n'; '\f' |], i, until - i) with -1 -> until | e -> e
                blank text i e
                blank code i e
                i <- e
            // a database runs what stands in /*! */
            | '/' when at "/*" i && not (at "/*!" i) ->
                let e = match (if i + 2 > until then -1 else s.IndexOf("*/", i + 2, until - i - 2, StringComparison.Ordinal)) with -1 -> isOpen <- true; until | e -> e + 2
                blank text i e
                blank code i e
                i <- e
            | '\'' | '"' | '`' as q ->
                let mutable e = i + 1
                while e < until && (s[e] <> q || (e + 1 < until && s[e + 1] = q)) do e <- e + (if s[e] = q then 2 else 1)
                if e >= until then isOpen <- true
                let e = min e until
                if q = '\'' then
                    strings.Add((i + 1, e))
                    blank code (i + 1) e
                i <- e + 1
            | '$' when tags ->
                match tagRx.Match(s, i) with
                | m when m.Success && i + m.Length <= until ->
                    let from = i + m.Length
                    match s.IndexOf(m.Value, from, until - from, StringComparison.Ordinal) with
                    | -1 ->
                        // no look for the end of each of many
                        isOpen <- true
                        tags <- false
                        i <- from
                    | e ->
                        read from e
                        i <- e + m.Length
                | _ -> i <- i + 1
            | _ -> i <- i + 1
    read 0 s.Length
    let known = { Text = text.ToString(); Code = code.ToString(); Strings = List.ofSeq strings }
    known :: (if isOpen || unclearSqlRx.IsMatch s then [ { Text = s; Code = s; Strings = [] } ] else [])

let private sourceOf (path: string) (raw: string) : Source =
    let style = styleOf path
    // a line that goes on after its end is one line: \ in a shell, ` in PowerShell. The line break stays for the count, as \v
    let s =
        let s = linesOf raw
        if extOf path = ".ps1" || extOf path = ".psm1" then s.Replace("`\n", " \v")
        elif style.Line = [ "#" ] || style = plain then s.Replace("\\\n", " \v")
        else s
    let text, code = StringBuilder s, StringBuilder s
    let strings = List<int * int>()
    let at (word: string) (i: int) = i + word.Length <= s.Length && String.CompareOrdinal(s, i, word, 0, word.Length) = 0
    let blank (sb: StringBuilder) (a: int) (b: int) = for i in a .. b - 1 do if s[i] <> '\n' && s[i] <> '\v' && s[i] <> '\f' then sb[i] <- ' '
    // a comment does not go on in the next line, whatever sign ends it
    let lineEnd (i: int) = match s.IndexOfAny([| '\n'; '\v'; '\f' |], i) with -1 -> s.Length | e -> e
    let isSharp = (style.Quotes |> List.contains "'") |> not && style.Long
    let mutable i = 0
    while i < s.Length do
        let lineMark = style.Line |> List.tryFind (fun m -> at m i)
        let begins = i = 0 || Char.IsWhiteSpace s[i - 1] || ";(){}[],".Contains s[i - 1]
        match lineMark, style.Block |> List.tryFind (fun (o, _) -> at o i), style.Quotes |> List.tryFind (fun q -> at q i) with
        // `#` and `'` stand inside words too
        | Some m, _, _ when m.Length > 1 || begins ->
            let e = lineEnd i
            blank text i e
            blank code i e
            i <- e
        // a database runs what stands in /*! */
        | _, Some(o, close), _ when not (o = "/*" && at "/*!" i) ->
            let e = match s.IndexOf(close, i + o.Length, StringComparison.Ordinal) with -1 -> s.Length | e -> e + close.Length
            blank text i e
            blank code i e
            i <- e
        | _, _, Some q ->
            let from = i + q.Length
            let verbatim = q = "\"" && i > 0 && (s[i - 1] = '@' || (s[i - 1] = '$' && i > 1 && s[i - 2] = '@'))
            let long = q.Length = 3 || q = "`" || style.Long || verbatim
            let mutable e = from
            let mutable isOver = false
            while not isOver do
                if e >= s.Length then isOver <- true
                elif s[e] = '\n' && not long then isOver <- true
                elif s[e] = '\\' && not verbatim && q.Length = 1 && e + 1 < s.Length then e <- e + 2
                elif verbatim && at "\"\"" e then e <- e + 2
                elif at q e then isOver <- true
                else e <- e + 1
            let e = min e s.Length
            strings.Add((from, e))
            blank code from e
            i <- if e < s.Length && at q e then e + q.Length else e
        // the character '"' in a language whose ' is no quote
        | _ when isSharp && s[i] = '\'' && i + 2 < s.Length && (s[i + 2] = '\'' || (s[i + 1] = '\\' && i + 3 < s.Length && s[i + 3] = '\'')) -> i <- (if s[i + 1] = '\\' then i + 4 else i + 3)
        | _ -> i <- i + 1
    { Text = text.ToString(); Code = code.ToString(); Strings = List.ofSeq strings }

/// The number of the line that each place is in.
let private lineOf (s: string) : int -> int =
    let ends = [| for i in 0 .. s.Length - 1 do if s[i] = '\n' || s[i] = '\v' then i |]
    fun at -> (match Array.BinarySearch(ends, at) with n when n >= 0 -> n | n -> ~~~n) + 1

let private spaceRx = rx @"\s+"
let private oneLine (s: string) : string = spaceRx.Replace(s, " ").Trim()
let private shorten (n: int) (s: string) : string = if s.Length <= n then s else s.Substring(0, n) + "..."

// ---------------------------------------------------------------------------
// SQL
// ---------------------------------------------------------------------------

let private name' = "((?:[\\w.$@#%{}:]|\"[^\"\\n]+\"|`[^`\\n]+`|\\[[^\\]\\n]+\\])+)"

let private dropRx = rxi (@"\bDROP\s+(TEMPORARY\s+)?(TABLE|COLUMN|DATABASE|SCHEMA|PARTITION|TABLESPACE|KEYSPACE|MATERIALIZED\s+VIEW|USER|ROLE|OWNED\s+BY)\s+(?:IF\s+EXISTS\s+)?(?:" + name' + "|'[^'\\n]+')")
let private alterRx = rxi (@"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?" + name')
/// ALTER TABLE orders DELETE WHERE, as ClickHouse writes it.
let private alterDeleteRx = rxi (@"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?" + name' + @"(?:\s+ON\s+CLUSTER\s+\S+)?\s+(DELETE)\b")
/// What a DROP of an ALTER TABLE takes that is no column and not in `dropRx`.
let private dropUnusedRx = rxi @"^(?:UNUSED\s+COLUMNS|COLUMNS\s+CONTINUE)\b"
let private dropVersionsRx = rxi @"^SYSTEM\s+VERSIONING\b"
let private dropClusteringRx = rxi @"^CLUSTERING\s+KEY\b"
let private dropPartitionRx = rxi "^(?:IF\\s+EXISTS\\s+)?(?:DETACHED\\s+)?(?:(?:SUB)?PARTITIONS?\\s*[\\w'\"`(\\[$@{:]|PART\\s+')"
let private truncateRx = rxi (@"\bTRUNCATE\s+(TABLE\s+)?(?:ONLY\s+)?" + name')
let private deleteRx = rxi (@"\bDELETE\s+(?:TOP\s*\([^)]+\)\s*)?(?:(?:LOW_PRIORITY|QUICK|IGNORE)\s+)*(?:(" + name' + @"(?:\s*,\s*" + name' + @")*)\s+)?FROM\s+(?:ONLY\s+)?" + name')
let private overwriteRx = rxi (@"\bINSERT\s+OVERWRITE\s+(?:TABLE\s+|INTO\s+)?" + name')
let private replaceTableRx = rxi (@"\bCREATE\s+OR\s+REPLACE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?" + name')
let private mergeRx = rxi (@"\bMERGE\s+(?:INTO\s+)?" + name' + @"[^;]*?\bTHEN\s+DELETE\b")
let private bareDeleteRx = rxi (@"(?:^|[;\n\f]|\bBEGIN|\bTHEN|\bELSE)\s*(DELETE)\s+" + name')
/// What can follow DELETE where it is no statement: ON DELETE CASCADE, a trigger, a right.
let private noTable = [ "from"; "top"; "on"; "or"; "cascade"; "set"; "restrict"; "no"; "to"; "when"; "output"; "where"; "in" ]
/// What can stand after the name of a table before SET.
let private hints = @"(?:\s*(?:\b(?:WITH|(?:SUB)?PARTITION(?:\s+FOR)?|(?:USE|FORCE|IGNORE)\s+(?:INDEX|KEY)))?\s*\((?:[^()]|\([^()]*\))*\)|\s+INDEXED\s+BY\s+\w+|\s+NOT\s+INDEXED)*"
let private partitionRx = rxi @"^\s*(?:SUB)?PARTITION\b"
/// The second group: more tables than the first one.
let private updateRx =
    rxi (@"\bUPDATE\s+(?:TOP\s*\([^)]+\)\s*)?(?:(?:ONLY|LOW_PRIORITY|IGNORE)\s+)*" + name' + hints + @"(?:\s+(?:AS\s+)?\w+)?" + hints + @"((?:\s*,|\s+(?:NATURAL|INNER|LEFT|RIGHT|FULL|CROSS|OUTER|JOIN|STRAIGHT_JOIN)\b)[^;]{0,1500}?)?\s+SET\b")
let private fromRx = rxi @"\bFROM\b"
let private joinRx = rxi @"^\s*(?:,|(?:AS\s+)?\w*\s*(?:,|\b(?:NATURAL|INNER|LEFT|RIGHT|FULL|CROSS|OUTER|JOIN|STRAIGHT_JOIN|USING)\b))"
let private whereRx = rxi @"\bWHERE\b"
let private everyRowRx = rxi @"^[\s(]*(?:1(?:\s*=\s*1)?|TRUE|'1'\s*=\s*'1')[\s)]*$"
let private nextRx =
    rxi @"^\s*(?:(?:DELETE|UPDATE|INSERT|DROP|TRUNCATE|CREATE|ALTER|GRANT|REVOKE|MERGE|COMMIT|ROLLBACK|GO|DECLARE|EXEC|EXECUTE|SELECT|SET|IF|PRINT|BEGIN|WHILE|CALL|DO|USE|RETURN|RAISERROR|THROW|TRY|COPY|VACUUM|ANALYZE|EXPLAIN)\b|WITH\s+[^\s(])"
/// After one of these a line goes on.
let private goesOn (c: char) : bool = ",=+-*/<>(|".Contains c
/// In an ALTER TABLE the parts begin with DROP and ALTER too.
let private nextAfterAlterRx = rxi @"^\s*(?:DELETE|UPDATE|INSERT|TRUNCATE|CREATE|ALTER\s+TABLE|DROP\s+TABLE|GRANT|REVOKE|MERGE|COMMIT|GO|DECLARE|EXEC)\b"
let private grantRx = rxi @"\b(?:GRANT|REVOKE)\s+(?:GRANT\s+OPTION\s+FOR\s+)?(?:ALL|SELECT|INSERT|UPDATE|DELETE|EXECUTE|USAGE|CREATE|ALTER|DROP|CONNECT|REFERENCES|TRIGGER|TRUNCATE|CONTROL|IMPERSONATE)\b[^;]*?\s(?:ON|TO|FROM)\s"
let private grantRoleRx = rxi @"(?:^|;|\n)\s*(?:GRANT|REVOKE)\s+[^;]+?\s(?:TO|FROM)\s"
let private noColumn =
    set [ "table"; "constraint"; "index"; "key"; "primary"; "foreign"; "unique"; "check"; "default"; "not"; "expression"; "identity"; "partition"; "trigger"; "rule"; "view"; "function"; "procedure"
          "type"; "sequence"; "policy"; "role"; "user"; "login"; "extension"; "materialized"; "temporary"; "database"; "schema"; "tablespace"; "keyspace"; "owned"; "synonym"; "statistics"; "subscription"; "publication"; "period"; "row"; "projection" ]
/// What begins another part of an ALTER TABLE.
let private otherParts = set [ "add"; "drop"; "alter"; "rename"; "modify"; "change"; "set"; "reset"; "enable"; "disable"; "attach"; "detach"; "validate"; "convert"; "owner"; "cluster"; "inherit"; "no"; "force"; "engine"; "algorithm"; "lock"; "comment"; "order"; "with"; "replica"; "auto_increment"; "exchange"; "truncate"; "coalesce"; "reorganize"; "swap" ]

/// No statement is longer for these rules: one that is has no WHERE that anybody finds.
let private longest = 50_000
/// So many places of one rule are looked at in a file; that there are more is said (`Found.Cut`).
let private most = 2_000
let private placesOf (cut: bool ref) (r: Regex) (s: string) : Match list =
    let found = r.Matches s |> Seq.truncate (most + 1) |> Seq.toList
    if found.Length > most then cut.Value <- true
    List.truncate most found

/// Where the statement that begins at `from` ends, and whether a WHERE of its own limits it. A bracket that closes more than was
/// opened ends it as well: a part of a larger statement.
let private statementBefore (next: Regex) (words: bool) (s: string) (from: int) : int * bool =
    let mutable i = from
    let mutable depth = 0
    let mutable until = -1
    let mutable limited = None
    let mutable last = ' '
    let mutable cases = 0
    /// The word that begins at `i`.
    let is (word: string) =
        String.Compare(s, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) = 0 && (i + word.Length >= s.Length || not (Char.IsLetterOrDigit s[i + word.Length] || s[i + word.Length] = '_'))
    /// Neither a DELETE nor an UPDATE has such a word outside of brackets: another statement begins, on the same line. INSERT( is a function.
    let begins () =
        i > from
        && (match Char.ToUpperInvariant s[i] with
            | 'S' -> is "SELECT"
            | 'E' -> (is "ELSE" || is "END") && cases = 0 || is "EXEC" || is "EXECUTE"
            | 'D' -> is "DELETE" || is "DROP"
            | 'I' -> is "INSERT" && not (i + 6 < s.Length && s[i + 6] = '(')
            | 'U' -> is "UPDATE"
            | 'T' -> is "TRUNCATE" && not (i + 8 < s.Length && s[i + 8] = '(')
            | _ -> false)
    while until < 0 do
        if i >= s.Length || i - from > longest || (s[i] = ';' && depth = 0) then until <- min i s.Length
        else
            match s[i] with
            | '(' -> depth <- depth + 1
            | ')' when depth = 0 -> until <- i
            | ')' -> depth <- depth - 1
            | '\'' ->
                // a text ends in its line, or the sign is none that opens one
                let e = s.IndexOf('\'', i + 1)
                let line = s.IndexOf('\n', i + 1)
                if e > 0 && (line < 0 || e < line) then i <- e
            | '\n' | '\v' | '\f' when depth = 0 && not (goesOn last) && next.IsMatch(s.AsSpan(i + 1, min 200 (s.Length - i - 1))) -> until <- i
            | 'w' | 'W' when depth = 0 && limited.IsNone && (i = 0 || not (Char.IsLetterOrDigit s[i - 1] || s[i - 1] = '_')) && whereRx.IsMatch(s.AsSpan(i, min 6 (s.Length - i))) -> limited <- Some(i + 5)
            | c when words && depth = 0 && Char.IsLetter c && (i = 0 || not (Char.IsLetterOrDigit s[i - 1] || "_.@#$".Contains s[i - 1])) ->
                if limited.IsNone && begins () then until <- i
                elif is "CASE" then cases <- cases + 1
                elif is "END" && cases > 0 then cases <- cases - 1
            | _ -> ()
            if until < 0 then
                if not (Char.IsWhiteSpace s[i]) then last <- s[i]
                i <- i + 1
    until, (match limited with Some w -> not (everyRowRx.IsMatch(s.AsSpan(w, max 0 (until - w)))) | None -> false)

let private statement = statementBefore nextRx true

let private quoted (name: string) : string = "'" + shorten 80 (String.Concat(name |> Seq.filter (fun c -> not ("\"`[]".Contains c)))) + "'"

/// A statement without what stands in brackets in it.
let private outside (s: string) : string =
    let sb = StringBuilder()
    let mutable depth = 0
    for c in s do
        if c = '(' then depth <- depth + 1
        elif c = ')' then depth <- max 0 (depth - 1)
        elif depth = 0 then sb.Append c |> ignore
    sb.ToString()

let private oneNameAtRx = rx ("^" + name')
let private nameAtRx = rx ("^" + name' + @"(?:\s*\.\s*" + name' + ")*")
/// Names as they are written: no variable, no place that is filled in later, and no sign that a text ends in.
let private certainRx = rx "^(?:[\\w#][\\w$#]*|\"[^\"]+\"|`[^`]+`|\\[[^\\]]+\\])(?:\\s*\\.\\s*(?:[\\w#][\\w$#]*|\"[^\"]+\"|`[^`]+`|\\[[^\\]]+\\]))*$"
let private nameSpaceRx = rx @"\s*\.\s*"
let private ifExistsRx = rxi @"^IF\s+EXISTS\s+"
let private firstWordRx = rx @"^\w+"
/// What can stand after the last name of a list.
let private afterListRx = rxi @"^\s*(?:$|[;)'""`]|(?:CASCADE|RESTRICT|PURGE|RESTART|CONTINUE|INVALIDATE)\b|(?:[ \t]*\r?[\n\f\v]))"

/// The name that begins at `at`, and where it ends. In a program a full stop after a name is mostly that of a sentence.
let private nameAt (isFile: bool) (s: string) (at: int) : (string * int) option =
    let m = nameAtRx.Match(s, at, min 400 (s.Length - at))
    if not m.Success then None
    else
        let text = if isFile then m.Value else oneNameAtRx.Match(m.Value).Value
        // the end of a text in $$ is none of the name
        let text = match text.IndexOf "$$" with -1 | 0 -> text | i -> text.Substring(0, i)
        let text = text.TrimEnd('.', ':')
        if text = "" then None else Some(text, at + text.Length)

/// The names of a list that begins at `at`, as far as they are surely names, and whether it is known where the list ends. `inAlter`: of
/// an ALTER TABLE, where other parts of the statement stand after a comma too; and only columns are named. Each with its place.
let private namesAt (inAlter: bool) (isFile: bool) (s: string) (at: int) (limit: int) : (int * string) list * bool =
    let blanks (i: int) = (let mutable k = i in (while k < limit && Char.IsWhiteSpace s[k] do k <- k + 1); k)
    let span (i: int) = s.Substring(i, max 0 (min 400 (limit - i)))
    let rec item (i: int) (first: bool) (isColumn: bool) (found: (int * string) list) =
        let i = blanks i
        let i = i + ifExistsRx.Match(span i).Length
        let word = firstWordRx.Match(span i).Value.ToLowerInvariant()
        let after = blanks (i + word.Length)
        // a word with nothing after it that it could go with is a name like any other
        let alone = after >= limit || ",;)".Contains s[after]
        if i >= limit then found, false
        elif inAlter && not alone && word = "column" then item (if s[after] = '(' then after + 1 else after) first true found
        elif inAlter && not alone && noColumn.Contains word then item after first false found
        elif inAlter && not first && not alone && otherParts.Contains word then found, true
        else
            match nameAt isFile s i with
            | None -> found, inAlter && not first
            | Some(name, ends) ->
                let next = blanks ends
                let isLast = afterListRx.IsMatch(span ends)
                if next < limit && s[next] = ',' then item (next + 1) false isColumn (if isColumn then (i, name) :: found else found)
                elif first || isLast then (if isColumn then (i, name) :: found else found), true
                // `, ENGINE = x`
                else found, inAlter
    let opened = inAlter && at < limit && s[at] = '('
    let names, isKnown = item (if opened then at + 1 else at) true true []
    List.rev names, isKnown

/// The DROPs of an ALTER TABLE that can take something from it, each with the place after it: not one in a text or in a name, and
/// none of `ALTER COLUMN x DROP DEFAULT`, which takes a property of a column.
let private dropsIn (s: string) (from: int) (until: int) : (int * int) list =
    let found = ResizeArray<int * int>()
    // a sign after \\ ends no text everywhere, so there a DROP in a text counts too
    let isClear = s.IndexOf("\\'", from, until - from, StringComparison.Ordinal) < 0
    let isWord (i: int) = i < until && (Char.IsLetterOrDigit s[i] || s[i] = '_')
    let wordAt (i: int) = (let mutable e = i in (while isWord e do e <- e + 1); e)
    let blanks (i: int) = (let mutable e = i in (while e < until && Char.IsWhiteSpace s[e] do e <- e + 1); e)
    let is (word: string) (a: int) (b: int) = b - a = word.Length && String.Compare(s, a, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) = 0
    let mutable i = from
    let mutable depth = 0
    /// The part between two commas changes one column.
    let mutable ofColumn = false
    let mutable isFirst = true
    while i < until do
        match s[i] with
        | '\'' | '"' | '`' | '[' when isClear ->
            let e = s.IndexOf((if s[i] = '[' then ']' else s[i]), i + 1, until - i - 1)
            let line = s.IndexOf('\n', i + 1, until - i - 1)
            i <- if e > 0 && (line < 0 || e < line) then e + 1 else i + 1
            isFirst <- false
        | c when isWord i ->
            let e = wordAt i
            if is "DROP" i e then
                let next = blanks e
                if not ofColumn || is "COLUMN" next (wordAt next) then found.Add(i, next)
            elif depth = 0 && (is "ALTER" i e || (isFirst && is "COLUMN" i e)) then ofColumn <- true
            isFirst <- false
            i <- e
        | c ->
            if c = '(' then depth <- depth + 1
            elif c = ')' then depth <- max 0 (depth - 1)
            elif c = ',' && depth = 0 then
                ofColumn <- false
                isFirst <- true
            i <- i + 1
    List.ofSeq found

/// What a text of SQL does, by its places in that text. `isFile`: it is a file of SQL, so also a short form counts that is an English
/// phrase anywhere else. `isWritten`: from the one place to the other stands
/// what the file says, and no variable of a program.
let private sqlIn (cut: bool ref) (isFile: bool) (isWritten: int -> int -> bool) (s: string) : (string * string * int * int) list =
    let hits (r: Regex) = placesOf cut r s
    let alters =
        lazy
            (let found = hits alterRx
             let nextOnes = (found |> List.skip (min 1 found.Length) |> List.map (fun a -> a.Index)) @ [ s.Length ]
             [ for a, next in List.zip found (List.truncate found.Length nextOnes) -> a, min next (fst (statementBefore nextAfterAlterRx false s (a.Index + a.Length))) ])
    let endOf (m: Match) = fst (statement s (m.Index + m.Length))
    let shown (from: int) (until: int) =
        let text = s.Substring(from, max 0 (until - from))
        // it stands in a text itself, and that ends here
        let ends = if (text |> Seq.filter (fun c -> c = '\'') |> Seq.length) % 2 = 1 then text.LastIndexOf '\'' else text.Length
        shorten 160 (oneLine (text.Substring(0, ends)))
    let isCertain (at: int, name: string) = certainRx.IsMatch name && isWritten at (at + name.Length)
    let quoted (name: string) = quoted (nameSpaceRx.Replace(name, "."))
    /// The names in a sentence. None: one of them is not certain, and then the statement itself is shown.
    let listed (names: (int * string) list, isKnown: bool) =
        if not isKnown || names.IsEmpty || not (List.forall isCertain names) then None
        else Some(String.Join(", ", names |> List.truncate 50 |> List.map (snd >> quoted)) + (if names.Length > 50 then $" and {names.Length - 50} more" else ""), names.Length > 1)
    let one (g: Group) = listed (match nameAt isFile s g.Index with Some(name, _) -> [ g.Index, name ], true | None -> [], false)
    let names (from: int) (until: int) = $"what this statement names: {shown from until}"
    let dropped = HashSet<int>()
    [ for m in hits dropRx do
          dropped.Add m.Index |> ignore
          let kind = spaceRx.Replace(m.Groups[2].Value.ToLowerInvariant(), " ")
          // the columns of an ALTER TABLE come below
          let inAlter = kind = "column" && alters.Value |> List.exists (fun (a, until) -> a.Index < m.Index && until >= m.Index)
          let at = if m.Groups[3].Success then m.Groups[3].Index else m.Index + m.Length - 1
          // in a program "drop user" can be a sentence
          let isSentence = not isFile && List.contains kind [ "user"; "role" ] && not (m.Value.StartsWith("DROP", StringComparison.Ordinal))
          if not inAlter && m.Groups[1].Length = 0 && not (m.Groups[3].Value.StartsWith '#') && not isSentence then
              let until = endOf m
              let lost =
                  // PARTITION FOR (…), PARTITION ID '…'
                  let isNoName = kind = "partition" && List.contains (m.Groups[3].Value.ToLowerInvariant()) [ "for"; "id" ]
                  match (if m.Groups[3].Success && not isNoName then listed (namesAt (kind = "column") isFile s at s.Length) else None), kind with
                  | None, _ -> names m.Index until
                  | Some(all, true), "table" -> $"the tables {all} and their rows"
                  | Some(all, _), "table" -> $"the table {all} and its rows"
                  | Some(all, true), "column" -> $"the columns {all} and what every row has in them"
                  | Some(all, _), "column" -> $"the column {all} and what every row has in it"
                  | Some(all, several), ("user" | "role") -> (if several then $"the {kind}s {all} with their rights" else $"the {kind} {all} with its rights")
                  | Some(all, _), "owned by" -> $"all that {all} owns, tables and their rows too"
                  | Some(all, several), "materialized view" -> (if several then $"the materialized views {all} and their rows" else $"the materialized view {all} and its rows")
                  | Some(all, true), _ -> $"the {kind}s {all} and all that is in them"
                  | Some(all, _), _ -> $"the {kind} {all} and all that is in it"
              destructive, lost, m.Index, until
      for a, until in alters.Value do
          let table = one a.Groups[1]
          for from, at in dropsIn s (min until (a.Index + a.Length)) until do
              let rest = s.AsSpan(at, min 200 (until - at)).ToString()
              if dropPartitionRx.IsMatch rest then
                  if not (dropped.Contains from) then destructive, names from until, from, until
              elif dropUnusedRx.IsMatch rest || dropVersionsRx.IsMatch rest then
                  let lost =
                      match table with
                      | None -> $"what this statement names: {shown a.Index until}"
                      | Some(name, _) when dropUnusedRx.IsMatch rest -> $"the columns of {name} that are marked as unused and what every row has in them"
                      | Some(name, _) -> $"the old versions of the rows of {name} that its system versioning kept"
                  destructive, lost, from, until
              elif not (dropClusteringRx.IsMatch rest) then
                  // DROP CONSTRAINT and the like name no column, and then nothing is lost
                  match namesAt true isFile s at until with
                  | [], _ -> if at < until && firstWordRx.Match(s, at, min 40 (until - at)).Value = "" && s[at] <> '(' then destructive, names from until, from, until
                  | found ->
                      let lost =
                          match listed found, table with
                          | Some(all, several), Some(table, _) -> if several then $"the columns {all} of {table} and what every row has in them" else $"the column {all} of {table} and what every row has in it"
                          | Some(all, _), None -> $"{all} and what every row has in it: {shown a.Index until}"
                          | None, _ -> names from until
                      destructive, lost, from, until
      for m in hits replaceTableRx do
          destructive, (match one m.Groups[1] with Some(name, _) -> $"the table {name} and its rows, when there is one with that name" | None -> names m.Index (endOf m)), m.Index, endOf m
      for m in hits mergeRx do
          destructive, (match one m.Groups[1] with Some(name, _) -> $"the rows of {name} that its MERGE deletes" | None -> $"the rows that this MERGE deletes: {shown m.Index (m.Index + m.Length)}"), m.Index, m.Index + m.Length
      for m in hits overwriteRx do
          let until = endOf m
          let isFolder = List.contains (m.Groups[1].Value.ToLowerInvariant()) [ "directory"; "local" ]
          destructive, (match one m.Groups[1] with Some(name, _) when not isFolder -> $"the rows that are in {name} now: it writes over them" | _ when isFolder -> "all that is in the folder that this INSERT OVERWRITE DIRECTORY names" | _ -> $"what this statement writes over: {shown m.Index until}"), m.Index, until
      for m in hits truncateRx do
          let next = m.Index + m.Length
          let name = m.Groups[2].Value
          if (isFile || m.Groups[1].Length > 0) && not (next < s.Length && s[next] = '(') && not (List.contains (name.ToLowerInvariant()) [ "on"; "or"; "to"; "table" ]) then
              let found = if name.Equals("partition", StringComparison.OrdinalIgnoreCase) then None else listed (namesAt false isFile s m.Groups[2].Index s.Length)
              destructive, (match found with Some(all, _) -> $"every row of {all}" | None -> names m.Index (endOf m)), m.Index, endOf m
      let reached (from: int) (until: int) = $"every row that this statement reaches, it has no WHERE: {shown from until}"
      for m in hits deleteRx do
          let table = m.Groups[m.Groups.Count - 1]
          match statement s (m.Index + m.Length) with
          | until, false when not (table.Value.StartsWith '#') ->
              /// The rows that go are those of the names before FROM, and these can be another name for a table.
              let rest = s.Substring(m.Index + m.Length, max 0 (until - m.Index - m.Length))
              let own = m.Groups[1].Value
              let alias = firstWordRx.Match(spaceRx.Replace(rest.TrimStart(), " ") |> fun r -> if r.StartsWith("AS ", StringComparison.OrdinalIgnoreCase) then r.Substring 3 else r).Value
              let isOne = own = "" || (not (joinRx.IsMatch rest) && (own = table.Value || own = alias))
              (match one table with
               | Some(name, _) when isOne && not (rest.TrimStart().StartsWith ',') && not (partitionRx.IsMatch rest) -> destructive, $"the rows of {name}: the statement has no WHERE", m.Index, until
               | _ -> destructive, reached m.Index until, m.Index, until)
          | _ -> ()
      for m in hits alterDeleteRx do
          match statement s (m.Index + m.Length) with
          | until, false -> destructive, (match one m.Groups[1] with Some(name, _) -> $"the rows of {name}: the statement has no WHERE" | None -> reached m.Index until), m.Index, until
          | _ -> ()
      if isFile then
          for m in hits bareDeleteRx do
              let from, table = m.Groups[1].Index, m.Groups[2]
              if not (List.contains (table.Value.ToLowerInvariant()) (noTable @ [ "low_priority"; "quick"; "ignore" ])) then
                  match statement s (m.Index + m.Length) with
                  // with a FROM it is the rule above
                  | until, false when not (table.Value.StartsWith '#') && not (fromRx.IsMatch(outside (s.Substring(from, until - from)))) ->
                      destructive, (match one table with Some(name, _) -> $"the rows of {name}: the statement has no WHERE" | None -> reached from until), from, until
                  | _ -> ()
      for m in hits updateRx do
          let table, more = m.Groups[1], m.Groups[2]
          // in a program "update the list, then set" is a sentence
          if table.Value.ToLowerInvariant() <> "set" && not ((more.Success || m.Value.Contains '(') && not isFile && not (m.Value.StartsWith("UPDATE", StringComparison.Ordinal))) then
              match statement s (m.Index + m.Length) with
              | until, false when not (table.Value.StartsWith '#') ->
                  (match one table with
                   // with a FROM the name before SET can be another name for a table
                   | Some(name, _) when not more.Success && not (partitionRx.IsMatch(s.Substring(table.Index + table.Length, m.Index + m.Length - table.Index - table.Length))) && not (fromRx.IsMatch(outside (s.Substring(m.Index, until - m.Index)))) ->
                       destructive, $"what was in every row of {name}: the statement has no WHERE", m.Index, until
                   | _ -> destructive, $"what was in {reached m.Index until}", m.Index, until)
              | _ -> ()
      for r in (if isFile then [ grantRx; grantRoleRx ] else [ grantRx ]) do
          for m in hits r do if m.Length < 500 then access, $"it changes rights: {shorten 80 (oneLine m.Value)}", m.Index + (m.Length - m.Value.TrimStart(';', '\n', ' ').Length), endOf m ]

let private execRx = rxi @"\bEXEC(?:UTE)?\b"
/// After a text of SQL: another one or a name that is put to it, and the text that goes on after that name.
let private putToRx = rx @"^'\s*(?:\|\||\+)\s*(?:[nN]?'|([@\w.]+(?:\([^()';]*\))?)(?:\s*(?:\|\||\+)\s*[nN]?')?)"
let private joinedRx = rx @"^[\s+&.\\]*[@$fFrRbBuU]{0,2}$"
let private nameBetweenRx = rx "^[\"'`]\\s*[+&]\\s*([\\w.]+(?:\\([^()\"']*\\))?)\\s*[+&]\\s*[@$]{0,2}[\"'`]$"
let private nameAfterRx = rx "^[\"'`]\\s*[+&]\\s*([\\w.]+)"

/// The texts of a file that can be SQL, each with the place in the file of every character: the whole of an SQL file; in a program
/// each string, with the ones it is put together with, and, where a language has texts without quotes, what is outside of them.
let private sqlTexts (path: string) (src: Source) : (bool * string * (int -> int) * (int -> int -> bool)) list =
    if isSql path then
        // a text that is only stored or printed runs nothing; every other one can be run (EXECUTE '...')
        let sb = StringBuilder src.Text
        let s = src.Code
        /// Where a name stands that is put in when it runs.
        let putIn = ResizeArray<int * int>()
        /// 'DROP TABLE ' || t || ';' becomes one text, as long as before.
        let putTogether (from: int) =
            let m = putToRx.Match(src.Text, from, min 400 (src.Text.Length - from))
            if m.Success then
                let name = m.Groups[1]
                let goesOn = m.Value.EndsWith '\''  && m.Length > 1
                for k in m.Index .. m.Index + m.Length - 1 do if not (Char.IsWhiteSpace sb[k]) then sb[k] <- ' '
                if name.Success then
                    // where no other text comes, the last sign has to be the quote that ends it
                    let at = if goesOn then name.Index else name.Index - 1
                    for k in 0 .. name.Length - 1 do sb[at + k] <- name.Value[k]
                    if not goesOn then sb[at + name.Length] <- '\''
                    putIn.Add(at, at + name.Length)
        let mutable last = ' '
        let mutable i = 0
        /// The statement that begins here only stores or prints its texts.
        let mutable stores = false
        let starts (from: int) =
            let mutable a = from
            while a < s.Length && (Char.IsWhiteSpace s[a] || s[a] = '(') do a <- a + 1
            let mutable b = a
            while b < s.Length && b - a < 10 && Char.IsLetter s[b] do b <- b + 1
            stores <- List.contains (s.Substring(a, b - a).ToLowerInvariant()) [ "insert"; "select"; "comment"; "update"; "raise"; "print"; "values"; "delete" ]
        let next (upTo: int) =
            while i < upTo do
                (if s[i] = ';' then starts (i + 1)
                 elif (s[i] = '\n' || s[i] = '\f') && not (goesOn last) && nextRx.IsMatch(s.AsSpan(i + 1, min 200 (s.Length - i - 1))) then starts (i + 1))
                if not (Char.IsWhiteSpace s[i]) then last <- s[i]
                i <- i + 1
        starts 0
        for a, b in src.Strings do
            let from = i
            next a
            // it begins a statement of its own, also after another one on the same line
            if stores && a > from && execRx.IsMatch(s.AsSpan(from, a - from)) then stores <- false
            if stores then for k in a .. b - 1 do sb[k] <- ' '
            else putTogether b
            i <- max i b
        let holdsNone (from: int) (until: int) =
            // the places stand in their order
            let mutable low, high = 0, putIn.Count
            while low < high do
                let mid = (low + high) / 2
                if snd putIn[mid] <= from then low <- mid + 1 else high <- mid
            low >= putIn.Count || fst putIn[low] >= until
        [ true, sb.ToString(), id, holdsNone ]
    else
        // "DELETE FROM " + table + " WHERE id = 1": the parts, and a name between or after them
        let quotes = [| '"'; '\''; '`' |]
        let groups =
            (src.Strings, [])
            ||> List.foldBack (fun (a, b) groups ->
                match groups with
                | ((c, d) :: more) :: rest when c - b < 400 ->
                    let between = src.Text.Substring(b, c - b)
                    let m = nameBetweenRx.Match between
                    if joinedRx.IsMatch(between.Trim quotes) then ((a, b) :: (c, d) :: more) :: rest
                    elif m.Success then ((a, b) :: (b + m.Groups[1].Index, b + m.Groups[1].Index + m.Groups[1].Length) :: (c, d) :: more) :: rest
                    else [ a, b ] :: groups
                | _ -> [ a, b ] :: groups)
        let written = HashSet(src.Strings)
        [ for g in groups do
              let last = snd (List.last g)
              let m = nameAfterRx.Match(src.Text.Substring(last, min 200 (src.Text.Length - last)))
              let g = if m.Success then g @ [ last + m.Groups[1].Index, last + m.Groups[1].Index + m.Groups[1].Length ] else g
              // a line of a text that goes on in the next one
              let text = String.Join("", [ for a, b in g -> src.Text.Substring(a, b - a) ]).Replace("\\\n", "  ")
              if text.Length > 8 then
                  let starts = g |> List.scan (fun at (a, b) -> at + (b - a)) 0
                  let place (i: int) =
                      let k = (starts |> List.findIndexBack (fun s -> s <= i)) |> min (g.Length - 1)
                      min (snd g[k]) (fst g[k] + i - starts[k])
                  let isWritten (from: int) (until: int) = List.zip3 g (List.truncate g.Length starts) starts.Tail |> List.forall (fun (part, a, b) -> b <= from || a >= until || written.Contains part)
                  false, text, place, isWritten
          if (styleOf path).Quotes.IsEmpty || List.contains (extOf path) [ ".sh"; ".bash"; ".zsh"; ".rb"; ".yml"; ".yaml"; ".php" ] then false, src.Code, id, (fun _ _ -> true) ]

// ---------------------------------------------------------------------------
// Calls and commands
// ---------------------------------------------------------------------------

let private callRx =
    rxi @"\b(drop_?tables?|drop_?table_?if_?exists|drop_?columns?|drop_?schema|drop_?database|drop_?collection|drop_?all_?tables|drop_join_table|dropIfExists|remove_?columns?|remove_reference|delete_?data|DeleteModel|RemoveField)\b(?:\s*\(|\s+(?::|""|'|tableName))"
/// Names that mean something else in a program that is no migration.
let private onlyThere (call: string) : bool = call.StartsWith("remove", StringComparison.OrdinalIgnoreCase) || call.StartsWith("delete", StringComparison.OrdinalIgnoreCase)
let private madeRx = rxi @"\b(?:def|function|fn|func|fun|let|sub|void|member|override|import|abstract)\s+(?:\w+\.)?$"
let private argumentRx = rx "\"([^\"\\n]+)\"|'([^'\\n]+)'|:([a-z_]\\w*)"

/// A folder for what nobody keeps: below /tmp, or the one the system names. A name that only sounds like one is none.
let private tempRx =
    rx "^[\"']?(?:(?:/private)?(?:/var)?/tmp/[^\\s]|\\$TMPDIR(?:/|$)|\\$\\{TMPDIR(?::-/tmp/?)?\\}|\\$\\(mktemp\\b|\\$env:(?:TEMP|TMP)\\b|%(?:TEMP|TMP)%)|\\b(?:GetTempPath|os\\.tmpdir|tempfile\\.\\w+|os\\.TempDir|Dir\\.tmpdir)\\s*\\("
let private isTemp (s: string) : bool = tempRx.IsMatch(s.Trim()) && not (s.Contains "..")
/// A variable of a shell and what it is given: a value, or something nobody sees here.
let private givenRx = rx @"(?:^|[\s;])(\w+)=(\S*)|\b(?:for|read(?:\s+-\w+)*)\s+(\w+)"
let private variableRx = rx @"^\$\{?(\w+)\}?(?:/|$)"

/// What stands between the brackets of a call, or up to the end of the line of one without.
let private argumentsAt (s: string) (from: int) : int * string =
    let opened = from > 0 && s[from - 1] = '('
    let mutable depth, i = 0, from
    let mutable until = -1
    while until < 0 do
        if i >= s.Length || i - from > 2000 then until <- min i s.Length
        elif opened && s[i] = ')' && depth = 0 then until <- i
        elif not opened && (s[i] = '\n' || s[i] = ';') then until <- i
        else
            (if s[i] = '(' then depth <- depth + 1 elif s[i] = ')' then depth <- depth - 1)
            i <- i + 1
    until, s.Substring(from, until - from)

/// Calls that delete a folder with all in it: the call, whose brackets hold the folder.
let private folderCallRx =
    rxi @"\b(rmtree|remove_tree|os\.RemoveAll|remove_dir_all|FileUtils\.(?:rm_rf|rm_r|rmtree|remove_dir|remove_entry\w*|deleteDirectory)|deleteRecursively|rimraf(?:\.\w+)?)\s*\(|\bremoveItem\s*\(\s*at\w*\s*:"
/// Calls that do so when an argument says so.
let private folderCallIfRx = rxi @"(\bDirectory\.Delete|\.Delete|\brm|\brmSync|\brmdir|\brmdirSync)\s*\("
let private recursiveRx = rxi @"(?:^\s*|,\s*)(?:recursive\s*[:=]\s*)?true\s*$|\brecursive[""']?\s*[:=]\s*true\b"
let private rmRx = rx @"\brm\s"
let private rmListRx = rx "[\"']rm[\"']\\s*[,;]?\\s*\\[?\\s*[\"'](?:-\\w*[rR]\\w*|--recursive)[\"']([^\\n\\])]*)"
let private psRx = rxi @"\b(?:Remove-Item|rd|rmdir|del|ri)\s"
let private cmdRx = rxi @"\b(?:rd|rmdir|del)(?:\s+/\w)*\s+/s\b"
let private rimrafRx = rx @"\brimraf\s"
let private findRx = rx @"\bfind\s+([^\n;|]+?)\s(?:-delete|-exec\s+rm)\b"
let private rowsRx = rx @"[^\n;]*(?:\.(delete_all|destroy_all)\b|\.(?:deleteMany|delete_many|DeleteMany(?:Async)?)\s*\(\s*(?:(?:\{\s*(?:where\s*:\s*\{\s*\}\s*,?\s*)?\}\s*|\w+\s*=>\s*true\s*)(?:,[^\n)]*)?)?\))"
let private xargsRx = rx @"\bxargs\s[^\n;|&]*?\brm\b[^\n;|&]*"
let private toolRx = rxi @"\b(dropdb\s+\S+|db:drop\b|db:reset\b|migrate\s+reset\b|--accept-data-loss\b|ef\s+database\s+drop\b|FLUSHALL\b|FLUSHDB\b)"

let private pushRx = rx @"\bgit\b[^\n;|&]*?\spush\b"
let private gitRx =
    rx @"\bgit\b[^\n;|&]*?\s(?:reset\b[^\n;|&""']*--hard\b|filter-branch\b|filter-repo\b|reflog\s+(?:expire|delete)\b|update-ref\s+(?:-d|--delete)\b|branch\s+-D\b|clean\s+-\w*f|gc\b[^\n;|&""']*--prune=now)"
let private gitListRx =
    rx "[\"'](?:--force-with-lease[^\"'\\n]*|--hard|filter-branch|filter-repo)[\"']|[\"']update-ref[\"'][\\s,;]+[\"'](?:-d|--delete)[\"']|[\"']reflog[\"'][\\s,;]+[\"'](?:expire|delete)[\"']|[\"']branch[\"'][\\s,;]+[\"']-D[\"']|[\"']push[\"'][^\\])]*[\"'](?:--force|-f|--mirror|--delete)[\"']"

let private rightsRx =
    rxi "\\b(?:chmod|chown|chgrp|icacls|setfacl)\\s+[-\\w+./$~\"'{]|\\b(?:chmod|chown|lchown|fchmod|fchown)(?:Sync)?\\s*\\(|[\"'](?:chmod|chown|icacls|setfacl)[\"']|\\b(?:SetUnixFileMode|SetAccessControl)\\s*\\("

let private commandsIn (cut: bool ref) (path: string) (src: Source) : (string * string * int * int) list =
    let hits (r: Regex) = placesOf cut r src.Text
    let cut = shorten
    let s = src.Text
    let shown (m: Match) = cut 80 (oneLine m.Value)
    let folder (args: string) = $"all that is in the folder {cut 80 (oneLine args)}"
    let isShell = List.contains (extOf path) [ ".ps1"; ".psm1" ]
    // the image of a container is made anew each time, so nothing of a person is lost in it
    let isImage = (nameOf path).Contains "dockerfile" || (nameOf path).StartsWith "containerfile"
    /// The words that follow a command: up to the end of the command, and of the string it stands in.
    let inString = src.Strings |> List.toArray
    let wordsAfter (at: int) : int * string array =
        let own = match Array.BinarySearch(inString, (at, Int32.MaxValue)) with n when n >= 0 -> n | n -> ~~~n - 1
        let limit = if own >= 0 && at <= snd inString[own] then snd inString[own] else s.Length
        let until = match s.IndexOfAny([| '\n'; ';'; '|'; '&'; ')' |], at, min 2000 (s.Length - at)) with -1 -> min limit (at + 2000) | e -> min limit e
        until, s.Substring(at, max 0 (until - at)).Split([| ' '; '\t'; '\v' |], StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun w -> w.Trim('"', '\''))
    /// Variables of a shell that hold a temporary folder wherever they are given something.
    let temps =
        lazy
            (givenRx.Matches s
             |> Seq.groupBy (fun m -> m.Groups[1].Value + m.Groups[3].Value)
             |> Seq.filter (fun (_, ms) -> ms |> Seq.forall (fun m -> m.Groups[1].Success && isTemp m.Groups[2].Value))
             |> Seq.map fst
             |> set)
    let isTemp (arg: string) =
        isTemp arg
        || (let v = variableRx.Match arg in v.Success && not (arg.Contains "..") && temps.Value.Contains v.Groups[1].Value)
    let isOption (w: string) = w.StartsWith '-' || (w.StartsWith '/' && w.Length = 2)
    let folders (from: int) (until: int) (args: string array) =
        let asked = args |> Array.filter (fun a -> a <> "" && a <> "\\" && not (isOption a))
        if asked.Length > 0 && asked |> Array.forall isTemp then None
        else Some(destructive, (if asked.Length = 0 then "all that is in the folders it is given" else folder (String.Join(" ", asked))), from, until)
    let wordBefore (at: int) = (s.Substring(max 0 (at - 40), at - max 0 (at - 40)).Split([| ' '; '\n'; '\v'; '\t'; '"'; '\'' |]) |> Array.filter (fun w -> w <> "") |> Array.tryLast |> Option.defaultValue "")
    [ if not isImage then
          for m in hits rmRx do
              let until, args = wordsAfter (m.Index + m.Length)
              if not (m.Index > 0 && "-._$".Contains s[m.Index - 1])
                 && not (List.contains (wordBefore m.Index) [ "git"; "npm"; "pnpm"; "yarn"; "docker"; "podman"; "kubectl" ])
                 && args |> Array.exists (fun f -> f = "--recursive" || (f.StartsWith '-' && not (f.StartsWith "--") && (f.Contains 'r' || f.Contains 'R'))) then
                  yield! Option.toList (folders m.Index until args)
          for m in hits xargsRx do destructive, $"the files it is given: {shown m}", m.Index, m.Index + m.Length
          for m in hits rmListRx do
              let args = m.Groups[1].Value.Split([| ' '; ','; ';' |], StringSplitOptions.RemoveEmptyEntries)
              if args.Length = 0 || not (args |> Array.forall isTemp) then destructive, folder (shown m), m.Index, m.Index + m.Length
          for m in hits psRx do
              let until, args = wordsAfter (m.Index + m.Length)
              if (isShell || m.Value.StartsWith("Remove-Item", StringComparison.OrdinalIgnoreCase))
                 && args |> Array.exists (fun a -> a.Length > 1 && "-recurse".StartsWith((a.Split(':')[0]).ToLowerInvariant(), StringComparison.Ordinal)) then
                  yield! Option.toList (folders m.Index until args)
          for m in hits cmdRx do
              let until, args = wordsAfter (m.Index + m.Length)
              yield! Option.toList (folders m.Index until args)
          for m in hits rimrafRx do
              let until, args = wordsAfter (m.Index + m.Length)
              if args.Length > 0 && not (List.contains args[0] [ "from"; "="; ":" ]) then yield! Option.toList (folders m.Index until args)
          for m in hits findRx do
              let where = m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.takeWhile (fun w -> not (w.StartsWith '-' || "(!\\".Contains w[0]))
              yield! Option.toList (folders m.Index (m.Index + m.Length) [| for w in where -> w.Trim('"', '\'') |])
          for m in hits folderCallRx do
              let until, args = argumentsAt s (m.Index + m.Length)
              if not (isTemp args) then destructive, folder args, m.Index, until
          for m in hits folderCallIfRx do
              let until, args = argumentsAt s (m.Index + m.Length)
              if recursiveRx.IsMatch args && not (isTemp args) then destructive, folder (if args.Contains ',' then args.Substring(0, args.IndexOf ',') else shown m + args + ")"), m.Index, until
      for m in hits rowsRx do if not (m.Groups[1].Success && m.Value.Contains("where", StringComparison.OrdinalIgnoreCase)) then destructive, $"every row it reaches: {shown m}", m.Index, m.Index + m.Length
      for m in hits toolRx do destructive, $"the database it is run against: {shown m}", m.Index, m.Index + m.Length
      for m in hits callRx do
          let made = madeRx.IsMatch(s.Substring(max 0 (m.Index - 80), min 80 m.Index))
          if not made && (isMigration path || not (onlyThere m.Groups[1].Value)) then
              let from = m.Index + m.Length - (if m.Value.EndsWith '(' then 0 else 1)
              let until, args = argumentsAt s from
              let names = [ for a in argumentRx.Matches args -> quoted (a.Groups[1].Value + a.Groups[2].Value + a.Groups[3].Value) ] |> List.distinct |> List.truncate 3
              let call = m.Groups[1].Value
              let named = if names.IsEmpty then cut 80 (oneLine args) else String.Join(", ", names)
              let lost =
                  match call.ToLowerInvariant() with
                  | c when c.Contains "column" || c.Contains "field" || c.Contains "reference" -> $"a column and what every row has in it: {call} {named}"
                  | c when c.Contains "data" && c.StartsWith "delete" -> $"rows: {call} {named}"
                  | c when c.Contains "schema" || c.Contains "database" || c.Contains "all" -> $"all tables in it and their rows: {call} {named}"
                  | _ -> $"the table {named} and its rows"
              destructive, lost, m.Index, until
      for m in hits pushRx do
          let until, args = wordsAfter (m.Index + m.Length)
          if args |> Array.exists (fun a -> a = "-f" || a = "-d" || a.StartsWith "--force" || a = "--mirror" || a = "--delete" || ((a.StartsWith '+' || a.StartsWith ':') && a.Length > 1)) then
              let asked = cut 80 (String.Join(" ", args))
              destructive, $"commits on the server that it replaces or takes away: git push {asked}", m.Index, until
      for r in [ gitRx; gitListRx ] do for m in hits r do if m.Length < 500 then destructive, $"commits or files that git then has no name for: {shown m}", m.Index, m.Index + m.Length
      for m in hits rightsRx do access, $"it changes rights: {shown m}", m.Index, m.Index + m.Length ]

// ---------------------------------------------------------------------------
// The part of a migration that undoes it
// ---------------------------------------------------------------------------

let private downRx = rx @"\b(?:Down|downgrade|down)\s*(?:=|:|\()"
let private rubyLineRx = rx @"^(?:def\s+(down|change)|(end))\b"
let private sqlMarkRx = Regex(@"^[ \t]*--[ \t]*(?:\+goose[ \t]+|\+migrate[ \t]+|migrate:)(up|down)\b", RegexOptions.CultureInvariant ||| RegexOptions.Multiline ||| RegexOptions.IgnoreCase)

/// Every `def down` of a Ruby file up to the `end` with the same indent, and whether there is a `def change`.
let private rubyDowns (s: string) : (int * int) list * bool =
    let ends = Dictionary<string, List<int>>()
    let downs = List<string * int>()
    let mutable changes = false
    let mutable at = 0
    for l in s.Split '\n' do
        let word = l.TrimStart(' ', '\t')
        let m = rubyLineRx.Match word
        if m.Success then
            let indent = l.Substring(0, l.Length - word.Length)
            if m.Groups[2].Success then
                (match ends.TryGetValue indent with
                 | true, xs -> xs.Add at
                 | _ -> ends[indent] <- List [ at ])
            elif m.Groups[1].Value = "down" then downs.Add((indent, at))
            else changes <- true
        at <- at + l.Length + 1
    [ for indent, from in downs do
          match ends.TryGetValue indent with
          | true, xs ->
              let n = match xs.BinarySearch from with n when n >= 0 -> n | n -> ~~~n
              if n < xs.Count then from, xs[n] + indent.Length + 3
          | _ -> () ],
    changes

/// A statement that only says something, or reads: it undoes nothing.
let private idleRx =
    rxi "^(?:(?:pass|\\.\\.\\.|begin|commit|end|go|none|nil|null|undefined|true|false|return|super)$|(?:await\\s+|return\\s+)?(?:promise\\.resolve\\(\\s*\\)|task\\.completedtask|none|nil|null|undefined|true|false)$|(?:print|puts|console\\.\\w+|logger\\.\\w+|logging\\.\\w+)\\b[^\\n]*$|[\"'`]|(?:await\\s+|return\\s+)?(?:\\w+\\.)*(?:sql|execute|raw|query|exec)\\w*\\s*\\(\\s*[@$fr]*[\"'`]+\\s*select\\b[^\\n]*$)"
let private idleSqlRx = rxi @"^(?:SELECT|PRINT|BEGIN|COMMIT|ROLLBACK|START|END|GO|SET|USE)\b"
/// What comes after one of these is not reached.
let private refusesRx = rxi @"^(?:raise|throw|abort|fail|signal|raiserror|panic\w*|do\s+\$\w*\$\s*begin\s+raise)\b"

/// So many places are looked at that could begin the part that undoes a migration: each is followed to its end.
let private mostDowns = 200

/// Where in the code the head of a function ends that begins at `from`: after its brackets, when they come before its body.
let private headEnd (code: string) (from: int) : int =
    match code.IndexOf('(', from), code.IndexOfAny([| '{'; ';' |], from) with
    | -1, _ -> from
    | opens, body when body >= 0 && body < opens -> from
    | opens, _ ->
        let mutable depth, i = 1, opens + 1
        while depth > 0 && i < code.Length do
            (if code[i] = '(' then depth <- depth + 1 elif code[i] = ')' then depth <- depth - 1)
            i <- i + 1
        if depth = 0 then i else from

/// Whether the statements of a part that undoes a migration do more than to read, to say something or to refuse.
let private doesMore (sql: bool) (body: string) : bool =
    let statements =
        if sql then
            let sb = StringBuilder()
            for l in body.Split('\n', '\f') do sb.Append(if nextRx.IsMatch l then ";" else "\n").Append l |> ignore
            sb.ToString().Split ';'
        else body.Split(';', '\n')
    statements
    |> Seq.map (fun x -> x.Trim())
    |> Seq.filter (fun x -> x <> "" && not ((if sql then idleSqlRx else idleRx).IsMatch x))
    |> Seq.tryHead
    |> Option.exists (refusesRx.IsMatch >> not)

/// Whether a file of SQL can undo anything: it does more than to read.
let undoesSomething (path: string) (raw: string) : bool = not (isSql path) || doesMore true (sqlSources raw).Head.Text

/// Where in a migration stands what undoes it: that part runs only when somebody goes back.
let private undoing (path: string) (raw: string) (src: Source) : (int * int) list =
    if not (isMigration path) then []
    else
        match extOf path with
        | _ when isSql path ->
            let marks = [ for m in sqlMarkRx.Matches((visible raw).Replace("\r\n", "\n")) -> m.Index, m.Groups[1].Value.ToLowerInvariant() ]
            [ for (at, what), next in List.zip marks ((marks |> List.map fst |> List.skip (min 1 marks.Length)) @ (if marks.IsEmpty then [] else [ src.Text.Length ])) do if what = "down" then at, next ]
        | ".rb" -> fst (rubyDowns src.Text)
        | ".py" ->
            [ for m in Seq.truncate mostDowns (downRx.Matches src.Code) do
                  let start = src.Code.LastIndexOf('\n', m.Index) + 1
                  let line = src.Code.Substring(start, m.Index - start)
                  if line.TrimStart().StartsWith "def " then
                      let depth = line.Length - line.TrimStart().Length
                      let mutable at = src.Code.IndexOf('\n', m.Index)
                      let mutable until = if at < 0 then src.Code.Length else -1
                      while until < 0 do
                          let next = match src.Code.IndexOf('\n', at + 1) with -1 -> src.Code.Length | e -> e
                          let l = src.Code.Substring(at + 1, next - at - 1)
                          if l.Trim() <> "" && l.Length - l.TrimStart().Length <= depth then until <- at
                          elif next = src.Code.Length then until <- next
                          else at <- next
                      m.Index, until ]
        | _ ->
            [ for m in Seq.truncate mostDowns (downRx.Matches src.Code) do
                  let head = headEnd src.Code m.Index
                  let opens, ends = src.Code.IndexOf('{', head), src.Code.IndexOf(';', head)
                  if opens < 0 || (ends >= 0 && ends < opens) then m.Index, (if ends < 0 then src.Code.Length else ends + 1)
                  else
                      let mutable depth, i = 1, opens + 1
                      while depth > 0 && i < src.Code.Length do
                          (if src.Code[i] = '{' then depth <- depth + 1 elif src.Code[i] = '}' then depth <- depth - 1)
                          i <- i + 1
                      m.Index, i ]

/// What the text of a file does, and what it does only when a migration is undone.
type Found =
    { Hits: Hit list
      Undoing: Hit list
      /// It has a part that undoes it and does something. None: the tool can perhaps undo it without one.
      HasUndo: bool option
      /// One rule found more places than are looked at.
      Cut: bool }

let nothing : Found = { Hits = []; Undoing = []; HasUndo = Some false; Cut = false }

let inText (path: string) (raw: string) : Found =
    if not (isCode path) then nothing
    else
        let sources = if isSql path then sqlSources raw else [ sourceOf path raw ]
        let src = sources.Head
        let cut = ref false
        // the same places in every one of them
        let line = lineOf src.Text
        let hit (src: Source) (kind: string, why: string, from: int, until: int) =
            let what = src.Text.Substring(from, max 0 (min src.Text.Length until - from))
            // a long one is only compared with itself, in this process
            let what = if what.Length <= 2_000 then oneLine what else what.Substring(0, 500) + string (what.GetHashCode())
            { Kind = kind; Why = visible why; What = what; From = line from; Until = line (max from until) }, from
        let all =
            [ for src in sources do
                  for isFile, text, place, isWritten in sqlTexts path src do for kind, why, a, b in sqlIn cut isFile isWritten text do hit src (kind, why, place a, place b)
                  for x in commandsIn cut path src do hit src x ]
            |> List.distinctBy (fun (h, at) -> h.Kind, h.Why, at) |> List.sortBy snd
        let undo = undoing path raw src
        let isUndo (at: int) = undo |> List.exists (fun (a, b) -> at >= a && at < b)
        { Hits = [ for h, at in all do if not (isUndo at) then h ]
          Undoing = [ for h, at in all do if isUndo at then h ]
          Cut = cut.Value
          HasUndo =
            if undo.IsEmpty && extOf path = ".rb" && snd (rubyDowns src.Text) then None
            else
                undo
                |> List.exists (fun (a, b) ->
                    let part = src.Text.Substring(a, b - a)
                    /// What stands after the first `sign`, beginning at `from`.
                    let after (from: int) (sign: string) = match part.IndexOf(sign, max 0 from, StringComparison.Ordinal) with -1 -> "" | i -> part.Substring(i + sign.Length)
                    match extOf path with
                    | _ when isSql path -> doesMore true part
                    | ".rb" -> doesMore false (let body = after 0 "\n" in body.Substring(0, max 0 (body.LastIndexOf "end")))
                    | ".py" -> doesMore false (after (part.IndexOf ')') ":")
                    | _ ->
                        let head = headEnd (src.Code.Substring(a, b - a)) 0
                        let body =
                            match part.IndexOf('{', head), part.IndexOf("=>", head, StringComparison.Ordinal) with
                            | -1, -1 -> after 0 "="
                            | opens, arrow when opens < 0 || (arrow >= 0 && arrow < opens) -> after head "=>"
                            | opens, _ -> part.Substring opens
                        let body = body.Trim()
                        doesMore false (if body.StartsWith '{' then body.Substring(1).TrimEnd('}') else body))
                |> Some }

let private hunkRx = Regex(@"\A@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.CultureInvariant)

/// The lines one piece of a diff adds, each with its number in the file as it is now.
let addedBy (piece: string) : (int * string) list =
    let mutable at = 0
    [ for l in piece.Split '\n' do
          let m = hunkRx.Match l
          if m.Success then at <- int m.Groups[1].Value
          elif at > 0 && l.Length > 0 then
              if l[0] = '+' then at, l.Substring 1
              if l[0] = '+' || l[0] = ' ' then at <- at + 1 ]

/// The hits the change brought: one of its lines was added (or moved to there), or the file did not have it so often before.
let brought (added: Set<int>) (before: Hit list) (now: Hit list) : Hit list =
    let left = Dictionary<string * string, int>()
    let count (h: Hit) = match left.TryGetValue((h.Kind, h.What)) with | true, n -> n | _ -> 0
    for h in before do left[(h.Kind, h.What)] <- count h + 1
    [ for h in now do
          let was = count h > 0
          if was then left[(h.Kind, h.What)] <- count h - 1
          if not was || seq { h.From .. h.Until } |> Seq.exists added.Contains then h ]

/// The file that undoes a migration of its own files: `x.up.sql` or `x.sql` and `x.down.sql`, `V2__x.sql` and `U2__x.sql`, or `down.sql` beside it.
let undoFiles (path: string) : string list =
    let folder, name = (match path.LastIndexOf '/' with -1 -> "", path | i -> path.Substring(0, i + 1), path.Substring(i + 1))
    [ if name.EndsWith(".up.sql", StringComparison.OrdinalIgnoreCase) then folder + name.Substring(0, name.Length - 7) + ".down.sql"
      elif name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) && not (name.EndsWith(".down.sql", StringComparison.OrdinalIgnoreCase)) then folder + name.Substring(0, name.Length - 4) + ".down.sql"
      if name.Length > 1 && name[0] = 'V' && Char.IsAsciiDigit name[1] then folder + "U" + name.Substring 1
      if name.Equals("migration.sql", StringComparison.OrdinalIgnoreCase) || name.Equals("up.sql", StringComparison.OrdinalIgnoreCase) then folder + "down.sql" ]

/// The migration this file undoes, by its name: one of these, when it is there.
let undoes (path: string) : string list =
    let folder, name = (match path.LastIndexOf '/' with -1 -> "", path | i -> path.Substring(0, i + 1), path.Substring(i + 1))
    if name.EndsWith(".down.sql", StringComparison.OrdinalIgnoreCase) then [ for e in [ ".up.sql"; ".sql" ] -> folder + name.Substring(0, name.Length - 9) + e ]
    elif name.Length > 1 && name[0] = 'U' && Char.IsAsciiDigit name[1] then [ folder + "V" + name.Substring 1 ]
    else []
