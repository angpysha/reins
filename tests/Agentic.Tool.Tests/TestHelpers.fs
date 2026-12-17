module Agentic.Tool.Tests.TestHelpers

open System.IO

/// Recursive delete that also works for a git repository on Windows, where the files under
/// `.git/objects` are read-only and `Directory.Delete` would throw UnauthorizedAccessException.
let deleteTree (dir: string) =
    if Directory.Exists dir then
        for file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories) do
            File.SetAttributes(file, FileAttributes.Normal)
        Directory.Delete(dir, true)
