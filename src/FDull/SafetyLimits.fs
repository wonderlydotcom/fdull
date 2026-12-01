namespace FDull

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Collections.Concurrent
open System.Globalization
open System.Threading
open System.Threading.Tasks

/// Supported checker resource limits, not application style/complexity rules.
module SafetyLimits =
    let analysisMilliseconds = 20000
    let workerMilliseconds = 30000
    let managedHeapBytes = 536870912L
    let workingSetBytes = 1073741824L
    let messageCharacters = 4 * 1024 * 1024
    let workspaceReportCharacters = 8 * 1024 * 1024
    let workspaceReviewCharacters = 16 * 1024 * 1024
    let workspaceDiagnosticCount = 8192
    let sourceBytes = 1024L * 1024L
    let sourceCount = 256
    let workspaceSourceCount = 512
    let referenceCount = 512
    let traversalSteps = 250000
    let traversalDepth = 256
    let typeDepth = 64
    let diagnosticCount = 512

    /// Managed heap ceiling of each workspace analysis worker, in MiB, unless the caller chooses
    /// another size within the supported range. The worker's working set may reach twice its heap.
    let workerMemoryMiB = 512
    let minimumWorkerMemoryMiB = 256
    let maximumWorkerMemoryMiB = 16384

    /// Bytes in `mebibytes`. Every `int` count fits: at most 2^51 bytes.
    let heapBytes (mebibytes: int) = int64 mebibytes * 1048576L

    /// The hexadecimal `DOTNET_GCHeapHardLimit` value for a heap of `mebibytes`.
    let heapHardLimit (mebibytes: int) = (heapBytes mebibytes).ToString("X")

type internal SafetyBudget(?maximumSteps: int, ?maximumDepth: int, ?milliseconds: int) =
    let clock = Stopwatch.StartNew()
    let mutable steps = 0
    let maximumSteps = defaultArg maximumSteps SafetyLimits.traversalSteps
    let maximumDepth = defaultArg maximumDepth SafetyLimits.traversalDepth
    let milliseconds = defaultArg milliseconds SafetyLimits.analysisMilliseconds

    member _.Visit(depth: int) =
        steps <- steps + 1

        if depth > maximumDepth then
            invalidOp "Analysis traversal exceeded the supported depth."

        if steps > maximumSteps then
            invalidOp "Analysis traversal exceeded the supported work budget."

        if clock.ElapsedMilliseconds >= int64 milliseconds then
            invalidOp "Analysis exceeded its time budget."

    member _.RemainingMilliseconds = max 1 (milliseconds - int clock.ElapsedMilliseconds)

type SafetyProcessLimits =
    { Milliseconds: int
      OutputCharacters: int
      WorkingSetBytes: int64 }

type SafetyProcessOutput =
    { ExitCode: int
      Output: string
      Error: string }

