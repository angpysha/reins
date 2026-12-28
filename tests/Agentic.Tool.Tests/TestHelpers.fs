module Agentic.Tool.Tests.TestHelpers

open System
open System.IO
open System.Threading
open Xunit

/// A path as a test writes it into the command of a shell: there a backslash is no part of a path, so on Windows the
/// slashes go forward, as Git Bash takes them. Elsewhere it is the path itself.
let inShell (path: string) = path.Replace('\\', '/')

[<Literal>]
let unixOnly = "what this test sets up exists only on macOS and Linux"

/// A fact that is skipped on Windows, with the reason, so that a run does not count it as passed.
type NotOnWindowsFactAttribute(reason: string) as this =
    inherit FactAttribute()
    do if OperatingSystem.IsWindows() then this.Skip <- reason

type NotOnWindowsTheoryAttribute(reason: string) as this =
    inherit TheoryAttribute()
    do if OperatingSystem.IsWindows() then this.Skip <- reason

/// Makes a file that was just written a program that can be started. On Linux a start fails ("Text file busy") while any
/// process has the file open for writing, and one that another test starts in the moment of the writing has it open too, until
/// it runs its own program. So there the file that is started is a copy that `cp` wrote, and no process of ours ever did.
let makeProgram (path: string) =
    if not (OperatingSystem.IsWindows()) then
        File.SetUnixFileMode(path, File.GetUnixFileMode path ||| UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        if OperatingSystem.IsLinux() then
            use p = Diagnostics.Process.Start("/bin/sh", [ "-c"; "cp -p \"$0\" \"$0.new\" && mv -f \"$0.new\" \"$0\""; path ])
            p.WaitForExit()
            if p.ExitCode <> 0 then failwith $"{path} was not made a program: {p.ExitCode}"

/// Recursive delete that also works for a git repository on Windows, where the files under
/// `.git/objects` are read-only and `Directory.Delete` would throw UnauthorizedAccessException.
/// Git may still be finishing background work in the repo (auto maintenance writes and removes
/// `.git/objects/maintenance.lock`), so files that vanish meanwhile are ignored and the delete is retried.
let deleteTree (dir: string) =
    let attempt () =
        if Directory.Exists dir then
            // through no link: on Windows one to a folder above it would be followed without an end
            for file in Directory.GetFiles(dir, "*", EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false)) do
                try File.SetAttributes(file, FileAttributes.Normal)
                with
                | :? FileNotFoundException
                | :? DirectoryNotFoundException -> ()
            Directory.Delete(dir, true)
    let rec go n =
        try attempt ()
        with
        | :? IOException
        | :? System.UnauthorizedAccessException when n > 1 ->
            Thread.Sleep 200
            go (n - 1)
    go 5
