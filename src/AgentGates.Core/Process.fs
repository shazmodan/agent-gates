/// Runs external processes without a shell, with a timeout, process-tree kill and output caps.
module AgentGates.Core.Process

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// Which environment variables the child process starts from.
type EnvironmentBase =
    /// Inherit the parent's environment.
    | Inherit
    /// Start from a minimal set: PATH, temp and home directories, system and .NET locations, locale.
    | Minimal

/// The child process environment: a base, variables removed by name prefix, then variables set.
type EnvironmentSpec =
    {
        Base: EnvironmentBase
        RemovePrefixes: string list
        Set: (string * string) list
    }

/// What to run.
type ProcessSpec =
    {
        FileName: string
        Arguments: string list
        WorkingDirectory: string
        Environment: EnvironmentSpec
        Timeout: TimeSpan
        /// Maximum bytes captured from stdout and from stderr (each).
        MaxOutputBytes: int
        StandardInput: string option
    }

/// The outcome of a process that ran to completion.
type ProcessResult =
    {
        ExitCode: int
        StdOut: string
        StdErr: string
        Duration: TimeSpan
        ProcessId: int
    }

/// Why a process did not run to completion.
type ProcessError =
    | StartFailed of fileName: string * message: string
    | TimedOut of fileName: string * timeout: TimeSpan * processId: int
    | OutputLimitExceeded of fileName: string * limitBytes: int
    | Cancelled of fileName: string

/// A human-readable description of a process error (never includes environment values).
let describe (error: ProcessError) : string =
    match error with
    | StartFailed(f, m) -> $"could not start '{Text.sanitizeForTerminal f}': {Text.sanitizeForTerminal m}"
    | TimedOut(f, t, _) -> $"'{Text.sanitizeForTerminal f}' timed out after {t.TotalSeconds:F0} s and was killed"
    | OutputLimitExceeded(f, l) ->
        $"'{Text.sanitizeForTerminal f}' produced more than {l} bytes of output and was killed"
    | Cancelled f -> $"'{Text.sanitizeForTerminal f}' was cancelled"

/// A spec with defaults: inherited environment, 60 s timeout, 50 MB output cap, empty stdin.
let spec (fileName: string) (arguments: string list) (workingDirectory: string) : ProcessSpec =
    {
        FileName = fileName
        Arguments = arguments
        WorkingDirectory = workingDirectory
        Environment =
            {
                Base = Inherit
                RemovePrefixes = []
                Set = []
            }
        Timeout = TimeSpan.FromSeconds 60.0
        MaxOutputBytes = 50 * 1024 * 1024
        StandardInput = None
    }

let private minimalNames =
    set
        [
            "PATH"
            "PATHEXT"
            "SYSTEMROOT"
            "WINDIR"
            "COMSPEC"
            "TEMP"
            "TMP"
            "TMPDIR"
            "HOME"
            "USERPROFILE"
            "HOMEDRIVE"
            "HOMEPATH"
            "LOCALAPPDATA"
            "APPDATA"
            "PROGRAMDATA"
            "PROGRAMFILES"
            "PROGRAMFILES(X86)"
            "DOTNET_ROOT"
            "DOTNET_HOST_PATH"
            "LANG"
            "LC_ALL"
            "XDG_CACHE_HOME"
            "XDG_CONFIG_HOME"
            "XDG_DATA_HOME"
        ]

let private applyEnvironment (env: IDictionary<string, string>) (spec: EnvironmentSpec) =
    let keys = List.ofSeq env.Keys

    for key in keys do
        let removeForBase =
            spec.Base = Minimal && not (minimalNames.Contains(key.ToUpperInvariant()))

        let removeForPrefix =
            spec.RemovePrefixes
            |> List.exists (fun p -> key.StartsWith(p, StringComparison.OrdinalIgnoreCase))

        if removeForBase || removeForPrefix then
            env.Remove key |> ignore

    for (key, value) in spec.Set do
        env[key] <- value

/// Resolves a bare executable name to an absolute path using only absolute PATH entries, so a
/// program in the current directory (or a relative PATH entry) can never be picked up. On Windows,
/// a name without an extension is looked up with ".exe". A name containing a directory separator
/// must already be absolute. Returns None when nothing suitable is found.
let resolveExecutable (pathVariable: string) (fileName: string) : string option =
    let hasDirectory = fileName.Contains '/' || fileName.Contains '\\'

    if hasDirectory then
        if Path.IsPathFullyQualified fileName && File.Exists fileName then
            Some fileName
        else
            None
    else
        let candidates =
            if OperatingSystem.IsWindows() && not (Path.HasExtension fileName) then
                [ fileName + ".exe" ]
            else
                [ fileName ]

        let isExecutable (full: string) =
            File.Exists full
            && (OperatingSystem.IsWindows()
                || (File.GetUnixFileMode full
                    &&& (UnixFileMode.UserExecute
                         ||| UnixFileMode.GroupExecute
                         ||| UnixFileMode.OtherExecute))
                   <> UnixFileMode.None)

        (if isNull pathVariable then "" else pathVariable).Split(Path.PathSeparator)
        |> Seq.map (fun d -> d.Trim().Trim('"'))
        |> Seq.filter (fun d -> d.Length > 0 && Path.IsPathFullyQualified d)
        |> Seq.collect (fun d -> candidates |> Seq.map (fun c -> Path.Combine(d, c)))
        |> Seq.tryFind isExecutable

