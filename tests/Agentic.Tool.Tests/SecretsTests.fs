module Agentic.Tool.Tests.SecretsTests

// Spec 019: secret-leak protection. Every fake secret below is assembled at run time from parts (no literal token in
// this file, so a secret scanner run over the repository finds nothing here); the values use varied characters so the
// "three or fewer distinct characters" placeholder rule does not apply to them.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

// ---------------------------------------------------------------------------
// Fake values (built at run time)
// ---------------------------------------------------------------------------

let private alpha = "aB3dE5gH7jK9mN1pQ2rS4tU6vW8yZ0cF"

/// A varied alphanumeric string of length n, starting at offset k of the alphabet.
let private varied (n: int) (k: int) = String(Array.init n (fun i -> alpha[(i * 7 + k) % alpha.Length]))

let private b64url (s: string) = Convert.ToBase64String(Encoding.UTF8.GetBytes s).TrimEnd('=').Replace('+', '-').Replace('/', '_')

let private pemHeader = "-----BEGIN RSA " + "PRIV" + "ATE KEY-----"

/// (rule id, text holding one fake secret, the fake value itself)
let private positives : (string * string * string) list =
    let gh = "gh" + "p_" + varied 36 1
    let fg = "github" + "_pat_" + varied 82 2
    let gl = "gl" + "pat-" + varied 22 3
    let aws = "AK" + "IA" + "QR7STUV2WXYZ3ABC"
    let slack = "xo" + "xb-" + "2468013579-" + varied 24 4
    let hook = "https://hooks.slack" + ".com/services/" + "T0" + varied 7 5 + "/B0" + varied 7 6 + "/" + varied 24 7
    let stripe = "sk" + "_live_" + varied 24 8
    let google = "AI" + "za" + varied 35 9
    let npm = "np" + "m_" + varied 36 10
    let azKey = varied 86 11 + "=="
    let sas = "sig=" + varied 44 12
    let jwt = b64url "{\"alg\":\"HS256\",\"typ\":\"JWT\"}" + "." + b64url "{\"sub\":\"1234567890\",\"name\":\"t\"}" + "." + varied 43 13
    let ant = "sk-" + "ant-api03-" + varied 90 14
    let oai = "sk-" + "proj-" + varied 48 15
    let pkBody = varied 64 16
    let pw = varied 20 17
    let envTok = varied 24 18
    [ "github-token", $"auth = {gh}", gh
      "github-fine-grained-pat", $"T={fg}", fg
      "gitlab-pat", $"remote token {gl} here", gl
      "aws-access-key-id", $"aws_access_key_id = {aws}", aws
      "slack-token", $"SLACK {slack}", slack
      "slack-webhook-url", $"url: {hook}", hook
      "stripe-live-key", $"stripe.api_key = '{stripe}'", stripe
      "google-api-key", $"const k = \"{google}\";", google
      "npm-token", $"//registry.npmjs.org/:_authToken={npm}", npm
      "azure-storage-account-key", $"DefaultEndpointsProtocol=https;AccountName=acct;Account" + "Key=" + azKey + ";EndpointSuffix=core.windows.net", azKey
      "azure-sas-token", $"https://acct.blob.core.windows.net/c/f?sv=2022-11-02&se=2026-01-01&sp=r&{sas}", sas
      "jwt", $"Authorization: Bearer {jwt}", jwt
      "anthropic-api-key", $"ANTHROPIC={ant}", ant
      "openai-api-key", $"key: {oai}", oai
      "private-key", pemHeader + "\n" + pkBody + "\n", pkBody
      "generic-secret", $"password = \"{pw}\"", pw
      "generic-secret", $"export API_TOKEN={envTok}", envTok ]

let private negatives : (string * string) list =
    [ "placeholder xxxx", "auth = " + "gh" + "p_" + String('x', 36)
      "changeme", "password = \"change" + "me" + "1234567890\""
      "env reference ${VAR}", "TOKEN=${GITHUB_TOKEN}"
      "env reference $(...)", "token = \"$(cat token.txt)aaaa1111\""
      "windows %VAR%", "SECRET=%MY_SECRET_VALUE%"
      "angle placeholder", "api_key: \"<your-api-key-here>\""
      "all the same character", "password=\"aaaaaaaaaaaaaaaaaaaa\""
      "two characters", "API_TOKEN=abababababababababab"
      "example word", "secret = \"example" + varied 12 3 + "\""
      "url value", "token = \"https://" + "login.example.org/a/b/c1\""
      "stripe test key", "sk" + "_test_" + varied 24 8
      "short value", "password = \"ab12\""
      "no digit", "password = \"" + "abcdefghijk" + "lmnopqrstuv" + "\""
      "plain prose", "the token is read from the environment at run time"
      "github prefix only", "see ghp_ tokens in the docs"
      "PEM header without a body", pemHeader + "\n...\n"
      "public key count", "public_key_count = 3" ]

[<Fact>]
let ``every built-in rule finds its fake secret`` () =
    for (rule, text, _) in positives do
        let hits = Secrets.scan text
        Assert.True(hits |> List.exists (fun h -> h.Rule = rule), $"rule {rule} missed: hits {hits}")

[<Fact>]
let ``the built-in rules cover the listed rule ids`` () =
    let ids = Secrets.ruleIds () |> Set.ofList
    for (rule, _, _) in positives do
        Assert.Contains(rule, ids)

[<Fact>]
let ``placeholders and ordinary text are no hit`` () =
    for (name, text) in negatives do
        let hits = Secrets.scan text
        Assert.True(hits.IsEmpty, $"false positive for {name}: {hits}")

[<Fact>]
let ``isPlaceholder recognises the placeholder shapes`` () =
    for s in [ "xxxxxxxxxxxxxxxx"; "<token>"; "changeme"; "${VAR}"; "$(cmd)"; "%VAR%"; "aaaaaaaaaaaa"; "your_token_here"; "dummyvalue123" ] do
        Assert.True(Secrets.isPlaceholder s, s)
    Assert.False(Secrets.isPlaceholder (varied 24 1))

[<Fact>]
let ``hits carry the line number`` () =
    let gh = "gh" + "p_" + varied 36 1
    let hits = Secrets.scan ("first line\nsecond\nconst t = '" + gh + "'\n")
    Assert.Equal<Secrets.Hit list>([ ({ Rule = "github-token"; Line = 3 }: Secrets.Hit) ], hits)

[<Fact>]
let ``an inline gitleaks:allow counts only when the caller honours it`` () =
    let gh = "gh" + "p_" + varied 36 1
    let text = $"t = \"{gh}\" # gitleaks:allow"
    Assert.NotEmpty(Secrets.scanWith Secrets.emptyConfig None (fun _ -> false) text)
    Assert.Empty(Secrets.scanWith Secrets.emptyConfig None (fun _ -> true) text)
    // `scan` never honours a marker
    Assert.NotEmpty(Secrets.scan text)

[<Fact>]
let ``orchestration.secrets.allow patterns and paths drop hits`` () =
    let gh = "gh" + "p_" + varied 36 1
    let manifest =
        JsonNode.Parse("{\"orchestration\":{\"secrets\":{\"allow\":{\"patterns\":[\"^" + gh.Substring(0, 8) + "\"],\"paths\":[\"fixtures/**\"]}}}}").AsObject()
    let cfg = Secrets.configOf (Some manifest)
    Assert.Empty(Secrets.scanWith cfg None (fun _ -> false) ("t=" + gh))
    let other = "gh" + "p_" + varied 36 5
    Assert.NotEmpty(Secrets.scanWith cfg None (fun _ -> false) ("t=" + other))
    Assert.Empty(Secrets.scanWith cfg (Some "fixtures/a/b.txt") (fun _ -> false) ("t=" + other))
    Assert.NotEmpty(Secrets.scanWith cfg (Some "src/b.txt") (fun _ -> false) ("t=" + other))

[<Fact>]
let ``a malformed or missing secrets section gives the empty config`` () =
    Assert.Equal(Secrets.emptyConfig, Secrets.configOf None)
    Assert.Equal(Secrets.emptyConfig, Secrets.configOf (Some(JsonNode.Parse("""{"orchestration":{"secrets":5}}""").AsObject())))
    let bad = Secrets.configOf (Some(JsonNode.Parse("""{"orchestration":{"secrets":{"allow":{"patterns":["(unclosed"]}}}}""").AsObject()))
    Assert.Empty(bad.AllowPatterns)

// ---------------------------------------------------------------------------
// Globs and protected secret files
// ---------------------------------------------------------------------------

[<Fact>]
let ``protected secret files and their readable exceptions`` () =
    let cfg = Secrets.emptyConfig
    for p in [ ".env"; "/p/app/.env.local"; "C:\\proj\\.env.production"; "certs/server.pem"; "tls.key"; "id_rsa"; "/home/u/.ssh/id_ed25519"
               ".npmrc"; "credentials.json"; "secrets.yaml"; "prod.tfvars"; "terraform.tfstate.backup"; ".kube/config"; "/home/u/.docker/config.json"
               "local.settings.json"; ".git-credentials"; "cert.pfx" ] do
        Assert.True((Secrets.protectedFileOf cfg p).IsSome, $"not protected: {p}")
    for p in [ ".env.example"; ".env.sample"; "config.template"; "id_rsa.pub"; "README.md"; "src/env.ts"; "keys.md"; "src/"; "docs/config"; "app.settings.json" ] do
        Assert.True((Secrets.protectedFileOf cfg p).IsNone, $"protected by mistake: {p}")

[<Fact>]
let ``manifest protected_files and readable_files change the set`` () =
    let cfg =
        Secrets.configOf (Some(JsonNode.Parse("""{"orchestration":{"secrets":{"protected_files":["*.secret","conf/prod/*.json"],"readable_files":["config/dev.key"]}}}""").AsObject()))
    Assert.True((Secrets.protectedFileOf cfg "a/b/db.secret").IsSome)
    Assert.True((Secrets.protectedFileOf cfg "/repo/conf/prod/app.json").IsSome)
    Assert.True((Secrets.protectedFileOf cfg "conf/dev/app.json").IsNone)
    Assert.True((Secrets.protectedFileOf cfg "config/dev.key").IsNone)
    Assert.True((Secrets.protectedFileOf cfg "config/prod.key").IsSome)

