namespace FDull.ProcessFixture

open System
open System.IO
open System.Threading

/// Deliberate process failures, invoked only by the bounded supervisor tests.
module Program =
    /// Answer requests in turn, in the form a pooled worker speaks: a request is a line with its
    /// character count and then the text; a response is a line with an exit code and the character
    /// counts of an output and an error text, then both texts. The request names what happens.
    let private answer () =
        let respond (code: int) (output: string) (error: string) =
            Console.Out.Write(
                string code
                + " "
                + string output.Length
                + " "
                + string error.Length
                + "\n"
                + output
                + error
            )

            Console.Out.Flush()

        let mutable status = None

        while status.IsNone do
            match Console.In.ReadLine() with
            | null -> status <- Some 0
            | header ->
                let buffer = Array.zeroCreate<char> (int header)
                Console.In.ReadBlock(buffer, 0, buffer.Length) |> ignore

                match String buffer with
                | "exit" -> status <- Some 17
                | "hang" -> Thread.Sleep 30000
                | "garbled" ->
                    Console.Out.Write "not a response\n"
                    Console.Out.Flush()
                | "error" -> respond 3 "" "deliberate request failure"
                | "noise" ->
                    Console.Error.Write "deliberate noise"
                    respond 0 (string Environment.ProcessId) ""
                | _ -> respond 0 (string Environment.ProcessId) ""

        status |> Option.defaultValue 2

    let private exercise mode =
        match mode with
        | "reuse" -> answer ()
        | "timeout" ->
            Thread.Sleep 30000
            0
        | "stdout" ->
            while true do
                Console.Out.Write(String.replicate 4096 "x")

            0
        | "stderr" ->
            while true do
                Console.Error.Write(String.replicate 4096 "x")

            0
        | "exit" ->
            Console.Error.Write "deliberate worker failure"
            17
        | "heap-limit" ->
            let memory = GC.GetGCMemoryInfo()
            Console.Out.Write memory.TotalAvailableMemoryBytes
            0
        | "oom" ->
            try
                let exceedsHeapLimit = Array.zeroCreate<byte> (768 * 1024 * 1024)
                GC.KeepAlive exceedsHeapLimit
                0
            with :? OutOfMemoryException ->
                Console.Error.Write "OutOfMemoryException"
                19
        | _ -> 2

    [<EntryPoint>]
    let main arguments =
        match Array.toList arguments with
        | [ mode; marker ] ->
            File.WriteAllText(marker, string Environment.ProcessId)
            exercise mode
        | _ -> 2
