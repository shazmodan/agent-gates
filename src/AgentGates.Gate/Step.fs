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
        /// How many findings named a place that is not in the repository.
        Unplaced: int
        /// For a step that only looks at the change itself: all of its findings are new, and those of this severity
        /// or above fail the gate. None when the changed lines tell what is new.
        FailOn: Severity option
        Duration: TimeSpan
    }

/// The result of a step that could not do its work.
let failed (id: string) (reason: string) (output: string list) : StepResult =
    {
        Id = id
        Outcome = Failed(reason, output)
        Findings = []
        Rules = []
        Unplaced = 0
        FailOn = None
        Duration = TimeSpan.Zero
    }

/// At most so many characters, with a sign that something is missing. Never half of a surrogate pair.
let shorten (length: int) (text: string) : string =
    if text.Length <= length then
        text
    else
        let cut = length - 1
        let cut = if Char.IsHighSurrogate text[cut - 1] then cut - 1 else cut
        text.Substring(0, cut) + "…"

let private maxOutputLines = 20
let private maxOutputLineLength = 300

/// The last lines that a program wrote, safe to print. Its errors come after its other output. `redact` sees
/// whole lines, because a part of a secret would not be found.
let lastLines (redact: string -> string) (result: Process.ProcessResult) : string list =
    // From the end, so that nothing is done for the lines that are not shown.
    Text.splitLines result.StdOut @ Text.splitLines result.StdErr
    |> List.rev
    |> Seq.map (redact >> Text.sanitizeForTerminal >> _.TrimEnd())
    |> Seq.filter ((<>) "")
    |> Seq.truncate maxOutputLines
    |> Seq.map (shorten maxOutputLineLength)
    |> List.ofSeq
    |> List.rev

/// Whether `dotnet` did not find the tool for a command. It names the program that it looked for, or the command
/// that restores the tools of a manifest; the rest of its text depends on the language of the user.
let isMissingTool (command: string) (result: Process.ProcessResult) : bool =
    let says (text: string) =
        result.StdErr.Contains text || result.StdOut.Contains text

    result.ExitCode = 1 && (says $"dotnet-{command}" || says "dotnet tool restore")

/// Tools can repeat what they were given, so values of the environment are removed from every text of theirs.
/// Not from paths: those are still compared with the changed files (`Report.redactPlace` does it after that).
let redactResult (redact: string -> string) (result: StepResult) : StepResult =
    let redactFinding (finding: Finding) : Finding =
        { finding with
            Tool = redact finding.Tool
            RuleId = redact finding.RuleId
            Message = redact finding.Message
            // Removing a part could make two of them equal.
            Fingerprint =
                if redact finding.Fingerprint = finding.Fingerprint then
                    finding.Fingerprint
                else
                    fingerprint finding.Tool finding.RuleId "" "" finding.Fingerprint
            Properties =
                finding.Properties
                |> Map.toList
                |> List.map (fun (name, value) -> redact name, redact value)
                |> Map.ofList
        }

    let redactRule (rule: Sarif.ReadRule) : Sarif.ReadRule =
        {
            Id = redact rule.Id
            ShortDescription = rule.ShortDescription |> Option.map redact
            HelpText = rule.HelpText |> Option.map redact
        }

    { result with
        Findings = result.Findings |> List.map redactFinding
        Rules = result.Rules |> List.map redactRule
        Outcome =
            match result.Outcome with
            | Failed(reason, output) -> Failed(redact reason, output)
            | Finished
            | Skipped _ -> result.Outcome
    }