[<Fact>]
let ``globMatches: basename globs, path globs and double star`` () =
    Assert.True(Secrets.globMatches "*.pem" "/a/b/c.pem")
    Assert.True(Secrets.globMatches "*.PEM" "c.pem")
    Assert.True(Secrets.globMatches ".kube/config" "/home/u/.kube/config")
    Assert.False(Secrets.globMatches ".kube/config" "/home/u/kube/config")
    Assert.True(Secrets.globMatches "fixtures/**" "fixtures/a/b/c.txt")
    Assert.True(Secrets.globMatches "**/secrets/*.json" "x/y/secrets/a.json")
    Assert.False(Secrets.globMatches "*.pem" "c.pem.txt")

[<Fact>]
let ``Grep globs aimed at secret files are recognised`` () =
    let cfg = Secrets.emptyConfig
    for g in [ ".env*"; "*.pem"; "**/.env"; "*.key" ] do
        Assert.True(Secrets.globTargetsSecrets cfg g, g)
    for g in [ "*"; "**/*"; "*.ts"; "*.md"; "**/*.json" ] do
        Assert.False(Secrets.globTargetsSecrets cfg g, g)

// ---------------------------------------------------------------------------
// Hook decisions (pure)
// ---------------------------------------------------------------------------

let private blocked (d: Hooks.Decision) = match d with Hooks.Block _ -> true | Hooks.Allow -> false
let private message (d: Hooks.Decision) = match d with Hooks.Block m -> m | Hooks.Allow -> ""

[<Fact>]
let ``pre-bash blocks secret-printing commands and passes ordinary ones`` () =
    let cfg = Secrets.emptyConfig
    let blocks =
        [ "cat .env"; "less config/.env.local"; "head -n 3 .env"; "grep TOKEN .env"; "sort < .env"; "cat ~/.ssh/id_rsa"; "cp .env /tmp/x"
          "printenv"; "printenv GITHUB_TOKEN"; "env"; "env -0"; "set"; "export -p"; "declare -x"; "Get-ChildItem env:"
          "gh auth token"; "gh auth status --show-token"; "az account get-access-token"; "aws configure get aws_secret_access_key"
          "security find-generic-password -s svc -w"; "git credential fill"; "echo $GITHUB_TOKEN"; "echo \"${API_KEY}\""
          "gcloud auth print-access-token"; "kubectl config view --raw"; "ls && cat .env"
          "git commit --no-verify -m x"; "git commit -nm x"; "git -c core.hooksPath=/dev/null commit -m x"
          "echo x >> .gitleaksignore"; "printf 'a' | tee .gitleaks.toml" ]
    for c in blocks do
        Assert.True(blocked (Hooks.bashSecretDecision cfg c), $"not blocked: {c}")
    let passes =
        [ "git status"; "npm install"; "dotnet test"; "env FOO=1 cmd"; "env -u HOME FOO=1 make build"; "grep -r token docs"; "grep -r password src"
          "cat .env.example"; "cp .env.example .env"; "printenv PATH"; "echo hello"; "ls -la"; "cat README.md"; "cat id_rsa.pub"
          "git commit -m \"no verify needed\""; "git commit -am fix"; "git log -n 3"; "rg -n secret ."; "aws s3 ls"; "gh pr list"
          "export FOO=bar"; "set -euo pipefail"; "echo $HOME"; "cat .gitleaksignore" ]
    for c in passes do
        Assert.False(blocked (Hooks.bashSecretDecision cfg c), $"blocked by mistake: {c} -> {message (Hooks.bashSecretDecision cfg c)}")

[<Fact>]
let ``pre-bash blocks a literal secret in the command text without echoing it`` () =
    let gh = "gh" + "p_" + varied 36 1
    let d = Hooks.bashSecretDecision Secrets.emptyConfig $"curl -H 'Authorization: token {gh}' https://api.github.com"
    Assert.True(blocked d)
    Assert.Contains("github-token", message d)
    Assert.DoesNotContain(gh.Substring(0, 8), message d)

[<Fact>]
let ``pre-bash exact messages`` () =
    let cfg = Secrets.emptyConfig
    Assert.StartsWith("reins: Bash command blocked: it would print secret material into the conversation (it reads the protected secret file .env (.env)).", message (Hooks.bashSecretDecision cfg "cat .env"))
    Assert.StartsWith("reins: Bash command blocked: it skips the git pre-commit secret scan (git commit --no-verify skips the pre-commit hook).", message (Hooks.bashSecretDecision cfg "git commit --no-verify -m x"))
    Assert.Equal("reins: Bash command blocked: it writes .gitleaksignore, a gitleaks allowlist file that only the human edits.", message (Hooks.bashSecretDecision cfg "echo x >> .gitleaksignore"))

