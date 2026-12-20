/// What comes out of a step.
module AgentGates.Gate.Step

open System
open AgentGates.Core
open AgentGates.Core.Findings

/// How a step ended. That it found something does not matter here.
type Outcome =
    | Finished
    /// The step could not do its work. `output` has the last lines that its program wrote.
    | Failed of reason: string * output: string list
    | Skipped of reason: string

/// The result of a step.
type StepResult =
    {
        Id: string
        Outcome: Outcome
        Findings: Finding list
        /// The rules that the tool described, for hints.
        Rules: Sarif.ReadRule list
        Duration: TimeSpan
    }

/// The result of a step that could not do its work.
let failed (id: string) (reason: string) (output: string list) : StepResult =
    {
        Id = id
        Outcome = Failed(reason, output)
        Findings = []
        Rules = []
        Duration = TimeSpan.Zero
    }

let private maxOutputLines = 20
let private maxOutputLineLength = 300

/// The last lines that a program wrote, safe to print. Its errors come after its other output.
let lastLines (result: Process.ProcessResult) : string list =
    let lines =
        Text.splitLines result.StdOut @ Text.splitLines result.StdErr
        |> List.map (Text.sanitizeForTerminal >> _.TrimEnd())
        |> List.filter ((<>) "")

    lines
    |> List.skip (max 0 (lines.Length - maxOutputLines))
    |> List.map (fun line ->
        if line.Length <= maxOutputLineLength then
            line
        else
            line.Substring(0, maxOutputLineLength) + "…")
