/// Runs a program that the repository names.
module AgentGates.Gate.CommandStep

open AgentGates.Core
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept of a program, in bytes.
let private maxOutput = 20 * 1024 * 1024

/// Whether the exit code says that the program did its work. Tools with results commonly give 1 when they
/// found something; without a finding, 1 is a failure too.
let private didItsWork (exitCode: int) (hasFindings: bool) =
    exitCode = 0 || (exitCode = 1 && hasFindings)

/// Runs a command without a shell, in the top directory of the repository, and reads its result.
let run (root: string) (step: Step) (command: Command) : Async<StepResult> =
    async {
        match OutputDirectory.forStep root step.Id with
        | Error reason -> return failed step.Id reason []
        | Ok directory ->
            let expanded = directory.Replace('\\', '/')

            let! outcome =
                Process.run
                    { Process.spec command.Executable (step.Args |> List.map (expand expanded)) root with
                        Timeout = step.Timeout
                        MaxOutputBytes = maxOutput
                    }

            match outcome with
            | Error e -> return failed step.Id (Process.describe e) []
            | Ok result ->
                let wrongExit =
                    $"'{Text.sanitizeForTerminal command.Executable}' ended with exit code {result.ExitCode}"

                let read =
                    match command.Sarif with
                    | None -> Ok([], [])
                    | Some file -> SarifInput.read root directory (expand "" file |> _.TrimStart('/'))

                match read with
                | Error reason when result.ExitCode = 0 -> return failed step.Id reason (lastLines result)
                | Error reason -> return failed step.Id $"{wrongExit}; {reason}" (lastLines result)
                | Ok(findings, rules) ->
                    return
                        {
                            Id = step.Id
                            Outcome =
                                if didItsWork result.ExitCode (not findings.IsEmpty) then
                                    Finished
                                else
                                    Failed(wrongExit, lastLines result)
                            Findings = findings
                            Rules = rules
                            Duration = result.Duration
                        }
    }