[<Fact>]
let ``pre-read blocks protected secret files for Read, Grep and Glob`` () =
    let cfg = Secrets.emptyConfig
    let d = Hooks.preReadDecision cfg (Some "Read") (Some "/p/.env") None None
    Assert.True(blocked d)
    Assert.StartsWith("reins: read of /p/.env blocked: it is a protected secret file (.env); its values must not enter the conversation.", message d)
    Assert.False(blocked (Hooks.preReadDecision cfg (Some "Read") (Some "/p/.env.example") None None))
    Assert.False(blocked (Hooks.preReadDecision cfg (Some "Read") (Some "/p/src/app.ts") None None))
    Assert.True(blocked (Hooks.preReadDecision cfg (Some "Grep") None (Some "certs/server.pem") None))
    Assert.True(blocked (Hooks.preReadDecision cfg (Some "Grep") None (Some "src") (Some ".env*")))
    Assert.False(blocked (Hooks.preReadDecision cfg (Some "Grep") None (Some "src") (Some "*.ts")))
    Assert.True(blocked (Hooks.preReadDecision cfg (Some "Glob") None (Some "/home/u/.ssh/id_rsa") None))
    Assert.False(blocked (Hooks.preReadDecision cfg (Some "Glob") None (Some "src") None))
    Assert.False(blocked (Hooks.preReadDecision cfg (Some "Edit") (Some "/p/.env") None None))
    // a manifest exception makes a file readable
    let open' = Secrets.configOf (Some(JsonNode.Parse("""{"orchestration":{"secrets":{"readable_files":["fixtures/*.pem"]}}}""").AsObject()))
    Assert.False(blocked (Hooks.preReadDecision open' (Some "Read") (Some "fixtures/test.pem") None None))

[<Fact>]
let ``pre-edit decisions: content hit, allowlist file, manifest secrets`` () =
    let hit = [ ({ Rule = "github-token"; Line = 2 }: Secrets.Hit) ]
    let d = Hooks.secretEditDecision "src/a.ts" false false hit
    Assert.StartsWith("reins: edit of src/a.ts blocked: the new text contains what looks like a secret (github-token on line 2 of the new text).", message d)
    Assert.StartsWith("reins: edit of .gitleaksignore blocked: the gitleaks allowlist files (.gitleaksignore, .gitleaks.toml) are the human's;", message (Hooks.secretEditDecision ".gitleaksignore" true false []))
    Assert.StartsWith("reins: edit of pipeline.manifest.json blocked: it changes orchestration.secrets", message (Hooks.secretEditDecision "pipeline.manifest.json" false true []))
    Assert.False(blocked (Hooks.secretEditDecision "src/a.ts" false false []))

[<Fact>]
let ``secretsSectionChanged sees only the secrets section`` () =
    let before = """{"orchestration":{"gate_words":{},"secrets":{"allow":{"patterns":[]}}}}"""
    Assert.False(Secrets.secretsSectionChanged before """{"orchestration":{"gate_words":{"approve":["ok"]},"secrets":{"allow":{"patterns":[]}}}}""")
    Assert.True(Secrets.secretsSectionChanged before """{"orchestration":{"secrets":{"allow":{"patterns":[".*"]}}}}""")
    Assert.True(Secrets.secretsSectionChanged """{"orchestration":{}}""" """{"orchestration":{"secrets":{}}}""")
    Assert.True(Secrets.secretsSectionChanged before """{ "secrets": broken""")
    Assert.Equal("a2c", Secrets.applyEdits "abc" [ "b", "2", false ])

[<Fact>]
let ``prompt-submit block JSON names the rule, never the value`` () =
    let gh = "gh" + "p_" + varied 36 1
    let hits = Secrets.scan ("my token is " + gh)
    let json = JsonNode.Parse(Hooks.promptBlockJson hits).AsObject()
    Assert.Equal("block", json["decision"].GetValue<string>())
    let reason = json["reason"].GetValue<string>()
    Assert.StartsWith("reins: your message was not sent: it contains what looks like a secret (github-token on line 1).", reason)
    Assert.DoesNotContain(gh.Substring(0, 8), Hooks.promptBlockJson hits)
    Assert.True(json["hookSpecificOutput"].["suppressOriginalPrompt"].GetValue<bool>())
    Assert.Equal("UserPromptSubmit", json["hookSpecificOutput"].["hookEventName"].GetValue<string>())

[<Fact>]
let ``gate answer words are never a secret hit`` () =
    for w in [ "approve"; "Approve."; "reject"; "yes"; "lgtm"; "так"; "схвалюю"; "20261126-x review-final approve" ] do
        Assert.Empty(Secrets.scan w)

[<Fact>]
let ``post-tool warning names the tool and rules only`` () =
    let gh = "gh" + "p_" + varied 36 1
    let w = Hooks.postToolWarningJson "Bash" (Secrets.scan gh)
    Assert.Contains("the output of Bash contains what looks like a secret (github-token)", w)
    Assert.DoesNotContain(gh.Substring(0, 8), w)

[<Fact>]
let ``no message, reason or payload carries a fake value`` () =
    for (rule, text, value) in positives do
        let hits = Secrets.scan text
        let finding: Secrets.Finding = { File = "src/a.txt"; Line = 3; EndLine = 3; Rule = rule; Commit = None }
        let texts =
            [ Secrets.describeHits hits
              message (Hooks.secretEditDecision "src/a.txt" false false hits)
              message (Hooks.bashSecretDecision Secrets.emptyConfig text)
              Hooks.promptBlockJson hits
              Hooks.postToolWarningJson "Read" hits
              String.Join("\n", Secrets.findingReasons [ finding ])
              (Secrets.findingsPayload "implement" [ finding ]).ToJsonString() ]
        let probe = value.Substring(0, min 8 value.Length)
        for t in texts do
            Assert.DoesNotContain(probe, t)

// ---------------------------------------------------------------------------
// gitleaks runner (fake) and the step done scan
// ---------------------------------------------------------------------------

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "secrets-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f (Path.GetFullPath root) finally (try Directory.Delete(root, true) with _ -> ())

let private gitIn (cwd: string) (args: string list) =
    let r = Vendored.runGit (Some cwd) ([ "-c"; "user.name=t"; "-c"; "user.email=t@example.invalid"; "-c"; "commit.gpgsign=false"; "-c"; "core.hooksPath=" ] @ args)
    if r.Exit <> 0 then failwith $"git {String.Join(' ', args)} failed: {r.Err}"
    r.Out.Trim()

/// A fake gitleaks: records each call, writes `report` to the --report-path and returns `exit`.
type private FakeGitleaks(report: string -> string, exitOf: string -> int option) =
    new(report: string -> string, exit: int option) = FakeGitleaks(report, (fun (_: string) -> exit))
    member val Calls = Collections.Generic.List<string list * string * string list>() with get
    member val Envs = Collections.Generic.List<(string * string) list>() with get
    member this.Runner : Secrets.Runner =
        fun _exe args cwd env _timeout ->
            this.Envs.Add env
            let staged =
                if Directory.Exists cwd then
                    Directory.GetFiles(cwd, "*", SearchOption.AllDirectories) |> Array.map (fun f -> Path.GetRelativePath(cwd, f).Replace('\\', '/')) |> Array.toList
                else []
            this.Calls.Add((args, cwd, staged))
            match args |> List.tryFindIndex (fun a -> a = "--report-path") with
            | Some i ->
                let path = args[i + 1]
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                File.WriteAllText(path, report cwd)
            | None -> ()
            exitOf cwd

let private findingJson (file: string) (line: int) = $"""[{{"File":"{file}","StartLine":{line},"RuleID":"github-pat","Secret":"REDACTED","Match":"REDACTED","Fingerprint":"{file}:github-pat:{line}"}}]"""

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a scan whose error text cannot be read is not done, and never clean`` () =
    // stands in for gitleaks: a program it started keeps the pipe of its errors open
    if not (OperatingSystem.IsWindows()) then
        withTemp (fun root ->
            let project = Path.Combine(root, "p")
            Directory.CreateDirectory project |> ignore
            File.WriteAllText(Path.Combine(project, "a.txt"), "one\n")
            let exe, child = Path.Combine(root, "gitleaks"), Path.Combine(root, "child")
            let scan (report: string) (exit: int) (holds: string) =
                let words = [ "#!/bin/sh"; "while [ \"$1\" != --report-path ]; do shift; done"; $"printf '%%s' '{report}' > \"$2\""; holds; $"exit {exit}" ]
                File.WriteAllText(exe, String.Join("\n", words) + "\n")
                File.SetUnixFileMode(exe, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                try Secrets.scanFiles Secrets.realRunner (Some exe) project [ "a.txt" ] (fun _ _ -> false)
                finally
                    if File.Exists child then
                        (use p = Diagnostics.Process.GetProcessById(int (File.ReadAllText child)) in p.Kill())
                        File.Delete child
            Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
                let holds = $"sleep 600 >/dev/null & echo $! > '{child}'"
                Assert.Equal(Secrets.Clean, scan "[]" 0 "")
                // findings too: those of a scan that stopped half way may all be known already
                for report, exit in [ "[]", 0; findingJson "a.txt" 1, 3 ] do
                    match scan report exit holds with
                    | Secrets.ScanFailed why -> Assert.Contains("about errors could not be read", why)
                    | other -> failwith $"expected ScanFailed, got {other}"
                match scan "[]" 0 "echo '[git] fatal: bad object' >&2" with
                | Secrets.ScanFailed why -> Assert.Contains("exited 1", why)
                | other -> failwith $"expected ScanFailed, got {other}"))

[<Fact>]
let ``scanFiles: clean, finding, missing, error`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "src")) |> ignore
        File.WriteAllText(Path.Combine(project, "src", "a.txt"), "one\ntwo\n")
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let clean = FakeGitleaks((fun _ -> "[]"), Some 0)
            Assert.Equal(Secrets.Clean, Secrets.scanFiles clean.Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false))
            let args, cwd, staged = clean.Calls[0]
            Assert.Equal<string list>([ "src/a.txt" ], staged)
            for a in [ "dir"; "--ignore-gitleaks-allow"; "--redact"; "--no-banner"; "--report-format" ] do
                Assert.Contains(a, args)
            Assert.Equal("3", args[(args |> List.findIndex (fun a -> a = "--exit-code")) + 1])
            // staging is removed after the scan
            Assert.False(Directory.Exists cwd)
            let found = FakeGitleaks((fun cwd -> findingJson (Path.Combine(cwd, "src", "a.txt").Replace('\\', '/')) 2), Some 3)
            match Secrets.scanFiles found.Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) with
            | Secrets.Findings [ f ] ->
                Assert.Equal("src/a.txt", f.File)
                Assert.Equal(2, f.Line)
                Assert.Equal("github-pat", f.Rule)
            | other -> failwith $"expected one finding, got {other}"
            Assert.Equal(Secrets.ScannerMissing, Secrets.scanFiles clean.Runner None project [ "src/a.txt" ] (fun _ _ -> false))
            let broken = FakeGitleaks((fun _ -> ""), Some 1)
            match Secrets.scanFiles broken.Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) with
            | Secrets.ScanFailed why -> Assert.Contains("exited 1", why)
            | other -> failwith $"expected ScanFailed, got {other}"
            match Secrets.scanFiles (FakeGitleaks((fun _ -> ""), Some 126)).Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) with
            | Secrets.ScanFailed why -> Assert.Contains("8.20.0", why)
            | other -> failwith $"expected ScanFailed, got {other}"
            match Secrets.scanFiles (FakeGitleaks((fun _ -> "[]"), None)).Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) with
            | Secrets.ScanFailed _ -> ()
            | other -> failwith $"expected ScanFailed, got {other}"
            // exit 3 with an empty report is not a pass
            match Secrets.scanFiles (FakeGitleaks((fun _ -> "[]"), Some 3)).Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) with
            | Secrets.ScanFailed _ -> ()
            | other -> failwith $"expected ScanFailed, got {other}"
            // the allowlist files are never staged (gitleaks reads them from the project only)
            File.WriteAllText(Path.Combine(project, ".gitleaksignore"), "x\n")
            let c2 = FakeGitleaks((fun _ -> "[]"), Some 0)
            Secrets.scanFiles c2.Runner (Some "gitleaks") project [ "src/a.txt"; ".gitleaksignore" ] (fun _ _ -> false) |> ignore
            let _, _, staged2 = c2.Calls[0]
            Assert.Equal<string list>([ "src/a.txt" ], staged2)))

[<Fact>]
let ``scanFiles drops a marker finding only when the caller honours that line`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory project |> ignore
        File.WriteAllText(Path.Combine(project, "a.txt"), "x\nkey here # gitleaks:allow\n")
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let fake = FakeGitleaks((fun cwd -> findingJson "a.txt" 2), Some 3)
            match Secrets.scanFiles fake.Runner (Some "gitleaks") project [ "a.txt" ] (fun _ _ -> false) with
            | Secrets.Findings [ _ ] -> ()
            | other -> failwith $"expected the finding to stay, got {other}"
            Assert.Equal(Secrets.Clean, Secrets.scanFiles fake.Runner (Some "gitleaks") project [ "a.txt" ] (fun _ _ -> true))))

let private newRun (now: DateTime) (key: string) : Runs.Run =
    let spec: Runs.NewRun =
        { Key = key
          Session = "s1"
          EngineRunId = None
          StepId = key
          TaskId = None
          Role = "implement"
          Agent = "developer"
          AgentLayer = "core"
          Isolation = "native-subagent"
          Host = "claude"
          RetryCap = 2
          StaleAfterMin = 30
          Tier = Escalation.Simple
          Model = None }
    fst (Runs.newRun now spec)

