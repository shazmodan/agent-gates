module AgentGates.Core.Tests.ProcessTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.TestSupport.FixtureRepo

let private runSync spec =
    Process.run spec |> Async.RunSynchronously

let private isRunning (pid: int) =
    try
        use p = Diagnostics.Process.GetProcessById pid
        not p.HasExited
    with :? ArgumentException ->
        false

/// What Linux says about a process: a dead one that its parent has not waited for yet (`Z`) still counts as running.
let private stateOf (pid: int) =
    try
        File.ReadAllLines $"/proc/{pid}/status"
        |> Array.filter (fun line ->
            [ "Name"; "State"; "PPid"; "SigPnd"; "ShdPnd" ]
            |> List.exists (fun key -> line.StartsWith(key + ":", StringComparison.Ordinal)))
        |> String.concat ", "
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> $"no state: {ex.GetType().Name}"

/// A command that starts a long-running grandchild, writes the grandchild's PID to `pidFile`,
/// then sleeps itself.
let private sleeperWithGrandchild (pidFile: string) =
    if OperatingSystem.IsWindows() then
        "powershell.exe",
        [
            "-NoProfile"
            "-NonInteractive"
            "-Command"
            $"$p = Start-Process -PassThru -WindowStyle Hidden ping -ArgumentList '-n','120','127.0.0.1'; Set-Content -Path '{pidFile}' -Value $p.Id; Start-Sleep -Seconds 120"
        ]
    else
        "sh", [ "-c"; $"sleep 120 & echo $! > '{pidFile}'; wait" ]

