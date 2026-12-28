module Agentic.Tool.Tests.ToolsCacheTests

// The probe-result cache of `tools check` (per-user state, `Tools.withProbeCache`): a hit, TTL expiry, a key change when
// the executable changes, a failed check never cached, the `--no-cache` bypass, and an executable that is not installed.

open System
open System.IO
open Xunit
open Agentic.Tool

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-probe-cache-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(root) |> ignore
    try
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () -> f root)
    finally
        try Directory.Delete(root, true) with _ -> ()

let private req (exe: string) : Tools.ToolReq =
    { Id = "probe-me"; Kind = "host-cli"; Layer = None; DefaultNeed = Tools.Optional; Rules = []; AppliesIf = None
      Platforms = [ "windows-x64"; "linux-x64"; "macos-arm64" ]
      Version = Some([ exe; "--version" ], @"(\d+\.\d+\.\d+)"); VersionRange = None
      Probe = Some(Tools.Argv([ exe; "--version" ], 0)); ProbeByHost = []; Fix = []; Source = "test" }

let private outcome (status: Tools.Status) (version: string option) : Tools.ToolResult =
    { Id = "probe-me"; Need = Tools.Optional; Status = status; Version = version
      ProbeText = Some(if status = Tools.Ok then "ok" else "failed"); Fix = None; Platforms = []; Detail = None }

let private fromCache (version: string option) (probeText: string) : Tools.ToolResult =
    { outcome Tools.Ok version with ProbeText = Some $"{probeText} (cached)" }

let private t0 = DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc)

let private keyFor (root: string) (stamp: string) =
    let t = req "probe-me"
    Tools.probeCacheKey root (Tools.currentOs ()) t t.Probe.Value [ stamp ]

let private cacheFiles () =
    let dir = Tools.probeCacheDir ()
    if Directory.Exists dir then Directory.GetFiles(dir, "*.json") |> Array.length else 0

[<Fact>]
let ``a passing check is stored and served from the cache while fresh`` () =
    withTemp (fun root ->
        let key = keyFor root "/bin/probe-me|10|1"
        let mutable calls = 0
        let check () = calls <- calls + 1; outcome Tools.Ok (Some "1.2.3")
        let first = Tools.withProbeCache Tools.UseCache key (fun () -> t0) fromCache check
        Assert.Equal(1, calls)
        Assert.Equal(Some "ok", first.ProbeText)
        let second = Tools.withProbeCache Tools.UseCache key (fun () -> t0.AddMinutes 5.0) fromCache check
        Assert.Equal(1, calls)
        Assert.Equal(Tools.Ok, second.Status)
        Assert.Equal(Some "1.2.3", second.Version)
        Assert.Equal(Some "ok (cached)", second.ProbeText))

[<Fact>]
let ``an entry expires after the TTL and is never served when dated in the future`` () =
    withTemp (fun root ->
        let key = keyFor root "/bin/probe-me|10|1"
        Tools.cacheStore key t0 (Some "1.2.3") "ok"
        Assert.True((Tools.cacheLookup key (t0 + Tools.probeCacheTtl - TimeSpan.FromSeconds 1.0)).IsSome)
        Assert.True((Tools.cacheLookup key (t0 + Tools.probeCacheTtl + TimeSpan.FromSeconds 1.0)).IsNone)
        Assert.True((Tools.cacheLookup key (t0.AddMinutes -1.0)).IsNone)
        // An expired entry means a real check again.
        let mutable calls = 0
        let check () = calls <- calls + 1; outcome Tools.Ok (Some "1.2.3")
        Tools.withProbeCache Tools.UseCache key (fun () -> t0.AddMinutes 11.0) fromCache check |> ignore
        Assert.Equal(1, calls))

[<Fact>]
let ``the key changes when the executable file changes (size or last write time) and with the project folder`` () =
    withTemp (fun root ->
        let exe = Path.Combine(root, "probe-me.bin")
        File.WriteAllText(exe, "v1")
        File.SetLastWriteTimeUtc(exe, t0)
        let s1 = (Tools.exeStamp exe).Value
        File.SetLastWriteTimeUtc(exe, t0.AddHours 1.0)
        let s2 = (Tools.exeStamp exe).Value
        File.AppendAllText(exe, "x")
        File.SetLastWriteTimeUtc(exe, t0.AddHours 1.0)
        let s3 = (Tools.exeStamp exe).Value
        Assert.NotEqual<string>(s1, s2)
        Assert.NotEqual<string>(s2, s3)
        Assert.True((Tools.exeStamp (Path.Combine(root, "missing.bin"))).IsNone)
        Tools.cacheStore (keyFor root s1) t0 (Some "1.0.0") "ok"
        Assert.True((Tools.cacheLookup (keyFor root s1) t0).IsSome)
        Assert.True((Tools.cacheLookup (keyFor root s2) t0).IsNone)
        Assert.True((Tools.cacheLookup (keyFor root s3) t0).IsNone)
        Assert.True((Tools.cacheLookup (keyFor (Path.Combine(root, "other")) s1) t0).IsNone)
        // A link is stamped as the file it leads to (when the OS lets the test make one).
        let link = Path.Combine(root, "probe-link")
        let linked =
            try
                File.CreateSymbolicLink(link, exe) |> ignore
                true
            with _ ->
                false
        if linked then Assert.Equal(Tools.exeStamp exe, Tools.exeStamp link))