[<Fact>]
let ``step done scan: the step's new file is scanned, and an agent-added gitleaks:allow does not count`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "src")) |> ignore
        gitIn project [ "init"; "--quiet" ] |> ignore
        File.WriteAllText(Path.Combine(project, "src", "old.txt"), "keep\nold line # gitleaks:allow\n")
        File.WriteAllText(Path.Combine(project, "untouched.txt"), "u\n")
        gitIn project [ "add"; "." ] |> ignore
        gitIn project [ "commit"; "--quiet"; "-m"; "one" ] |> ignore
        let head = gitIn project [ "rev-parse"; "HEAD" ]
        let now = DateTime.UtcNow
        let sdir = Runs.sessionDir project "s1"
        Directory.CreateDirectory(Runs.runDir sdir "implement") |> ignore
        let run = newRun (now.AddMinutes -1.0) "implement"
        let baseline = JsonObject()
        baseline["head"] <- JsonValue.Create(head)
        baseline["status"] <- JsonArray()
        baseline["dirty"] <- JsonObject()
        run.Extra["dispatch_baseline"] <- baseline
        let run = { run with DispatchedAt = Some(Runs.utcStamp (now.AddMinutes -1.0)) }
        // the step: a new file with a marker it wrote itself, an edit next to the human's committed marker, a handoff
        File.WriteAllText(Path.Combine(project, "src", "new.txt"), "token # gitleaks:allow\n")
        File.WriteAllText(Path.Combine(project, "src", "old.txt"), "keep\nold line # gitleaks:allow\nmore\n")
        File.WriteAllText(Path.Combine(Runs.runDir sdir "implement", "handoff.json"), "{\"result\":\"done\"}")
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let report (_cwd: string) =
                "[" + String.Join(",", [ "{\"File\":\"src/new.txt\",\"StartLine\":1,\"RuleID\":\"github-pat\"}"; "{\"File\":\"src/old.txt\",\"StartLine\":2,\"RuleID\":\"github-pat\"}" ]) + "]"
            let fake = FakeGitleaks(report, Some 3)
            let outcome = Steps.secretScanWith fake.Runner (Some "gitleaks") project sdir "implement" run []
            let _, _, staged = fake.Calls[0]
            Assert.Contains("src/new.txt", staged)
            Assert.Contains("src/old.txt", staged)
            Assert.Contains("_code_agent/s1/runs/implement/handoff.json", staged)
            Assert.DoesNotContain("untouched.txt", staged)
            match outcome with
            | Secrets.Findings fs ->
                // the agent's own marker on the new file does not count; the human's committed marker does
                Assert.Equal<string list>([ "src/new.txt:1" ], fs |> List.map (fun f -> $"{f.File}:{f.Line}"))
                let reasons = Secrets.findingReasons fs
                Assert.Equal("secret_detected: src/new.txt:1 (github-pat)", reasons.Head)
            | other -> failwith $"expected findings, got {other}"
            // gitleaks missing: never a silent pass
            Assert.Equal(Secrets.ScannerMissing, Steps.secretScanWith fake.Runner None project sdir "implement" run [])
            // a clean scan
            Assert.Equal(Secrets.Clean, Steps.secretScanWith (FakeGitleaks((fun _ -> "[]"), Some 0)).Runner (Some "gitleaks") project sdir "implement" run [])
            // a gitleaks error
            match Steps.secretScanWith (FakeGitleaks((fun _ -> ""), Some 2)).Runner (Some "gitleaks") project sdir "implement" run [] with
            | Secrets.ScanFailed _ -> ()
            | other -> failwith $"expected ScanFailed, got {other}"))

[<Fact>]
let ``step done scan: a commit made by the step is scanned as history`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory project |> ignore
        gitIn project [ "init"; "--quiet" ] |> ignore
        File.WriteAllText(Path.Combine(project, "a.txt"), "a\n")
        gitIn project [ "add"; "." ] |> ignore
        gitIn project [ "commit"; "--quiet"; "-m"; "one" ] |> ignore
        let head = gitIn project [ "rev-parse"; "HEAD" ]
        File.WriteAllText(Path.Combine(project, "b.txt"), "b\n")
        gitIn project [ "add"; "." ] |> ignore
        gitIn project [ "commit"; "--quiet"; "-m"; "two" ] |> ignore
        let sdir = Runs.sessionDir project "s1"
        Directory.CreateDirectory(Runs.runDir sdir "implement") |> ignore
        let now = DateTime.UtcNow
        let run = newRun now "implement"
        let baseline = JsonObject()
        baseline["head"] <- JsonValue.Create(head)
        baseline["status"] <- JsonArray()
        run.Extra["dispatch_baseline"] <- baseline
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let fake =
                FakeGitleaks(
                    (fun cwd -> if cwd.EndsWith("git-source") then "[{\"File\":\"b.txt\",\"StartLine\":1,\"RuleID\":\"aws-access-token\",\"Commit\":\"0123456789abcdef\"}]" else "[]"),
                    (fun cwd -> if cwd.EndsWith("git-source") then Some 3 else Some 0))
            match Steps.secretScanWith fake.Runner (Some "gitleaks") project sdir "implement" run [] with
            | Secrets.Findings fs ->
                let h = fs |> List.find (fun f -> f.Commit.IsSome)
                Assert.Equal("secret_detected: b.txt:1 (aws-access-token, in commit 0123456)", Secrets.findingText h)
            | other -> failwith $"expected findings, got {other}"
            let gi = fake.Calls |> Seq.findIndex (fun (a, _, _) -> a.Head = "git")
            let args, cwd, staged = fake.Calls[gi]
            Assert.Contains($"{head}..HEAD", args)
            Assert.Contains("--ignore-gitleaks-allow", args)
            Assert.Contains("--config", args)
            // F2: the source is an empty folder (never the project, whose own .gitleaksignore gitleaks would load); the
            // repository is named by GIT_DIR
            Assert.NotEqual<string>(project, cwd)
            Assert.DoesNotContain(".gitleaksignore", staged)
            let gitDir = fake.Envs[gi] |> List.find (fun (k, _) -> k = "GIT_DIR") |> snd
            Assert.EndsWith("/p/.git", gitDir.Replace('\\', '/').TrimEnd('/'))))

[<Fact>]
let ``step done refusal texts`` () =
    Assert.StartsWith("secret_scan_unavailable: gitleaks is not on PATH", Secrets.unavailableText)
    Assert.StartsWith("secret_scan_failed: boom;", Secrets.failedText "boom")
    let many = [ for i in 1..25 -> ({ File = "f.txt"; Line = i; EndLine = i; Rule = "r"; Commit = None }: Secrets.Finding) ]
    let reasons = Secrets.findingReasons many
    Assert.Equal(22, reasons.Length)
    Assert.Equal("secret_detected: and 5 more finding(s)", reasons[20])
    Assert.StartsWith("secret_remedy:", reasons[21])
    let payload = Secrets.findingsPayload "implement" many
    Assert.Equal("implement", payload["key"].GetValue<string>())
    Assert.Equal(25, payload["findings"].AsArray().Count)

[<Fact>]
let ``parseReport reads only file, line, rule and commit`` () =
    match Secrets.parseReport """[{"File":"a\\b.txt","StartLine":4,"RuleID":"x","Secret":"S3CR","Commit":""}]""" with
    | Ok [ f ] ->
        Assert.Equal("a/b.txt", f.File)
        Assert.Equal(4, f.Line)
        Assert.Equal(None, f.Commit)
    | other -> failwith $"unexpected {other}"
    Assert.True(Result.isError (Secrets.parseReport "{}"))
    Assert.True(Result.isError (Secrets.parseReport "not json"))

// ---------------------------------------------------------------------------
// git pre-commit hook
// ---------------------------------------------------------------------------

[<Fact>]
let ``chainHook: fresh, chained, current, updated, refused`` () =
    match Secrets.chainHook None with
    | Ok(content, "installed") ->
        Assert.StartsWith("#!/bin/sh\n", content)
        Assert.Contains(Secrets.hookLine, content)
        Assert.DoesNotContain("\r", content)
    | other -> failwith $"unexpected {other}"
    let user = "#!/usr/bin/env bash\necho 'my own checks'\nexit 0\n"
    match Secrets.chainHook (Some user) with
    | Ok(content, "chained") ->
        Assert.StartsWith("#!/usr/bin/env bash\n" + Secrets.blockBegin, content)
        Assert.EndsWith("echo 'my own checks'\nexit 0\n", content)
        Assert.Equal(Ok(content, "current"), Secrets.chainHook (Some content))
        let old = content.Replace(Secrets.hookLine + " || exit 1", "old-line")
        match Secrets.chainHook (Some old) with
        | Ok(c, "updated") -> Assert.Equal(content, c)
        | other -> failwith $"unexpected {other}"
    | other -> failwith $"unexpected {other}"
    for bad in [ "#!/usr/bin/env python3\nprint(1)\n"; "#!/bin/sh\n# husky\n"; "#!/bin/sh\n" + Secrets.blockBegin + "\nno end\n"; "echo no shebang\n" ] do
        Assert.True(Result.isError (Secrets.chainHook (Some bad)), bad)

[<Fact>]
let ``installPreCommit: fresh, chained, idempotent, hooksPath WARN, not a repository`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let project = Path.Combine(root, "p")
            Directory.CreateDirectory project |> ignore
            PathSafety.withRoot project (fun () ->
                Assert.Equal<string list>([ "INFO git pre-commit hook: not a git repository, nothing installed (run reins update after git init)" ], Secrets.installPreCommit project))
            gitIn project [ "init"; "--quiet" ] |> ignore
            let hookDir = Path.Combine(project, ".git", "hooks")
            Directory.CreateDirectory hookDir |> ignore
            let hook = Path.Combine(hookDir, "pre-commit")
            if File.Exists hook then File.Delete hook
            PathSafety.withRoot project (fun () ->
                let first = Secrets.installPreCommit project
                Assert.Equal<string list>([ "OK git pre-commit hook: installed the reins secret scan (.git/hooks/pre-commit runs reins hook git-pre-commit)" ], first)
                Assert.Contains(Secrets.hookLine, File.ReadAllText hook)
                if not (OperatingSystem.IsWindows()) then
                    Assert.True(File.GetUnixFileMode(hook).HasFlag(UnixFileMode.UserExecute))
                Assert.Empty(Secrets.installPreCommit project)
                Assert.Equal("pass", fst (Secrets.preCommitStatus project))
                // a user hook is chained, never overwritten
                File.WriteAllText(hook, "#!/bin/sh\necho user-hook-ran\n")
                Assert.Equal("fail", fst (Secrets.preCommitStatus project))
                let chained = Secrets.installPreCommit project
                Assert.Equal<string list>([ "OK git pre-commit hook: added the reins secret scan block at the top of your existing .git/hooks/pre-commit (your hook is kept and runs after it)" ], chained)
                let text = File.ReadAllText hook
                Assert.Contains("echo user-hook-ran", text)
                Assert.True(text.IndexOf(Secrets.hookLine) < text.IndexOf("echo user-hook-ran"))
                Assert.Empty(Secrets.installPreCommit project)
                // core.hooksPath: nothing written, one WARN with the line to add
                gitIn project [ "config"; "core.hooksPath"; ".githooks" ] |> ignore
                match Secrets.installPreCommit project with
                | [ w ] ->
                    Assert.StartsWith("WARN git pre-commit hook not installed: core.hooksPath is set (.githooks)", w)
                    Assert.EndsWith("add this line to your pre-commit hook: reins hook git-pre-commit", w)
                | other -> failwith $"unexpected {other}"
                Assert.False(Directory.Exists(Path.Combine(project, ".githooks")))
                Assert.Equal("warn", fst (Secrets.preCommitStatus project))
                // the user added the line to their own hook: reported as covered
                Directory.CreateDirectory(Path.Combine(project, ".githooks")) |> ignore
                File.WriteAllText(Path.Combine(project, ".githooks", "pre-commit"), "#!/bin/sh\nreins hook git-pre-commit\n")
                Assert.Equal("pass", fst (Secrets.preCommitStatus project))
                gitIn project [ "config"; "--unset"; "core.hooksPath" ] |> ignore
                // husky: nothing written
                Directory.CreateDirectory(Path.Combine(project, ".husky")) |> ignore
                match Secrets.installPreCommit project with
                | [ w ] -> Assert.StartsWith("WARN git pre-commit hook not installed: husky manages the git hooks of this repository", w)
                | other -> failwith $"unexpected {other}")))

