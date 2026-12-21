/// Runs the tests and reads their results and coverage (ADR-019).
module AgentGates.Gate.TestStep

open System
open System.IO
open System.Text.Json
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

let private tool = "dotnet-test"

/// Largest output that is kept, in bytes.
let private maxOutput = 20 * 1024 * 1024

/// Longest message of a test that is kept.
let private maxMessage = 1000

/// Most characters of all results and reports of a run.
let private maxTotal = 500L * 1024L * 1024L

let private rule: Sarif.ReadRule =
    {
        Id = "GATE020"
        ShortDescription = Some "Test failed"
        HelpText = Some "Fix the code, or the test when it is wrong. Do not skip or remove it."
    }

/// Whether `global.json` chooses the test platform that this version cannot use. When it cannot be read, `dotnet`
/// says so itself.
let usesTestingPlatform (globalJson: string) : bool =
    try
        let options =
            JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

        use document = JsonDocument.Parse(globalJson, options)

        match document.RootElement.TryGetProperty "test" with
        | true, test when test.ValueKind = JsonValueKind.Object ->
            match test.TryGetProperty "runner" with
            | true, runner when runner.ValueKind = JsonValueKind.String ->
                "Microsoft.Testing.Platform".Equals(runner.GetString(), StringComparison.OrdinalIgnoreCase)
            | _ -> false
        | _ -> false
    with
    | :? JsonException
    | :? InvalidOperationException -> false

let private readGlobalJson (root: string) =
    let file = FileInfo(Path.Combine(root, "global.json"))

    if file.Exists && file.Length > 0L && file.Length < 1_000_000L then
        File.ReadAllText file.FullName
    else
        "{}"

/// Failed tests as findings. The place is the first one of the stack trace that is in the repository.
let toFindings (place: string -> string option) (failures: TestResults.Failure list) : Finding list =
    failures
    |> List.map (fun failure ->
        let message = if failure.Message = "" then "failed" else failure.Message

        {
            Tool = tool
            RuleId = rule.Id
            Severity = Severity.Error
            Message = $"{failure.Name}: {message}" |> shorten maxMessage
            Location =
                failure.Frames
                |> List.tryPick (fun (file, line) ->
                    place file
                    |> Option.map (fun path ->
                        { fileLocation path with
                            StartLine = line
                            EndLine = line
                        }))
            Fingerprint = fingerprint tool rule.Id "" failure.Name ""
            Properties = Map.empty
        })
    // The same test fails in the same way for each target framework.
    |> List.distinct

/// What the files of a run say.
type internal Results =
    {
        Runs: TestResults.TestRun list
        Coverage: Result<DiffCoverage.Coverage, string>
    }

