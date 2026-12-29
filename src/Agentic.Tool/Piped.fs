module Agentic.Tool.Piped

// What a program that `reins` starts writes, read whatever the thread pool is busy with. An asynchronous read goes on only when a
// thread of the pool is free; on a busy computer that can be seconds after the program ended, and its output passed for unreadable.

open System.Threading
open System.Threading.Tasks

/// `f` on a thread of its own. It is one of the background, so a pipe that a child keeps open holds nothing up.
let onThread (f: unit -> 'a) : Task<'a> =
    Task.Factory.StartNew(f, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)

/// The whole text of a stream.
let text (stream: System.IO.StreamReader) : Task<string> = onThread stream.ReadToEnd

/// The text when it is read to its end within `ms`. A child of the program can hold the pipe long after the program itself ended.
let within (ms: int) (read: Task<string>) : string option =
    try (if read.Wait ms then Some read.Result else None) with _ -> None