[<Fact>]
let ``git-pre-commit: blocked, clean, gitleaks missing, scan failed`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let project = Path.Combine(root, "p")
            Directory.CreateDirectory project |> ignore
            gitIn project [ "init"; "--quiet" ] |> ignore
            let found = FakeGitleaks((fun _ -> findingJson "src/a.txt" 7), Some 3)
            let code, err = Secrets.gitPreCommitWith found.Runner (Some "gitleaks") project
            Assert.Equal(1, code)
            Assert.StartsWith("reins: commit blocked: gitleaks found 1 secret(s) in the staged changes:\n  src/a.txt:7 (github-pat)", err)
            let args, _, _ = found.Calls[0]
            for a in [ "git"; "--pre-commit"; "--staged"; "--redact" ] do
                Assert.Contains(a, args)
            Assert.Equal((0, ""), Secrets.gitPreCommitWith (FakeGitleaks((fun _ -> "[]"), Some 0)).Runner (Some "gitleaks") project)
            let mcode, merr = Secrets.gitPreCommitWith found.Runner None project
            Assert.Equal(1, mcode)
            Assert.StartsWith("reins: commit blocked: gitleaks is not installed", merr)
            let fcode, ferr = Secrets.gitPreCommitWith (FakeGitleaks((fun _ -> ""), Some 1)).Runner (Some "gitleaks") project
            Assert.Equal(1, fcode)
            Assert.StartsWith("reins: commit blocked: the secret scan failed (gitleaks exited 1", ferr)))

// ---------------------------------------------------------------------------
// Install and verify
// ---------------------------------------------------------------------------

[<Fact>]
let ``the claude hooks include pre-read, and secretHooksMissing sees a missing one`` () =
    withTemp (fun root ->
        let specs = Apply.hookSpecsFor [ "claude" ] (fun () -> "Edit|Write|Bash|Read")
        Assert.Contains(specs, fun (e, m, c) -> e = "PreToolUse" && m = Some "Read|Grep|Glob" && c = "reins hook pre-read")
        Assert.Equal<string list>([ "PreToolUse Edit|Write|MultiEdit|NotebookEdit → reins hook pre-edit"; "PreToolUse Read|Grep|Glob → reins hook pre-read"; "PostToolUse → reins hook post-tool" ], Settings.secretHooksMissing root)
        PathSafety.withRoot root (fun () -> Settings.applyClaudeHooks root specs |> ignore)
        Assert.Empty(Settings.secretHooksMissing root)
        Assert.Empty(Settings.attestHooksMissing root))

let private catalogRoot () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "catalog root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "skills.yml")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

[<Fact>]
let ``the post-tool matcher covers the tools whose output can show a secret`` () =
    let m = Apply.postToolMatcher (Tools.load (catalogRoot ()) [] (Path.GetTempPath())).Tools
    for t in [ "Bash"; "Read"; "Grep"; "WebFetch"; "mcp__.*" ] do
        Assert.Contains(t, m)

[<Fact>]
let ``verify secrets findings`` () =
    let sev (fs: Verify.Finding list) = fs |> List.map (fun f -> f.Severity)
    Assert.Equal<Verify.Severity list>([ Verify.Pass; Verify.Pass ], sev (Verify.secretFindingsOf true [] ("pass", "ok")))
    Assert.Equal<Verify.Severity list>([ Verify.Fail; Verify.Warn ], sev (Verify.secretFindingsOf true [ "PreToolUse Read|Grep|Glob → reins hook pre-read" ] ("warn", "hooksPath")))
    Assert.Equal<Verify.Severity list>([ Verify.Fail ], sev (Verify.secretFindingsOf false [] ("fail", "missing")))
    Assert.Contains("secrets", Verify.implementedChecks)

[<Fact>]
let ``gitleaks is a required tool in every lane with a version floor`` () =
    let tools = (Tools.load (catalogRoot ()) [] (Path.GetTempPath())).Tools
    let g = tools |> List.find (fun t -> t.Id = "gitleaks")
    Assert.Equal("secret-scanner", g.Kind)
    Assert.Equal(">=8.20.0", defaultArg g.VersionRange "")
    Assert.Equal("8.20.0", Secrets.gitleaksMinVersion)
    // the probe runs a real scan (builtin gitleaks_scan), not only --help
    Assert.Equal(Some(Tools.Builtin "gitleaks_scan"), g.Probe)

[<Fact>]
let ``a print taken by an older build does not report an existing allowlist file as added`` () =
    let t0 = DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)
    let e (p: string) : Protected.Entry = { Path = p; Kind = "f"; Size = 1L; MTime = 1L; Hash = Some "h"; Link = None }
    let old = Protected.printOfJson (JsonNode.Parse($"""{{"taken_at":"{t0:o}","entries":[]}}""").AsObject())
    Assert.Equal(Some 1, old |> Option.map (fun p -> p.RootsV))
    let now = [ e ".gitleaksignore"; e ".agents/rules/sneaky.mdc" ]
    let journal = Protected.emptyJournal
    let v = Protected.violations "s1" old.Value now Set.empty Set.empty journal (fun _ -> "f:h")
    Assert.Equal<(string * string) list>([ ".agents/rules/sneaky.mdc", "added" ], v)
    // a print of this build does report it
    let current = { old.Value with RootsV = Protected.rootsVersion }
    let v2 = Protected.violations "s1" current now Set.empty Set.empty journal (fun _ -> "f:h")
    Assert.Contains((".gitleaksignore", "added"), v2)

[<Fact>]
let ``the gitleaks allowlist files are protected areas`` () =
    Assert.Contains(".gitleaks.toml", Protected.roots)
    Assert.Contains(".gitleaksignore", Protected.roots)
    Assert.Contains(".gitleaksignore", HandoffRules.protectedAreas)
    Assert.True(Secrets.isAllowlistFile "sub/.GITLEAKSIGNORE")

// ---------------------------------------------------------------------------
// Fix round: accepted allowlist snapshot (F2)
// ---------------------------------------------------------------------------

let private writeManifest (project: string) (secrets: string) =
    File.WriteAllText(Path.Combine(project, "pipeline.manifest.json"), "{\"orchestration\":{\"gate_words\":{}" + (if secrets = "" then "" else ",\"secrets\":" + secrets) + "}}")

[<Fact>]
let ``F2 projectKey is RunGuard's project id`` () =
    withTemp (fun root ->
        Assert.Equal(RunGuard.projectId root, Secrets.projectKey root)
        Assert.Equal(RunGuard.projectId (root + "/"), Secrets.projectKey root)
        if root.StartsWith("/private/tmp/") then Assert.Equal(RunGuard.projectId root, Secrets.projectKey (root.Substring("/private".Length))))

[<Fact>]
let ``F2 snapshot: first take, a project change is not in effect, accept puts it in effect, apply never refreshes`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory project |> ignore
        writeManifest project """{"protected_files":[],"readable_files":[],"allow":{"patterns":[],"paths":[]}}"""
        File.WriteAllText(Path.Combine(project, ".gitleaksignore"), "src/a.txt:github-pat:3\n")
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let t0 = DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc)
            // no snapshot yet: the defaults, with a note that names secrets accept
            Assert.Equal(Secrets.emptyConfig, Secrets.loadConfig (Some project))
            Assert.Contains("reins secrets accept", (Secrets.allowlistNoteOf project).Value)
            // first apply: the snapshot is taken; the template's empty lists count as nothing
            let first = Secrets.ensureSnapshot project "apply" t0
            Assert.StartsWith("OK secret allowlist: took the first snapshot", first.Head)
            let snap = (Secrets.readSnapshot project).Value
            Assert.Equal("src/a.txt:github-pat:3\n", File.ReadAllText(Path.Combine(snap.IgnoreDir, ".gitleaksignore")))
            Assert.Contains("useDefault = true", File.ReadAllText snap.ConfigToml)
            Assert.True(snap.Dir.StartsWith(Path.Combine(root, "state")))
            Assert.Equal(None, Secrets.allowlistNoteOf project)
            // the agent rewrites the manifest section and the ignore file (cp/sed/python): nothing changes in effect
            writeManifest project """{"allow":{"patterns":["."],"paths":["**"]},"readable_files":[".env"]}"""
            File.WriteAllText(Path.Combine(project, ".gitleaksignore"), "src/a.txt:github-pat:3\nsrc/b.txt:github-pat:1\n")
            Assert.Equal(Secrets.emptyConfig, Secrets.loadConfig (Some project))
            let note = (Secrets.allowlistNoteOf project).Value
            Assert.Contains(".gitleaksignore", note)
            Assert.Contains("orchestration.secrets in pipeline.manifest.json", note)
            Assert.EndsWith("not in effect until the human runs reins secrets accept in a terminal", note)
            Assert.Equal<string list>([ "secret_allowlist_changed: " + note ], Secrets.allowlistReason project)
            // apply/update again: the existing snapshot is NOT refreshed (a WARN names the difference)
            let again = Secrets.ensureSnapshot project "update" (t0.AddMinutes 5.0)
            Assert.StartsWith("WARN secret allowlist: the allowlist changed", again.Head)
            Assert.Equal("src/a.txt:github-pat:3\n", File.ReadAllText(Path.Combine(snap.IgnoreDir, ".gitleaksignore")))
            // the human accepts: now in effect, logged
            match Secrets.takeSnapshot project "secrets accept" (t0.AddMinutes 10.0) with
            | Ok lines ->
                Assert.Contains(".gitleaksignore: 2 entries, was 1 (1 added, 0 removed)", lines)
                Assert.Contains("orchestration.secrets: changed (allow.paths 0 -> 1, allow.patterns 0 -> 1, readable_files 0 -> 1)", lines)
            | Error e -> failwith e
            let cfg = Secrets.loadConfig (Some project)
            Assert.Equal<string list>([ "**" ], cfg.AllowPaths)
            Assert.Equal(None, Secrets.allowlistNoteOf project)
            let log = File.ReadAllLines(Path.Combine(snap.Dir, "accept.log"))
            Assert.Equal(2, log.Length)
            Assert.Contains("\"by\":\"secrets accept\"", log[1])
            Assert.DoesNotContain("github-pat", log[1])))

