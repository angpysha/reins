module Agentic.Tool.Timing

// Opt-in phase timings (AGENTIC_TOOL_TIMING=1): one `timing: <phase> <ms> ms` line per measured phase on stderr.
// Off by default; when off, `time` only calls the function. Never changes what a command does or writes.

open System
open System.Diagnostics

let enabled =
    lazy
        (match Environment.GetEnvironmentVariable("AGENTIC_TOOL_TIMING") with
         | null -> false
         | v -> v.Trim() = "1")

/// Time `f` under `label` when timings are on.
let time (label: string) (f: unit -> 'a) : 'a =
    if not enabled.Value then
        f ()
    else
        let sw = Stopwatch.StartNew()
        try
            f ()
        finally
            // One write per line: phases measured on several threads never interleave inside a line.
            Console.Error.WriteLine($"timing: {label} {sw.ElapsedMilliseconds} ms")

/// Milliseconds since the process started (runtime start-up included), when timings are on.
let total (label: string) =
    if enabled.Value then
        let ms =
            try
                int (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds
            with _ ->
                -1
        Console.Error.WriteLine($"timing: {label} {ms} ms (since process start)")