[<Fact>]
let ``a failed check is never cached and removes an earlier entry`` () =
    withTemp (fun root ->
        let key = keyFor root "/bin/probe-me|10|1"
        let mutable calls = 0
        let failing () = calls <- calls + 1; outcome Tools.ProbeFailed (Some "1.2.3")
        let r = Tools.withProbeCache Tools.UseCache key (fun () -> t0) fromCache failing
        Assert.Equal(Tools.ProbeFailed, r.Status)
        Assert.True((Tools.cacheLookup key t0).IsNone)
        Tools.withProbeCache Tools.UseCache key (fun () -> t0) fromCache failing |> ignore
        Assert.Equal(2, calls)
        // A version outside the range is a failed check too.
        Tools.withProbeCache Tools.UseCache key (fun () -> t0) fromCache (fun () -> outcome Tools.VersionOutOfRange (Some "0.1.0")) |> ignore
        Assert.True((Tools.cacheLookup key t0).IsNone)
        // A tool that passed and then fails (checked again with --no-cache) loses its entry.
        Tools.cacheStore key t0 (Some "1.2.3") "ok"
        Tools.withProbeCache Tools.Refresh key (fun () -> t0.AddMinutes 1.0) fromCache failing |> ignore
        Assert.True((Tools.cacheLookup key (t0.AddMinutes 1.0)).IsNone)
        Assert.Equal(0, cacheFiles ()))

[<Fact>]
let ``--no-cache (Refresh) runs the check despite a fresh entry and refreshes it`` () =
    withTemp (fun root ->
        let key = keyFor root "/bin/probe-me|10|1"
        Tools.cacheStore key t0 (Some "1.2.3") "ok"
        let mutable calls = 0
        let check () = calls <- calls + 1; outcome Tools.Ok (Some "1.2.4")
        let r = Tools.withProbeCache Tools.Refresh key (fun () -> t0.AddMinutes 8.0) fromCache check
        Assert.Equal(1, calls)
        Assert.Equal(Some "ok", r.ProbeText)
        Assert.Equal(Some "1.2.4", r.Version)
        // The refreshed entry counts from the new check.
        match Tools.cacheLookup key (t0.AddMinutes 17.0) with
        | Some(v, _) -> Assert.Equal(Some "1.2.4", v)
        | None -> failwith "the refreshed entry should still be fresh")

[<Fact>]
let ``an executable that is not on PATH is reported not_installed and never reaches the cache`` () =
    withTemp (fun root ->
        let t = req "agentic-no-such-tool-7f3c2a"
        let r = Tools.checkToolWith Tools.UseCache root (Tools.currentOs ()) [] Tools.emptyContext t
        Assert.Equal(Some Tools.NotInstalled, r |> Option.map (fun x -> x.Status))
        Assert.Equal(0, cacheFiles ()))

[<Fact>]
let ``a real check (dotnet --version) is served from the cache the second time`` () =
    withTemp (fun root ->
        match Tools.resolveExecutable "dotnet" with
        | None -> () // no dotnet on PATH (the tests were started by full path): nothing to probe
        | Some _ ->
            let t = req "dotnet"
            let first = (Tools.checkToolWith Tools.UseCache root (Tools.currentOs ()) [] Tools.emptyContext t).Value
            Assert.Equal(Tools.Ok, first.Status)
            Assert.Equal(Some "ok", first.ProbeText)
            let second = (Tools.checkToolWith Tools.UseCache root (Tools.currentOs ()) [] Tools.emptyContext t).Value
            Assert.Equal(Tools.Ok, second.Status)
            Assert.Equal(first.Version, second.Version)
            Assert.Equal(Some "ok (cached)", second.ProbeText)
            let third = (Tools.checkToolWith Tools.Refresh root (Tools.currentOs ()) [] Tools.emptyContext t).Value
            Assert.Equal(Some "ok", third.ProbeText))

[<Fact>]
let ``every program is told not to look in the current folder first, but for the engine, whose steps are commands of the user`` () =
    let name = "NoDefaultCurrentDirectoryInExePath"
    let before = Environment.GetEnvironmentVariable name
    withTemp (fun root ->
        let says (program: string) =
            let file = Path.Combine(root, (if OperatingSystem.IsWindows() then program + ".cmd" else program))
            if OperatingSystem.IsWindows() then
                File.WriteAllText(file, $"@if defined {name} (echo set) else (echo free)\r\n")
            else
                File.WriteAllText(file, $"#!/bin/sh\n[ -n \"${name}\" ] && echo set || echo free\n")
                File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
            let r = Tools.runArgv file [] root 60_000
            Assert.Equal(None, r.StartError)
            r.Output.Trim()
        try
            Environment.SetEnvironmentVariable(name, null)
            Tools.startNothingFromHere ()
            Assert.Equal<string list>([ "set"; "free" ], [ says "other"; says "specify" ])
            // set by the person: it stays, also for the engine
            Environment.SetEnvironmentVariable(name, "1")
            Tools.startNothingFromHere ()
            Assert.Equal<string list>([ "set"; "set" ], [ says "other"; says "specify" ])
        finally
            Environment.SetEnvironmentVariable(name, before))