/// Tooling-only process runner. The authoritative caller fixes the executable,
/// environment and limits; no application-supplied process is ever evaluated.
module SafetyProcess =
    let readBounded limit (reader: TextReader) =
        task {
            let buffer = Array.zeroCreate<char> 4096
            let output = StringBuilder()
            let finished = ref false

            while not finished.Value do
                let! count = reader.ReadAsync(buffer, 0, buffer.Length)

                if count = 0 then
                    finished.Value <- true
                elif output.Length + count > limit then
                    invalidOp "Worker output exceeded the supported message size."
                else
                    output.Append(buffer, 0, count) |> ignore

            return output.ToString()
        }

    let run limits (start: ProcessStartInfo) (input: string) =
        if
            limits.Milliseconds <= 0
            || limits.OutputCharacters <= 0
            || limits.WorkingSetBytes <= 0L
        then
            invalidArg "limits" "Process limits must be positive."

        start.UseShellExecute <- false
        start.RedirectStandardInput <- true
        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true
        use child = new Process(StartInfo = start)
        let started = ref false

        let stop () =
            if started.Value && not child.HasExited then
                try
                    child.Kill(true)
                with :? InvalidOperationException ->
                    ()

                if not (child.WaitForExit 5000) then
                    invalidOp "The safety worker could not be terminated."

        try
            try
                started.Value <- child.Start()

                if not started.Value then
                    Error "The safety worker did not start."
                else
                    let clock = Stopwatch.StartNew()
                    let output = readBounded limits.OutputCharacters child.StandardOutput
                    let errors = readBounded limits.OutputCharacters child.StandardError

                    let writing =
                        async {
                            do! child.StandardInput.WriteAsync input |> Async.AwaitTask
                            child.StandardInput.Close()
                        }
                        |> Async.StartAsTask

                    let mutable failure = None

                    while not child.HasExited && failure.IsNone do
                        if clock.ElapsedMilliseconds >= int64 limits.Milliseconds then
                            failure <- Some "The safety worker exceeded its time budget."
                        elif output.IsFaulted || errors.IsFaulted then
                            failure <- Some "The safety worker exceeded its output budget."
                        else
                            let workingSet =
                                try
                                    child.Refresh()

                                    if child.HasExited then None else Some child.WorkingSet64
                                with :? InvalidOperationException when child.HasExited ->
                                    // Exit can race the OS memory query. Streams and
                                    // the actual exit code still have to validate below.
                                    None

                            match workingSet with
                            | Some bytes when bytes > limits.WorkingSetBytes ->
                                failure <- Some "The safety worker exceeded its working-set budget."
                            | _ -> child.WaitForExit(25) |> ignore

                    match failure with
                    | Some reason ->
                        stop ()
                        Error reason
                    | None ->
                        let readers = Task.WhenAll [| output; errors |]

                        if not (readers.Wait 5000) then
                            Error "The safety worker did not close its output streams."
                        elif writing.IsFaulted && child.ExitCode = 0 then
                            Error "The safety worker did not consume its request."
                        else
                            Ok
                                { ExitCode = child.ExitCode
                                  Output = output.Result
                                  Error = errors.Result }
            with error ->
                Error("The safety worker failed: " + error.Message)
        finally
            stop ()

