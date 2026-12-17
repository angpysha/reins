module Agentic.Tool.Tests.TestHelpers

open System.IO
open System.Threading

/// Recursive delete that also works for a git repository on Windows, where the files under
/// `.git/objects` are read-only and `Directory.Delete` would throw UnauthorizedAccessException.
/// Git may still be finishing background work in the repo (auto maintenance writes and removes
/// `.git/objects/maintenance.lock`), so files that vanish meanwhile are ignored and the delete is retried.
let deleteTree (dir: string) =
    let attempt () =
        if Directory.Exists dir then
            for file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories) do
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