[<Fact>]
let ``F2 snapshot: a relative extend path is copied and pointed at the copy; useDefault decides the WARN`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "config")) |> ignore
        writeManifest project ""
        File.WriteAllText(Path.Combine(project, "config", "base.toml"), "[extend]\nuseDefault = true\n")
        File.WriteAllText(Path.Combine(project, ".gitleaks.toml"), "title = \"p\"\n[extend]\npath = \"config/base.toml\"\n[allowlist]\npaths = ['''^docs/''']\n")
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let state = Secrets.currentAllowlist project
            Assert.True(Secrets.usesDefaultRules state)
            Assert.Empty(Secrets.allowlistWarnings state)
            Secrets.takeSnapshot project "apply" DateTime.UtcNow |> ignore
            let snap = (Secrets.readSnapshot project).Value
            let copy = Path.Combine(snap.Dir, "extend-1.toml")
            Assert.True(File.Exists copy)
            let cfgText = File.ReadAllText snap.ConfigToml
            Assert.Equal(Some copy, fst (Secrets.extendOf cfgText))
            Assert.Contains("^docs/", cfgText)
            // the extended file changes: not in effect until accepted
            File.WriteAllText(Path.Combine(project, "config", "base.toml"), "[extend]\nuseDefault = true\n[allowlist]\npaths = ['''.*''']\n")
            Assert.Contains("the config .gitleaks.toml extends", (Secrets.allowlistNoteOf project).Value)
            // a config without useDefault (and no extend) replaces the default rules: WARN in plain words
            File.WriteAllText(Path.Combine(project, ".gitleaks.toml"), "[allowlist]\npaths = ['''^docs/''']\n")
            let s2 = Secrets.currentAllowlist project
            Assert.False(Secrets.usesDefaultRules s2)
            match Secrets.allowlistWarnings s2 with
            | [ w ] -> Assert.StartsWith("WARN .gitleaks.toml does not extend the default rules ([extend] useDefault = true is missing)", w)
            | other -> failwith $"unexpected {other}"))

[<Fact>]
let ``F2 scans use the snapshot config and ignore folder, never the project's files`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "src")) |> ignore
        writeManifest project ""
        File.WriteAllText(Path.Combine(project, "src", "a.txt"), "one\n")
        File.WriteAllText(Path.Combine(project, ".gitleaksignore"), "src/a.txt:github-pat:1\n")
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            // no snapshot: a default config and an empty ignore folder under the scan's own folder
            let c0 = FakeGitleaks((fun _ -> "[]"), Some 0)
            Secrets.scanFiles c0.Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) |> ignore
            let a0, _, _ = c0.Calls[0]
            let ip0 = a0[(a0 |> List.findIndex (fun a -> a = "--gitleaks-ignore-path")) + 1]
            Assert.NotEqual<string>(project, ip0)
            Assert.False(ip0.StartsWith(project))
            Assert.False(a0[(a0 |> List.findIndex (fun a -> a = "--config")) + 1].StartsWith(project))
            Secrets.takeSnapshot project "apply" DateTime.UtcNow |> ignore
            let snap = (Secrets.readSnapshot project).Value
            let c1 = FakeGitleaks((fun _ -> "[]"), Some 0)
            Secrets.scanFiles c1.Runner (Some "gitleaks") project [ "src/a.txt" ] (fun _ _ -> false) |> ignore
            let a1, _, _ = c1.Calls[0]
            Assert.Equal(snap.IgnoreDir, a1[(a1 |> List.findIndex (fun a -> a = "--gitleaks-ignore-path")) + 1])
            Assert.Equal(snap.ConfigToml, a1[(a1 |> List.findIndex (fun a -> a = "--config")) + 1])))

// ---------------------------------------------------------------------------
// Fix round: generic rule (F3), new hits only (F4), Firebase (F5)
// ---------------------------------------------------------------------------

[<Fact>]
let ``F3 generic rule: identifiers, placeholders and cursors pass; random values and the new shapes are hits`` () =
    let r20 = varied 20 21
    let r24 = varied 24 22
    let passes =
        [ "static const String accessTokenKey = 'auth_access_token_v1';"
          "public const string RefreshTokenCookieName = \"X-Refresh-Token-v2\";"
          "existingSecret: \"postgres-credentials-v2\""
          "{tokenKey:\"app_token_storage_v2\"}"
          "\"token_invalid\": \"ERR_TOKEN_INVALID_401\""
          "NEXTAUTH_SECRET=generate-with-openssl-rand-base64-32"
          "    - secretName: api-tls-cert-2026"
          "\"continuationToken\": \"" + b64url "{\"offset\":200,\"limit\":50,\"sort\":\"name\"}" + "\""
          "nextPageToken: " + varied 24 3
          "token = os.environ[\"API_TOKEN\"]"
          "api_key = settings.OPENAI_API_KEY_FROM_VAULT"
          "password: ${DB_PASSWORD}"
          "\"password\": \"$(cat /run/secrets/db)\""
          "db_password = \"****************\""
          "token = \"$HOME/.config/app/token-store\"" ]
    for t in passes do
        Assert.True((Secrets.scan t).IsEmpty, $"false positive: {t}")
    let hits =
        [ "quoted", $"db_password = \"{r20}\""
          "quoted with $ and a letter", "db_password = \"" + r20.Substring(0, 10) + "$Qk" + r20.Substring(10) + "\""
          "quoted with one *", "db_password = \"" + r20.Substring(0, 10) + "*" + r20.Substring(10) + "\""
          "INI", "aws_secret_access_key = " + varied 40 23
          "YAML unquoted", "  password: " + r20
          "connection string", "\"Default\": \"Server=db;Database=app;User Id=sa;Password=" + varied 14 24 + ";\""
          "Bash inline assignment", "SERVICE_API_KEY=" + r24 + " dotnet run"
          "docker -e", "docker run -e SERVICE_API_KEY=" + r24 + " fixture/api"
          "export", "export SERVICE_API_KEY=" + r24
          "URL query", "curl https://api.example.test/v1?access_token=" + r24 ]
    for (name, t) in hits do
        Assert.True((Secrets.scan t) |> List.exists (fun h -> h.Rule = "generic-secret"), $"missed ({name})")

[<Fact>]
let ``F3 identifier and judged-value helpers`` () =
    for s in [ "auth_access_token_v1"; "X-Refresh-Token-v2"; "postgres-credentials-v2"; "ERR_TOKEN_INVALID_401"; "generate-with-openssl-rand-base64-32"; "api-tls-cert-2026" ] do
        Assert.True(Secrets.isIdentifierLike s, s)
    for s in [ varied 20 1; "Xk9-mP2-qR7"; "kq7z-x9pd-mm2r"; "aB3dE5gH7jK9mN1p" ] do
        Assert.False(Secrets.isIdentifierLike s, s)
    Assert.Equal("prefix-/x", Secrets.genericJudged "prefix-$HOME/x")
    Assert.Equal("Tr0ub4dor$Horse9", Secrets.genericJudged "Tr0ub4dor$Horse9")

[<Fact>]
let ``F4 pre-edit counts only new hits`` () =
    let jwt = b64url "{\"alg\":\"HS256\",\"typ\":\"JWT\"}" + "." + b64url "{\"sub\":\"1234567890\",\"name\":\"t\"}" + "." + varied 43 13
    let existing = $"class T {{\n  const string Sample = \"{jwt}\";\n  void A() {{ }}\n}}\n"
    let edited = existing.Replace("void A() { }", "void A() { Parse(Sample); }")
    Assert.NotEmpty(Secrets.scanWith Secrets.emptyConfig (Some "tests/T.cs") (fun _ -> false) edited)
    Assert.Empty(Secrets.scanNew Secrets.emptyConfig (Some "tests/T.cs") (fun _ -> false) existing edited)
    // the Edit's old_string holds it: not new either
    Assert.Empty(Secrets.scanNew Secrets.emptyConfig (Some "tests/T.cs") (fun _ -> false) ("x\n" + jwt) ("y = \"" + jwt + "\""))
    // a NEW token next to the old one is still a hit
    let gh = "gh" + "p_" + varied 36 1
    let withNew = edited + $"const string Other = \"{gh}\";\n"
    Assert.Equal<string list>([ "github-token" ], Secrets.scanNew Secrets.emptyConfig (Some "tests/T.cs") (fun _ -> false) existing withNew |> List.map (fun h -> h.Rule))