[<Tests>]
let tests =
    testList
        "Process"
        [
            testCase "runs a program with arguments and captures stdout and the exit code"
            <| fun () ->
                match runSync (Process.spec "git" [ "--version" ] (Path.GetTempPath())) with
                | Ok r ->
                    Expect.equal r.ExitCode 0 "exit code"
                    Expect.stringStarts r.StdOut "git version" "stdout"
                | Error e -> failtestf "%A" e

            testCase "arguments are passed literally, never through a shell"
            <| fun () ->
                let arg = "a b;echo pwned|$(x)&&\"q\""

                match runSync (Process.spec "git" [ "rev-parse"; "--sq-quote"; arg ] (Path.GetTempPath())) with
                | Ok r -> Expect.equal (r.StdOut.Trim()) ("'" + arg.Replace("'", "'\\''") + "'") "one literal argument"
                | Error e -> failtestf "%A" e

            testCase "executables resolve only from absolute PATH entries, never relative ones or the current directory"
            <| fun () ->
                // Under the current directory, so a relative PATH entry can reach it (temp may be on
                // another drive than the working directory, as on CI Windows runners).
                let dir =
                    Directory
                        .CreateDirectory(
                            Path.Combine(
                                Directory.GetCurrentDirectory(),
                                "agent-gates-path-" + Guid.NewGuid().ToString("N")
                            )
                        )
                        .FullName

                try
                    let name = "agent-gates-fake-tool"

                    let file =
                        Path.Combine(dir, (if OperatingSystem.IsWindows() then name + ".exe" else name))

                    File.WriteAllText(file, "")

                    if not (OperatingSystem.IsWindows()) then
                        File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                    let relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), dir)
                    let sep = string Path.PathSeparator

                    Expect.equal
                        (Process.resolveExecutable (String.concat sep [ "."; ""; relative ]) name)
                        None
                        "relative entries ignored"

                    Expect.equal
                        (Process.resolveExecutable (String.concat sep [ "."; relative; dir ]) name)
                        (Some file)
                        "absolute entry used"

                    Expect.equal
                        (Process.resolveExecutable dir ("." + string Path.DirectorySeparatorChar + name))
                        None
                        "relative path name refused"
                finally
                    deleteTree dir

            testCase "a missing executable is StartFailed"
            <| fun () ->
                match runSync (Process.spec "agent-gates-no-such-program" [] (Path.GetTempPath())) with
                | Error(Process.StartFailed _) -> ()
                | other -> failtestf "expected StartFailed, got %A" other

            testCase "a process that outlives its timeout returns TimedOut and leaves no child or grandchild"
            <| fun () ->
                let dir = tempDirectory "agent-gates-process"
                let pidFile = Path.Combine(dir, "grandchild.pid")

                try
                    let exe, args = sleeperWithGrandchild pidFile

                    let spec =
                        { Process.spec exe args dir with
                            Timeout = TimeSpan.FromSeconds 20.0
                        }

                    match runSync spec with
                    | Error(Process.TimedOut(_, _, pid)) ->
                        Expect.isTrue (File.Exists pidFile) "the grandchild started before the timeout"
                        let grandchild = int (File.ReadAllText(pidFile).Trim())
                        // Kill is asynchronous on some systems; allow a moment.
                        let deadline = DateTime.UtcNow.AddSeconds 5.0

                        while (isRunning pid || isRunning grandchild) && DateTime.UtcNow < deadline do
                            Thread.Sleep 100

                        Expect.isFalse (isRunning pid) "child is gone"
                        Expect.isFalse (isRunning grandchild) "grandchild is gone"
                    | other -> failtestf "expected TimedOut, got %A" other
                finally
                    deleteTreeWithRetry dir

            testCase "cancelling kills the whole process tree"
            <| fun () ->
                let dir = tempDirectory "agent-gates-process"

                try
                    let pidFile = Path.Combine(dir, "grandchild.pid")
                    let exe, args = sleeperWithGrandchild pidFile
                    use cancellation = new CancellationTokenSource()

                    let run =
                        Async.StartAsTask(
                            Process.run (Process.spec exe args dir),
                            cancellationToken = cancellation.Token
                        )

                    let grandchild () =
                        try
                            match Int32.TryParse(File.ReadAllText(pidFile).Trim()) with
                            | true, pid -> Some pid
                            | _ -> None
                        with :? IOException ->
                            None

                    let waitFor (condition: unit -> bool) =
                        let deadline = DateTime.UtcNow.AddSeconds 30.0

                        while not (condition ()) && DateTime.UtcNow < deadline do
                            Thread.Sleep 100

                    waitFor (fun () -> (grandchild ()).IsSome)
                    let pid = Expect.wantSome (grandchild ()) "the grandchild started"
                    cancellation.Cancel()
                    let before = stateOf pid
                    waitFor (fun () -> run.IsCompleted && not (isRunning pid))
                    // It failed twice on the Linux of CI, and not in 3 500 tries to repeat it.
                    let now = stateOf pid
                    Expect.isTrue run.IsCompleted $"the run ended; before: {before}; now: {now}"
                    Expect.isFalse (isRunning pid) $"grandchild is gone; before: {before}; now: {now}"
                finally
                    deleteTreeWithRetry dir

            testCase "output above the cap is OutputLimitExceeded"
            <| fun () ->
                let spec =
                    { Process.spec "git" [ "--version" ] (Path.GetTempPath()) with
                        MaxOutputBytes = 4
                    }

                match runSync spec with
                | Error(Process.OutputLimitExceeded(_, 4)) -> ()
                | other -> failtestf "expected OutputLimitExceeded, got %A" other

            testCase "the minimal environment drops inherited variables and keeps PATH"
            <| fun () ->
                let name = "AGENT_GATES_TEST_SECRET_" + Guid.NewGuid().ToString("N")
                Environment.SetEnvironmentVariable(name, "s3cret")

                try
                    let exe, args =
                        if OperatingSystem.IsWindows() then
                            "cmd.exe", [ "/c"; "set" ]
                        else
                            "env", []

                    let spec =
                        { Process.spec exe args (Path.GetTempPath()) with
                            Environment =
                                {
                                    Base = Process.Minimal
                                    RemovePrefixes = []
                                    Set = [ "AGENT_GATES_SET", "yes" ]
                                }
                        }

                    match runSync spec with
                    | Ok r ->
                        Expect.isFalse (r.StdOut.Contains name) "inherited variable is not passed"
                        Expect.stringContains (r.StdOut.ToUpperInvariant()) "PATH=" "PATH is kept"
                        Expect.stringContains r.StdOut "AGENT_GATES_SET=yes" "explicit variable is set"
                    | Error e -> failtestf "%A" e
                finally
                    Environment.SetEnvironmentVariable(name, null)
        ]