/// Reads what the tests left in the directory of a step. Coverage is kept for files for which `isChanged` is true.
let internal readResults (root: string) (id: string) (isChanged: string -> bool) : Result<Results, string> =
    // Not the one for the failed tests: what a report names must not use up what they need.
    let places = SarifInput.Places root

    let isTrx (path: string) =
        path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)

    let isReport (path: string) =
        path.EndsWith(".cobertura.xml", StringComparison.OrdinalIgnoreCase)

    let mutable total = 0L

    let read (path: string) (parse: string -> Result<'a, string>) =
        SarifInput.readText root id path
        |> Result.bind (fun text ->
            total <- total + int64 text.Length

            if total > maxTotal then
                Error "the results of the tests are too large"
            else
                parse text)
        |> Result.mapError (fun reason -> $"could not read '{Path.GetFileName path}': {reason}")

    // Stops at the first that cannot be read.
    let readAll (paths: string list) (parse: string -> Result<'a, string>) =
        (Ok [], paths)
        ||> List.fold (fun state path ->
            state
            |> Result.bind (fun found -> read path parse |> Result.map (fun one -> one :: found)))
        |> Result.map List.rev

    OutputDirectory.listResults root id
    |> Result.bind (fun files ->
        readAll (files |> List.filter isTrx) TestResults.parse
        |> Result.bind (fun runs ->
            if (runs |> List.sumBy _.Failures.Length) > SarifInput.maxFindings then
                Error $"more than {SarifInput.maxFindings} tests failed"
            else
                Ok runs)
        |> Result.map (fun runs ->
            {
                Runs = runs
                Coverage =
                    let existing path =
                        places.Find path
                        |> Option.filter (fun file -> File.Exists(Path.Combine(root, file)))

                    let collector = DiffCoverage.Collector(existing, isChanged)

                    match files |> List.filter isReport with
                    | [] ->
                        Error "the tests wrote no coverage; add the package coverlet.collector to the test projects"
                    | reports ->
                        readAll reports collector.Add
                        |> Result.bind (fun _ ->
                            // Changed files that were not found would look like files without data.
                            if places.Exceeded then
                                Error
                                    "looking for the files of the coverage takes too long: it names too many or too deep directories"
                            else
                                Ok collector.Result)
            }))

/// Runs the tests of the solution, or of what `dotnet test` finds at the top of the repository. `isBuilt` says that
/// this run built it already; otherwise the tests could be those of an older state. With `coverageOf`, also reads
/// the coverage of the files for which it is true.
let run
    (root: string)
    (solution: string option)
    (isBuilt: bool)
    (coverageOf: (string -> bool) option)
    (step: Step)
    : Async<StepResult * Result<DiffCoverage.Coverage, string>> =
    async {
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact, Error $"'{step.Id}' failed"

        match OutputDirectory.forStep root step.Id with
        | Error reason -> return failed reason []
        | Ok _ when usesTestingPlatform (readGlobalJson root) ->
            return
                failed
                    "global.json chooses Microsoft.Testing.Platform for the tests, which is not supported yet; use VSTest"
                    []
        | Ok _ ->
            let args =
                [ "test" ]
                @ Option.toList solution
                @ (if isBuilt then [ "--no-build" ] else [])
                @ [
                    "-nologo"
                    // As in the build step.
                    "-nodeReuse:false"
                    "-p:UseSharedCompilation=false"
                    "--logger"
                    "trx"
                    "--results-directory"
                    $".gate/run/{step.Id}"
                ]
                @ (if coverageOf.IsSome then
                       [ "--collect"; "XPlat Code Coverage;Format=cobertura" ]
                   else
                       [])

            let spec = Process.spec "dotnet" args root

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

            let places = SarifInput.Places root

            let read =
                match outcome with
                | Error e -> Error(Process.describe e)
                | Ok _ -> readResults root step.Id (coverageOf |> Option.defaultValue (fun _ -> false))

            // They are of no use later, and have the name of the user and the computer.
            OutputDirectory.forStep root step.Id |> ignore

            match outcome, read with
            | Error e, _ -> return failed (Process.describe e) []
            | Ok result, Error reason -> return failed reason (lastLines redact result)
            | Ok result, Ok results ->
                let findings = results.Runs |> List.collect _.Failures |> toFindings places.Find

                let problem =
                    match result.ExitCode with
                    | 0 when results.Runs |> List.forall (fun run -> run.Executed = 0) ->
                        Some "no test was run, or their results are not from VSTest"
                    | 0 -> None
                    // It is 1 also when the tests could not run to their end.
                    | 1 when not findings.IsEmpty -> None
                    | code -> Some $"dotnet test ended with exit code {code}"

                return
                    {
                        Id = step.Id
                        Outcome =
                            match problem with
                            | None -> Finished
                            | Some reason -> Failed(reason, lastLines redact result)
                        Findings = findings
                        Rules = [ rule ]
                        Unplaced = 0
                        // A test that fails is never old: the change can break what it does not touch.
                        FailOn = Some Severity.Error
                        Duration = result.Duration
                    }
                    |> redactResult redact,
                    results.Coverage
    }

/// The step for the coverage of the changed lines. `coverages` has that of each test step of this run on which it
/// depends.
let diffCoverage
    (changes: Classify.Changes)
    (threshold: int)
    (coverages: Result<DiffCoverage.Coverage, string> list)
    (step: Step)
    : StepResult =
    let redact = Redact.forThisProcess ()

    let coverage =
        (Ok Map.empty, coverages)
        ||> List.fold (fun state next ->
            match state, next with
            | Error reason, _
            | _, Error reason -> Error reason
            | Ok a, Ok b -> Ok(DiffCoverage.merge a b))

    match coverage with
    | Ok _ when coverages.IsEmpty ->
        failed step.Id "it needs the coverage of a step with the builtin 'test' in its 'dependsOn', in the same run" []
    | Error reason -> failed step.Id reason [] |> redactResult redact
    | Ok coverage ->
        {
            Id = step.Id
            Outcome = Finished
            Findings = DiffCoverage.compute changes coverage |> DiffCoverage.toFindings threshold
            Rules = DiffCoverage.rules
            Unplaced = 0
            FailOn = Some Severity.Error
            Duration = TimeSpan.Zero
        }
        |> redactResult redact