[<Fact>]
let ``F5 Firebase client keys pass in the three file names only, unless strict_firebase`` () =
    let key = "AI" + "za" + varied 35 9
    let dart = $"  static const FirebaseOptions android = FirebaseOptions(\n    apiKey: '{key}',\n  );\n"
    let json = "{\"client\":[{\"api_key\":[{\"current_key\":\"" + key + "\"}]}]}"
    let plist = $"<key>API_KEY</key>\n<string>{key}</string>\n"
    let cfg = Secrets.emptyConfig
    Assert.Empty(Secrets.scanWith cfg (Some "lib/firebase_options.dart") (fun _ -> false) dart)
    Assert.Empty(Secrets.scanWith cfg (Some "android/app/google-services.json") (fun _ -> false) json)
    Assert.Empty(Secrets.scanWith cfg (Some "ios/Runner/GoogleService-Info.plist") (fun _ -> false) plist)
    // anywhere else (a web firebase config, a minified bundle, a prompt) it is still a hit
    Assert.NotEmpty(Secrets.scanWith cfg (Some "web/src/firebaseConfig.ts") (fun _ -> false) dart)
    Assert.NotEmpty(Secrets.scanWith cfg None (fun _ -> false) dart)
    // strict_firebase: true turns the exception off
    let strict = Secrets.configOf (Some(JsonNode.Parse("""{"orchestration":{"secrets":{"strict_firebase":true}}}""").AsObject()))
    Assert.True(strict.StrictFirebase)
    Assert.NotEmpty(Secrets.scanWith strict (Some "lib/firebase_options.dart") (fun _ -> false) dart)
    // gitleaks side: the gcp-api-key finding in those files is dropped; another rule or file stays
    let f (file: string) (rule: string) : Secrets.Finding = { File = file; Line = 2; EndLine = 2; Rule = rule; Commit = None }
    let fs = [ f "lib/firebase_options.dart" "gcp-api-key"; f "android/app/google-services.json" "gcp-api-key"; f "web/firebase.js" "gcp-api-key"; f "lib/firebase_options.dart" "github-pat" ]
    Assert.Equal<string list>([ "web/firebase.js"; "lib/firebase_options.dart" ], Secrets.dropFirebase cfg fs |> List.map (fun x -> x.File))
    Assert.Equal(4, (Secrets.dropFirebase strict fs).Length)
    Assert.Equal("gcp-api-key", Secrets.gitleaksGoogleRule)

[<Fact>]
let ``tool lock files: a hash line finding is dropped, any other line stays`` () =
    withTemp (fun root ->
        Directory.CreateDirectory(Path.Combine(root, ".agents")) |> ignore
        let hash = String.Join("", [ for i in 0..63 -> "0123456789abcdef"[(i * 7) % 16] ])
        File.WriteAllText(Path.Combine(root, ".agents", "placement.lock.json"), "{\n  \"files\": {\n    \"scaffold-openapi.ps1\": \"" + hash + "\",\n    \"x\": \"" + varied 30 2 + "\"\n  }\n}\n")
        let f (line: int) : Secrets.Finding = { File = ".agents/placement.lock.json"; Line = line; EndLine = line; Rule = "generic-api-key"; Commit = None }
        Assert.Equal<int list>([ 4 ], Secrets.dropToolHashes root [ f 3; f 4 ] |> List.map (fun x -> x.Line))
        let other: Secrets.Finding = { File = "src/placement.lock.json"; Line = 3; EndLine = 3; Rule = "generic-api-key"; Commit = None }
        Assert.Equal(1, (Secrets.dropToolHashes root [ other ]).Length))

[<Fact>]
let ``F2 the remedy names the 3-part fingerprint and secrets accept`` () =
    let fs = [ ({ File = "src/a.py"; Line = 3; EndLine = 3; Rule = "github-pat"; Commit = None }: Secrets.Finding); { File = "b.txt"; Line = 1; EndLine = 1; Rule = "aws-access-token"; Commit = Some "0123456789" } ]
    let remedy = Secrets.findingReasons fs |> List.last
    Assert.Contains("src/a.py:github-pat:3", remedy)
    Assert.Contains("b.txt:aws-access-token:1", remedy)
    Assert.Contains("then run reins secrets accept in a terminal", remedy)

// ---------------------------------------------------------------------------
// Fix round: protected-file reads (F6) and the Bash list (F7)
// ---------------------------------------------------------------------------

[<Fact>]
let ``F6 protected reads: certificates by content, settings files when tracked and clean`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "certs")) |> ignore
        Directory.CreateDirectory(Path.Combine(project, "web")) |> ignore
        gitIn project [ "init"; "--quiet" ] |> ignore
        let body = String.Join("\n", [ for i in 0..3 -> varied 64 i ])
        File.WriteAllText(Path.Combine(project, "certs", "ca-bundle.pem"), "-----BEGIN CERTIFICATE-----\n" + body + "\n-----END CERTIFICATE-----\n")
        File.WriteAllText(Path.Combine(project, "certs", "server.pem"), pemHeader + "\n" + body + "\n")
        File.WriteAllText(Path.Combine(project, "certs", "master.key"), varied 32 4 + "\n")
        File.WriteAllText(Path.Combine(project, "web", ".env.development"), "VITE_API_URL=https://api.dev.example.test\n")
        File.WriteAllText(Path.Combine(project, "web", ".env.staging"), "API_TOKEN=" + varied 24 5 + "\n")
        File.WriteAllText(Path.Combine(project, ".npmrc"), "registry=https://registry.npmjs.org/\n")
        File.WriteAllText(Path.Combine(project, ".env"), "X=1\n")
        File.WriteAllText(Path.Combine(project, ".envrc"), "use flake\n")
        gitIn project [ "add"; "certs/ca-bundle.pem"; "web/.env.development"; "web/.env.staging"; ".npmrc" ] |> ignore
        let cfg = Secrets.emptyConfig
        let read (p: string) = Secrets.protectedReadOf cfg (Some project) (Some project) p
        Assert.Equal(None, read "certs/ca-bundle.pem")
        Assert.Equal(Some "*.pem", read "certs/server.pem")
        Assert.Equal(Some "*.key", read "certs/master.key")
        Assert.Equal(None, read "web/.env.development")
        Assert.Equal(None, read (Path.Combine(project, ".npmrc")))
        // tracked, but the patterns find a secret in it
        Assert.Equal(Some ".env.*", read "web/.env.staging")
        // not tracked (an ignored or new .env): blocked; .envrc is protected
        Assert.Equal(Some ".env", read ".env")
        Assert.Equal(Some ".envrc", read ".envrc")
        // missing, outside the project, ~/…: blocked by name, never opened
        Assert.Equal(Some "*.pem", read "certs/missing.pem")
        Assert.Equal(Some ".npmrc", read "~/.npmrc")
        Assert.Equal(Some ".npmrc", Secrets.protectedReadOf cfg (Some project) (Some project) (Path.Combine(root, ".npmrc")))
        Assert.Equal(Some "*.pem", Secrets.protectedReadOf cfg None None "certs/ca-bundle.pem")
        // the same rule in the Bash reading list
        let bash (c: string) = Hooks.bashSecretDecisionWith cfg (Secrets.protectedReadOf cfg (Some project) (Some project)) c
        Assert.False(blocked (bash "cat certs/ca-bundle.pem"))
        Assert.False(blocked (bash "cat web/.env.development"))
        Assert.True(blocked (bash "cat .env"))
        Assert.True(blocked (bash "cat certs/server.pem")))

/// A symbolic link (false where the platform refuses one, such as Windows without the symlink privilege).
let private trySymlink (link: string) (target: string) : bool =
    try
        File.CreateSymbolicLink(link, target) |> ignore
        true
    with _ -> false

[<Fact>]
let ``protected reads follow links: the given name, every hop and the resolved target decide`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "certs")) |> ignore
        Directory.CreateDirectory(Path.Combine(project, "web")) |> ignore
        gitIn project [ "init"; "--quiet" ] |> ignore
        File.WriteAllText(Path.Combine(project, ".env"), "API_URL=https://api.example.test\n")
        File.WriteAllText(Path.Combine(project, "README.md"), "# readme\n")
        File.WriteAllText(Path.Combine(project, "web", ".env.development"), "VITE_API_URL=https://api.dev.example.test\n")
        File.WriteAllText(Path.Combine(project, "certs", "server.pem"), pemHeader + "\n" + varied 64 1 + "\n")
        File.WriteAllText(Path.Combine(root, "outside.txt"), "o\n")
        gitIn project [ "add"; "README.md"; "web/.env.development" ] |> ignore
        let mk (name: string) (target: string) = trySymlink (Path.Combine(project, name)) target
        if mk "settings.txt" ".env" then
            mk "hop1.txt" "settings.txt" |> ignore
            mk "hop2.txt" "hop1.txt" |> ignore
            mk "notes.txt" "README.md" |> ignore
            mk "dev.txt" "web/.env.development" |> ignore
            mk "cert.txt" "certs/server.pem" |> ignore
            mk "loop-a.txt" "loop-b.txt" |> ignore
            mk "loop-b.txt" "loop-a.txt" |> ignore
            mk "dangling.txt" "missing.txt" |> ignore
            mk "out.txt" (Path.Combine(root, "outside.txt")) |> ignore
            mk "via.txt" ".env.link" |> ignore
            mk ".env.link" (Path.Combine(root, "outside.txt")) |> ignore
            mk ".env.readme" "README.md" |> ignore
            let cfg = Secrets.emptyConfig
            let read (p: string) = Secrets.protectedReadOf cfg (Some project) (Some project) p
            // an ordinary name pointing at an untracked .env, directly or through two hops: blocked by the target's rule
            Assert.Equal(Some ".env", read "settings.txt")
            Assert.Equal(Some ".env", read (Path.Combine(project, "settings.txt")))
            Assert.Equal(Some ".env", read "hop2.txt")
            // ordinary links to ordinary files, also dangling, looping and outside ones: readable
            Assert.Equal(None, read "notes.txt")
            Assert.Equal(None, read "dangling.txt")
            Assert.Equal(None, read "loop-a.txt")
            Assert.Equal(None, read "out.txt")
            // the exceptions are judged on the resolved target: tracked clean settings file readable, private key blocked
            Assert.Equal(None, read "dev.txt")
            Assert.Equal(Some "*.pem", read "cert.txt")
            // a protected name leading outside the project: blocked; a protected hop in the middle of the chain counts
            Assert.Equal(Some ".env.*", read ".env.link")
            Assert.Equal(Some ".env.*", read "via.txt")
            // a protected name whose target is a tracked clean file inside the project: the exception judges the target
            Assert.Equal(None, read ".env.readme")
            // the Bash reading list uses the same check
            let bash (c: string) = Hooks.bashSecretDecisionWith cfg (Secrets.protectedReadOf cfg (Some project) (Some project)) c
            Assert.True(blocked (bash "cat settings.txt"))
            Assert.False(blocked (bash "cat notes.txt"))
            let pre (f: string) = Hooks.preReadDecisionWith cfg (Secrets.protectedReadOf cfg (Some project) (Some project)) (Some "Read") (Some f) None None
            Assert.True(blocked (pre (Path.Combine(project, "settings.txt"))))
            Assert.False(blocked (pre (Path.Combine(project, "notes.txt")))))

