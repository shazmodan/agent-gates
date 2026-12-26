/// Compares the architecture of the change with that of the base, with Sightlines (ADR-024).
module AgentGates.Gate.SightlinesStep

open System
open System.IO
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 20 * 1024 * 1024

/// The program and first arguments of the installed tool.
let installed: string * string list = "dotnet", [ Tools.sightlines.Command ]

/// The rules that can fail the gate. The others are notes.
let private explained = [ "FP001"; "FP003"; "FP010"; "FP012"; "FP013"; "FP021" ]

/// The model that a step made, in its output directory.
let modelPath = "model/sightlines.json"

/// Why a step could not do its work, with lines of the output of its program.
type private Problem = string * string list

/// Whether Sightlines said that it could not build the solution. It goes on with what an earlier build left then.
/// Version 0.1.0 ends with 0, later ones with 1.
let private buildFailed (result: Process.ProcessResult) =
    let says (text: string) =
        result.StdErr.Contains(text, StringComparison.Ordinal)
        || result.StdOut.Contains(text, StringComparison.Ordinal)

    says "The build failed"

let private runTool redact (executable: string, firstArgs: string list) root (step: Step) (args: string list) =
    async {
        let spec = Process.spec executable (firstArgs @ args) root

        let! outcome =
            Process.run
                { spec with
                    Timeout = step.Timeout
                    MaxOutputBytes = maxOutput
                    Environment =
                        { spec.Environment with
                            Set = ("MSBUILDDISABLENODEREUSE", "1") :: spec.Environment.Set
                        }
                }

        return
            match outcome with
            | Error e -> Error(Process.describe e, [])
            // The output of a failed build can say what `dotnet` says about a missing tool.
            | Ok result when isMissingTool Tools.sightlines.Command result && not (buildFailed result) ->
                Error(
                    "GATE002: Sightlines is not installed; use `dotnet tool restore` or `dotnet tool install Sightlines`",
                    lastLines redact result
                )
            | Ok result -> Ok result
    }

/// Makes the model of a working tree.
let private analyze redact tool root (solution: string option) (step: Step) : Async<Result<unit, Problem>> =
    async {
        let args =
            [ "analyze" ]
            @ Option.toList solution
            @ [ "--format"; "json"; "-o"; $".gate/run/{step.Id}/model" ]

        let! result = runTool redact tool root step args

        return
            result
            |> Result.bind (fun result ->
                if buildFailed result then
                    Error("sightlines analyze could not build the solution", lastLines redact result)
                elif result.ExitCode <> 0 then
                    Error($"sightlines analyze ended with exit code {result.ExitCode}", lastLines redact result)
                else
                    OutputDirectory.findResult root step.Id modelPath
                    |> Result.bind (fun path ->
                        if FileInfo(path).Length > SarifInput.maxSize then
                            Error "the model is too large"
                        else
                            Ok())
                    |> Result.mapError (fun reason ->
                        $"sightlines analyze gave no model: {reason}", lastLines redact result))
    }

let private directoryOf (solution: string option) =
    match solution with
    | None -> ""
    | Some path ->
        match path.LastIndexOf '/' with
        | -1 -> ""
        | index -> path.Substring(0, index + 1)

/// Where the rules can be: beside the solution, or else at the top of the repository.
let private rulesFile root (solution: string option) (name: string) =
    [ directoryOf solution + name; name ]
    |> List.tryFind (fun path -> File.Exists(Path.Combine(root, path)))

/// Compares two models. Its places are relative to the directory of the solution.
let private compareModels
    redact
    tool
    root
    (solution: string option)
    (step: Step)
    (name: string)
    (before: string)
    (now: string)
    : Async<Result<SarifInput.SarifResult, Problem>> =
    async {
        let start = directoryOf solution

        // Always that of the change, also for what the base has, and never one that the tool finds itself.
        let configuration = rulesFile root solution "sightlines.json"

        let args =
            [
                "diff"
                before
                now
                "--format"
                "sarif"
                "-o"
                $".gate/run/{step.Id}/{name}"
            ]
            @ (match configuration with
               | Some path -> [ "--config"; path ]
               | None -> [])

        let inRepository (finding: Finding) =
            { finding with
                Location = finding.Location |> Option.map (fun l -> { l with Path = start + l.Path })
            }

        let! result = runTool redact tool root step args

        return
            result
            |> Result.bind (fun result ->
                match result.ExitCode, SarifInput.readWith (inRepository >> Some) root step.Id name with
                | (0 | 1), Ok found when
                    found.Findings |> List.exists (fun f -> f.Severity = Severity.Error) = (result.ExitCode = 1)
                    ->
                    Ok found
                | (0 | 1), Ok _ ->
                    Error(
                        $"sightlines diff ended with exit code {result.ExitCode}, which does not fit its result",
                        lastLines redact result
                    )
                | (0 | 1), Error reason -> Error($"sightlines diff gave no result: {reason}", lastLines redact result)
                | code, _ -> Error($"sightlines diff ended with exit code {code}", lastLines redact result))
    }