/// Reads a stream fully, up to `limit` bytes; returns the bytes and whether the limit was hit.
let private readCapped (stream: Stream) (limit: int) (onExceeded: unit -> unit) : Task<byte array * bool> =
    task {
        use buffer = new MemoryStream()
        let chunk = Array.zeroCreate<byte> 81920
        let mutable reading = true
        let mutable exceeded = false

        while reading do
            let! n = stream.ReadAsync(chunk, 0, chunk.Length)

            if n = 0 then
                reading <- false
            elif buffer.Length + int64 n > int64 limit then
                exceeded <- true
                reading <- false
                onExceeded ()
            else
                buffer.Write(chunk, 0, n)

        return buffer.ToArray(), exceeded
    }

let private killTree (p: Process) =
    try
        if not p.HasExited then
            p.Kill true
    with
    | :? InvalidOperationException -> ()
    | :? ComponentModel.Win32Exception -> ()
    // A part of the tree could not be stopped. This also runs inside of `Cancel()`, which must not fail.
    | :? AggregateException -> ()

let private decode (bytes: byte array) = UTF8Encoding(false).GetString bytes

/// Runs a process to completion. Arguments go through `ArgumentList` (never a shell). On timeout,
/// output overflow or cancellation the whole process tree is killed.
let run (spec: ProcessSpec) : Async<Result<ProcessResult, ProcessError>> =
    async {
        let! cancel = Async.CancellationToken

        match resolveExecutable (Environment.GetEnvironmentVariable "PATH") spec.FileName with
        | None -> return Error(StartFailed(spec.FileName, "executable not found on PATH (absolute entries only)"))
        | Some executable ->

            let psi =
                ProcessStartInfo(
                    executable,
                    WorkingDirectory = spec.WorkingDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true
                )

            for a in spec.Arguments do
                psi.ArgumentList.Add a

            applyEnvironment psi.Environment spec.Environment
            // Windows: children must not search their current directory for programs either.
            psi.Environment["NoDefaultCurrentDirectoryInExePath"] <- "1"

            let started =
                try
                    let p = new Process(StartInfo = psi)

                    if p.Start() then
                        Ok p
                    else
                        p.Dispose()
                        Error(StartFailed(spec.FileName, "the process did not start"))
                with
                | :? ComponentModel.Win32Exception as ex -> Error(StartFailed(spec.FileName, ex.Message))
                | :? IOException as ex -> Error(StartFailed(spec.FileName, ex.Message))
                | :? InvalidOperationException as ex -> Error(StartFailed(spec.FileName, ex.Message))

            match started with
            | Error e -> return Error e
            | Ok p ->
                use p = p
                let stopwatch = Stopwatch.StartNew()
                let pid = p.Id
                let overflow = ref false

                let onExceeded () =
                    overflow.Value <- true
                    killTree p

                let stdoutTask =
                    readCapped p.StandardOutput.BaseStream spec.MaxOutputBytes onExceeded

                let stderrTask =
                    readCapped p.StandardError.BaseStream spec.MaxOutputBytes onExceeded

                use timeout = new CancellationTokenSource(spec.Timeout)
                use linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancel)

                // A cancelled async does not go on to the code below that stops the process. Registered last, so
                // that it is called first, while the process can still be found.
                use _ = cancel.Register(fun () -> killTree p)

                // Writing stdin is bounded by the same timeout and cancellation.
                try
                    match spec.StandardInput with
                    | Some input ->
                        do!
                            p.StandardInput.BaseStream
                                .WriteAsync(ReadOnlyMemory(UTF8Encoding(false).GetBytes input), linked.Token)
                                .AsTask()
                            |> Async.AwaitTask
                    | None -> ()

                    p.StandardInput.Close()
                with
                | :? IOException -> () // the child exited without reading its input
                | :? OperationCanceledException -> ()
                | :? AggregateException as ex when
                    (ex.InnerException :? OperationCanceledException
                     || ex.InnerException :? IOException)
                    ->
                    ()

                let! exited =
                    async {
                        try
                            do! p.WaitForExitAsync(linked.Token) |> Async.AwaitTask
                            return true
                        with
                        | :? OperationCanceledException -> return false
                        | :? AggregateException as ex when (ex.InnerException :? OperationCanceledException) ->
                            return false
                    }

                if not exited then
                    killTree p
                    p.WaitForExit()

                // Pipes close once the tree is gone. A grandchild that outlives the child can keep them
                // open, so wait for the output only as long as the timeout still allows.
                let remaining = max (TimeSpan.FromSeconds 1.0) (spec.Timeout - stopwatch.Elapsed)

                let! drained =
                    async {
                        try
                            do!
                                Task.WhenAll(stdoutTask :> Task, stderrTask :> Task).WaitAsync(remaining)
                                |> Async.AwaitTask

                            return true
                        with
                        | :? TimeoutException -> return false
                        | :? AggregateException as ex when (ex.InnerException :? TimeoutException) -> return false
                    }

                // If the output did not drain, the child exited but something it started (a grandchild) still
                // holds its pipes. That grandchild is orphaned: it cannot be found from an exited parent
                // (needs job objects / process groups; PROGRESS follow-up). The call reports TimedOut.

                let stdoutBytes = if drained then fst stdoutTask.Result else [||]
                let stderrBytes = if drained then fst stderrTask.Result else [||]

                if not exited && cancel.IsCancellationRequested then
                    return Error(Cancelled spec.FileName)
                elif not exited || not drained then
                    return Error(TimedOut(spec.FileName, spec.Timeout, pid))
                elif overflow.Value then
                    return Error(OutputLimitExceeded(spec.FileName, spec.MaxOutputBytes))
                else
                    return
                        Ok
                            {
                                ExitCode = p.ExitCode
                                StdOut = decode stdoutBytes
                                StdErr = decode stderrBytes
                                Duration = stopwatch.Elapsed
                                ProcessId = pid
                            }
    }