/// Tooling-only supervisor of worker processes that outlive one request. Such a worker speaks in
/// frames: a request is a line with its character count, then the text. A response is a line with the
/// exit code a single-use worker would have ended with and the character counts of its output and its
/// error text, then both texts.
module SafetyWorkers =
    /// Run `work` with a function that sends one request to a worker and returns its response, then end
    /// every worker. The function gives the request to a waiting worker, or to a new one started from
    /// the process description. Returns what `work` returned, and what each worker wrote to its error
    /// stream when it wrote anything: a worker reports a failure in its response.
    ///
    /// `requests` is how many requests `work` will send. A worker that answers when none is left to
    /// send ends at once, so a run with as many workers as requests keeps no process waiting. Each
    /// request has the limits `SafetyProcess.run` gives a whole process. A worker that breaks one, ends
    /// or answers out of form is killed, and its request fails.
    let supervise
        (requests: int)
        (work: (SafetyProcessLimits -> ProcessStartInfo -> string -> Result<SafetyProcessOutput, string>) -> 'a)
        =
        let idle = ConcurrentQueue<Process * Task<string>>()
        let started = ConcurrentQueue<Process * Task<string>>()
        let unsent = ref requests

        let kill (child: Process) =
            try
                if not child.HasExited then
                    child.Kill true
                    child.WaitForExit 5000 |> ignore
            with :? InvalidOperationException ->
                ()

        // Close the worker's input, which ends its loop, and kill it if it stays.
        let retire (child: Process) =
            try
                child.StandardInput.Close()
            with :? IOException ->
                ()

            if not (child.WaitForExit 5000) then
                kill child

        let run (limits: SafetyProcessLimits) (start: ProcessStartInfo) (input: string) =
            if
                limits.Milliseconds <= 0
                || limits.OutputCharacters <= 0
                || limits.WorkingSetBytes <= 0L
            then
                invalidArg "limits" "Process limits must be positive."

            let last = Interlocked.Decrement(&unsent.contents) <= 0

            let worker =
                match idle.TryDequeue() with
                | true, worker -> Ok worker
                | _ ->
                    start.UseShellExecute <- false
                    start.RedirectStandardInput <- true
                    start.RedirectStandardOutput <- true
                    start.RedirectStandardError <- true
                    let child = new Process(StartInfo = start)

                    try
                        if child.Start() then
                            let worker =
                                child, SafetyProcess.readBounded limits.OutputCharacters child.StandardError

                            started.Enqueue worker
                            Ok worker
                        else
                            Error "The safety worker did not start."
                    with error ->
                        Error("The safety worker failed: " + error.Message)

            // Every request has now been sent: a worker that still waits has nothing to wait for.
            if last then
                let mutable waiting = idle.TryDequeue()

                while fst waiting do
                    retire (fst (snd waiting))
                    waiting <- idle.TryDequeue()

            match worker with
            | Error reason -> Error reason
            | Ok(child, errors) ->
                let clock = Stopwatch.StartNew()

                // Blocking calls on a pool thread. Killing the worker ends them: a write to a worker
                // that is gone fails, and a read from one returns nothing.
                let reply =
                    Task.Run(fun () ->
                        let header =
                            try
                                child.StandardInput.Write(string input.Length + "\n" + input)
                                child.StandardInput.Flush()
                                child.StandardOutput.ReadLine()
                            with :? IOException ->
                                null

                        match header with
                        | null -> None
                        | header ->
                            let counts =
                                header.Split ' '
                                |> Array.map (fun part ->
                                    match Int32.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture) with
                                    | true, count when count <= limits.OutputCharacters -> count
                                    | _ -> -1)

                            match counts with
                            | [| code; output; error |] when
                                code >= 0
                                && output >= 0
                                && error >= 0
                                && output <= limits.OutputCharacters - error
                                ->
                                let buffer = Array.zeroCreate<char> (output + error)

                                if child.StandardOutput.ReadBlock(buffer, 0, buffer.Length) = buffer.Length then
                                    Some
                                        { ExitCode = code
                                          Output = String(buffer, 0, output)
                                          Error = String(buffer, output, error) }
                                else
                                    None
                            | _ -> None)

                let mutable failure = None

                while not reply.IsCompleted && failure.IsNone do
                    if clock.ElapsedMilliseconds >= int64 limits.Milliseconds then
                        failure <- Some "The safety worker exceeded its time budget."
                    elif errors.IsFaulted then
                        failure <- Some "The safety worker exceeded its output budget."
                    else
                        let workingSet =
                            try
                                child.Refresh()

                                if child.HasExited then None else Some child.WorkingSet64
                            with :? InvalidOperationException ->
                                None

                        match workingSet with
                        | Some bytes when bytes > limits.WorkingSetBytes ->
                            failure <- Some "The safety worker exceeded its working-set budget."
                        | _ -> Task.WaitAny([| reply :> Task |], 25) |> ignore

                let answer =
                    if failure.IsNone && reply.IsCompletedSuccessfully then
                        reply.Result
                    else
                        None

                match answer with
                | Some output ->
                    if Volatile.Read(&unsent.contents) > 0 then
                        idle.Enqueue((child, errors))
                    else
                        retire child

                    Ok output
                | None ->
                    kill child
                    Error(failure |> Option.defaultValue "The safety worker ended without a response.")

        // The second call of a run finds no worker left.
        let close () =
            let mutable written = []
            let mutable next = started.TryDequeue()

            while fst next do
                let child, errors = snd next
                retire child
                Task.WaitAny([| errors :> Task |], 5000) |> ignore

                if not errors.IsCompletedSuccessfully then
                    written <- "The safety worker's error stream could not be read." :: written
                elif errors.Result <> "" then
                    written <- errors.Result :: written

                child.Dispose()
                next <- started.TryDequeue()

            List.rev written

        try
            let outcome = work run
            outcome, close ()
        finally
            close () |> ignore

    /// The worker's side: answer each request from `input` until it ends, and return the process exit
    /// code. A request longer than `limit` characters, or one that is cut short, ends the worker.
    let serve (limit: int) (input: TextReader) (output: TextWriter) (answer: string -> SafetyProcessOutput) =
        let mutable status = None

        while status.IsNone do
            match input.ReadLine() with
            | null -> status <- Some 0
            | header ->
                match Int32.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, count when count <= limit ->
                    let buffer = Array.zeroCreate<char> count

                    if input.ReadBlock(buffer, 0, count) = count then
                        let response = answer (String buffer)

                        output.Write(
                            string response.ExitCode
                            + " "
                            + string response.Output.Length
                            + " "
                            + string response.Error.Length
                            + "\n"
                            + response.Output
                            + response.Error
                        )

                        output.Flush()
                    else
                        status <- Some 3
                | _ -> status <- Some 3

        status |> Option.defaultValue 3