/// The tool reads solutions only.
let private checkSolution (solution: string option) =
    match solution with
    | Some path when
        not (
            path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
        )
        ->
        Error $"Sightlines needs a solution (.sln or .slnx), but 'solution' of gate.json is {path}"
    | Some _
    | None -> Ok()

/// The tool does not read the name that the file with the rules had before (ADR-038).
let private checkRules root (solution: string option) =
    match rulesFile root solution "floorplan.json" with
    | Some path -> Error($"{path} is not read any more: move its rules to sightlines.json", [])
    | None -> Ok()

let private prepare redact tool root solution (step: Step) : Async<Result<unit, Problem>> =
    async {
        match checkSolution solution, OutputDirectory.forStep root step.Id with
        | Error reason, _
        | _, Error reason -> return Error(reason, [])
        | Ok(), Ok _ -> return! analyze redact tool root solution step
    }

let private finish redact (step: Step) (result: Result<StepResult, Problem>) : StepResult =
    match result with
    | Ok result -> result
    | Error(reason, output) -> failed step.Id reason output
    |> redactResult redact

/// Makes the model of the base, which stays in the working tree (`modelPath`).
let runOnBase tool (root: string) (solution: string option) (step: Step) : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()
        let! model = prepare redact tool root solution step

        return
            model
            |> Result.map (fun () ->
                { failed step.Id "" [] with
                    Outcome = Finished
                })
            |> finish redact step
    }

/// Compares the change with the model of the base. What breaks a rule there too is old. Without that model only what
/// breaks a rule in a changed file is known. `baseModel` is the text of the model. `isChanged` is for the files of the change.
let run
    tool
    (root: string)
    (solution: string option)
    (failOn: Severity)
    (isChanged: string -> bool)
    (baseModel: string option)
    (step: Step)
    : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()
        let now = $".gate/run/{step.Id}/{modelPath}"
        let compare = compareModels redact tool root solution step

        let result (found: SarifInput.SarifResult) (findings: Finding list) =
            { failed step.Id "" [] with
                Outcome = Finished
                Findings = findings
                Rules =
                    (explained |> List.map Hints.rule)
                    @ (found.Rules |> List.filter (fun rule -> not (List.contains rule.Id explained)))
                Unplaced = found.Unplaced
                FailOn = Some failOn
            }

        let! model =
            match checkRules root solution with
            | Error problem -> async.Return(Error problem)
            | Ok() -> prepare redact tool root solution step

        match model, baseModel with
        | Error problem, _ -> return finish redact step (Error problem)
        | Ok(), None ->
            let! found = compare "same.sarif" now now

            return
                found
                |> Result.map (fun found ->
                    found.Findings
                    |> List.filter (fun f -> f.Location |> Option.forall (fun l -> isChanged l.Path))
                    |> result found)
                |> finish redact step
        | Ok(), Some text ->
            let before = $".gate/run/{step.Id}/base.json"
            // The program could have put a link there.
            match
                OutputFile.resolve root (Path.Combine(root, before))
                |> Result.bind (fun path -> OutputFile.write path text)
            with
            | Error reason -> return finish redact step (Error($"cannot write the model of the base: {reason}", []))
            | Ok() ->

                let! old = compare "base.sarif" before before
                let! found = compare "change.sarif" before now

                return
                    old
                    |> Result.bind (fun old -> found |> Result.map (fun found -> old, found))
                    |> Result.map (fun (old, found) ->
                        let known = old.Findings |> List.map (fun f -> f.RuleId, f.Fingerprint) |> set

                        // A module that broke the rule and now has more effects, or other ones, is not old. The fingerprint
                        // is that of the module only.
                        let worse =
                            found.Findings
                            |> List.filter (fun f -> f.RuleId = "FP001" || f.RuleId = "FP002")
                            |> List.choose (fun f -> f.Location |> Option.map _.Path)
                            |> set

                        let isWorse (f: Finding) =
                            f.RuleId = "FP013"
                            && f.Location |> Option.exists (fun l -> worse.Contains l.Path)

                        found.Findings
                        |> List.filter (fun f -> isWorse f || not (known.Contains(f.RuleId, f.Fingerprint)))
                        |> result found)
                    |> finish redact step
    }