[<Fact>]
let ``step done counts a finding only when its line is new relative to the baseline`` () =
    let baseline =
        Map.ofList [ "src/t.cs", Secrets.baselineKeys "a\n  token-line-1\nb\n"; "src/k.pem", Secrets.baselineKeys "BEGIN\nbody-1\nEND\n" ]
    let work =
        Map.ofList [ "src/t.cs", [| "inserted"; "a"; "token-line-1"; "token-line-2"; "token-line-1x" |]; "src/k.pem", [| "BEGIN"; "body-2"; "END" |]
                     "src/new.cs", [| "token-line-1" |]; "_code_agent/s1/runs/x/handoff.json", [| "token-line-1" |] ]
    let lineOf (f: string) (n: int) = work |> Map.tryFind f |> Option.bind (fun l -> if n >= 1 && n <= l.Length then Some l[n - 1] else None)
    let baselineOf (f: string) = Map.tryFind f baseline
    let session (f: string) = f.StartsWith("_code_agent/")
    let fd (file: string) (line: int) (endLine: int) : Secrets.Finding = { File = file; Line = line; EndLine = endLine; Rule = "r"; Commit = None }
    let isNew = Secrets.isNewFinding session baselineOf lineOf
    // a pre-existing line moved down (indentation ignored): not new
    Assert.False(isNew (fd "src/t.cs" 3 3))
    // a second token on a new line, a changed value on the same line: new
    Assert.True(isNew (fd "src/t.cs" 4 4))
    Assert.True(isNew (fd "src/t.cs" 5 5))
    // a file absent at the baseline; the step's session files: always new
    Assert.True(isNew (fd "src/new.cs" 1 1))
    Assert.True(isNew (fd "_code_agent/s1/runs/x/handoff.json" 1 1))
    // a multi-line finding is old only when every line of it is old (a replaced key body is new)
    Assert.True(isNew (fd "src/k.pem" 1 3))
    Assert.False(isNew (fd "src/k.pem" 1 1))
    // an unreadable line, a bad line number, a history finding: new
    Assert.True(isNew (fd "src/t.cs" 9 9))
    Assert.True(isNew (fd "src/t.cs" 0 0))
    Assert.True(isNew { fd "src/t.cs" 3 3 with Commit = Some "abc" })
    match Secrets.newOnly session baselineOf lineOf (Secrets.Findings [ fd "src/t.cs" 3 3; fd "src/t.cs" 4 4 ]) with
    | Secrets.Findings [ f ] -> Assert.Equal(4, f.Line)
    | other -> failwith $"expected one new finding, got {other}"
    Assert.Equal(Secrets.Clean, Secrets.newOnly session baselineOf lineOf (Secrets.Findings [ fd "src/t.cs" 3 3 ]))
    Assert.Equal(Secrets.ScannerMissing, Secrets.newOnly session baselineOf lineOf Secrets.ScannerMissing)

[<Fact>]
let ``step done scan: an edit next to a committed finding is accepted, a new line or a new file is refused`` () =
    withTemp (fun root ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory(Path.Combine(project, "tests")) |> ignore
        gitIn project [ "init"; "--quiet" ] |> ignore
        File.WriteAllText(Path.Combine(project, "tests", "t.cs"), "class T {\n  var sample = \"committed-sample\";\n  int x = 1;\n}\n")
        gitIn project [ "add"; "." ] |> ignore
        gitIn project [ "commit"; "--quiet"; "-m"; "one" ] |> ignore
        let head = gitIn project [ "rev-parse"; "HEAD" ]
        let now = DateTime.UtcNow
        let sdir = Runs.sessionDir project "s1"
        Directory.CreateDirectory(Runs.runDir sdir "implement") |> ignore
        let run = newRun (now.AddMinutes -1.0) "implement"
        let baseline = JsonObject()
        baseline["head"] <- JsonValue.Create(head)
        baseline["status"] <- JsonArray()
        baseline["dirty"] <- JsonObject()
        run.Extra["dispatch_baseline"] <- baseline
        let run = { run with DispatchedAt = Some(Runs.utcStamp (now.AddMinutes -1.0)) }
        let findings (rows: (string * int) list) (_cwd: string) =
            "[" + String.Join(",", rows |> List.map (fun (f, l) -> $"{{\"File\":\"{f}\",\"StartLine\":{l},\"EndLine\":{l},\"RuleID\":\"jwt\"}}")) + "]"
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let scan (rows: (string * int) list) =
                Steps.secretScanWith (FakeGitleaks(findings rows, Some 3)).Runner (Some "gitleaks") project sdir "implement" run []
            // the step edits the adjacent line and inserts lines above: the committed line (now line 4) is not new
            File.WriteAllText(Path.Combine(project, "tests", "t.cs"), "// a\n// b\nclass T {\n  var sample = \"committed-sample\";\n  int x = 2;\n}\n")
            Assert.Equal(Secrets.Clean, scan [ "tests/t.cs", 4 ])
            // the step adds a second value: only the new line is named
            File.WriteAllText(Path.Combine(project, "tests", "t.cs"), "class T {\n  var sample = \"committed-sample\";\n  var other = \"added-sample\";\n}\n")
            match scan [ "tests/t.cs", 2; "tests/t.cs", 3 ] with
            | Secrets.Findings fs -> Assert.Equal<string list>([ "tests/t.cs:3" ], fs |> List.map (fun f -> $"{f.File}:{f.Line}"))
            | other -> failwith $"expected findings, got {other}"
            // a new file, and the handoff: counted
            File.WriteAllText(Path.Combine(project, "tests", "n.cs"), "var sample = \"committed-sample\";\n")
            File.WriteAllText(Path.Combine(Runs.runDir sdir "implement", "handoff.json"), "{\"note\":\"committed-sample\"}")
            match scan [ "tests/n.cs", 1; "_code_agent/s1/runs/implement/handoff.json", 1 ] with
            | Secrets.Findings fs -> Assert.Equal(2, fs.Length)
            | other -> failwith $"expected findings, got {other}"))

[<Fact>]
let ``F7 Bash list: corrected passes and new blocks`` () =
    let cfg = Secrets.emptyConfig
    let blocks =
        [ "$env:GITHUB_TOKEN"; "$GITHUB_TOKEN"; "cat<.env"; "cat .envrc"; "dotnet user-secrets list"; "kubectl get secret db -o yaml"
          "kubectl get secrets/db -ojsonpath='{.data.password}'"; "az keyvault secret show --vault-name kv --name db-password"
          "aws secretsmanager get-secret-value --secret-id db"; "git show HEAD:.env"; "git show main:config/.env.production"; "git diff .env"
          "git log -p -- .env"; "docker compose config"; "docker-compose config"; "aws ssm get-parameter --name x --with-decryption"
          "cp /tmp/x .gitleaksignore"; "mv /tmp/x .gitleaksignore"; "sed -i 's/a/b/' .gitleaksignore"; "cp a sub/.gitleaks.toml"
          "echo x>.gitleaksignore"; "reins secrets accept"; "/usr/local/bin/reins secrets accept --target ."
          "dotnet src/Agentic.Tool/bin/Agentic.Tool.dll secrets accept"; "dotnet run --project src/Agentic.Tool -- secrets accept"
          "git commit -n -m x"; "git commit -anm x"; "printenv DB_PASSWORD" ]
    for c in blocks do
        Assert.True(blocked (Hooks.bashSecretDecision cfg c), $"not blocked: {c}")
    let passes =
        [ "echo $TOKENIZERS_PARALLELISM"; "echo \"token file: $GITHUB_TOKEN_FILE\""; "echo $GOOGLE_APPLICATION_CREDENTIALS_PATH"; "echo $API_URL"
          "echo $SECRET_NAME"; "git commit -uno -m x"; "git commit -m n"; "git commit -mn"; "echo 'use $TOKEN at runtime' > docs/note.md"
          "echo use \\$TOKEN at runtime"; "kubectl get secrets"; "kubectl describe secret db"; "git show HEAD:src/app.ts"; "git diff src/app.ts"
          "git log -p src/app.ts"; "docker compose up -d"; "cp .gitleaksignore /tmp/backup"; "reins secrets"; "echo $PWD"; "echo $PATH" ]
    for c in passes do
        Assert.False(blocked (Hooks.bashSecretDecision cfg c), $"blocked by mistake: {c} -> {message (Hooks.bashSecretDecision cfg c)}")
    for n in [ "GITHUB_TOKEN"; "DB_PASSWORD"; "API_KEY"; "apiKey"; "AWS_SECRET_ACCESS_KEY"; "NPM_TOKEN"; "GH_PAT" ] do
        Assert.True(Secrets.isSecretVarName n, n)
    for n in [ "TOKENIZERS_PARALLELISM"; "GITHUB_TOKEN_FILE"; "TOKEN_PATH"; "AUTH_URL"; "SECRET_NAME"; "TOKEN_HEADER"; "PATH"; "PWD" ] do
        Assert.False(Secrets.isSecretVarName n, n)
    Assert.StartsWith("reins: Bash command blocked: reins secrets accept is a human-only command", message (Hooks.bashSecretDecision cfg "reins secrets accept"))
    Assert.Contains("the human runs it in a terminal", message (Hooks.bashSecretDecision cfg "reins secrets accept"))
