/// What a run found, for people and for programs.
module AgentGates.FsMutate.Report

open System
open System.Text.Json.Nodes
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.FsMutate.Model

type Info =
    {
        Version: string
        /// The lowest score that is enough, in percent.
        Threshold: float option
        /// The files that have mutants, with their texts.
        Sources: (string * string) list
        Mutants: Mutant list
    }

let private tool = "fsmutate"

let private inOneLine (text: string) = $"`{Text.normalizeWhitespace text}`"

/// What is known, and not a guess about the test that is missing.
let private messageOf (mutant: Mutant) =
    match mutant.Status with
    | NoCoverage ->
        $"No test reaches {inOneLine mutant.Original}, so none would fail when it becomes {inOneLine mutant.Replacement}."
    | _ -> $"No test fails when {inOneLine mutant.Original} becomes {inOneLine mutant.Replacement}."

let private scoreOf (info: Info) =
    info.Mutants |> Score.count |> Score.ofCounts

/// Why the score is not enough, if so.
let private failure (info: Info) : string option =
    match info.Threshold, scoreOf info with
    | Some threshold, Some score when Score.isBelow threshold (Some score) ->
        Some $"The mutation score is {Score.show score}, and has to be at least {Score.show threshold}."
    | _ -> None

let isFailure (info: Info) : bool = (failure info).IsSome

/// The result in a line or two.
let summary (info: Info) : string =
    let counts = Score.count info.Mutants

    let parts =
        [
            counts.Killed, "killed"
            counts.Timeout, "timeout"
            counts.Survived, "survived"
            counts.NoCoverage, "no coverage"
            counts.CompileError, "do not compile"
            counts.Ignored, "ignored"
        ]
        |> List.filter (fun (number, _) -> number > 0)
        |> List.map (fun (number, name) -> $"{number} {name}")

    let score =
        match scoreOf info with
        | Some score -> $"mutation score {Score.show score}"
        | None -> "mutation score n/a: no mutants to test"

    let counts =
        if parts.IsEmpty then
            ""
        else
            " (" + String.concat ", " parts + ")"

    String.concat "\n" (score + counts :: Option.toList (failure info)) + "\n"

/// Those that no test notices come first: they say where a test is missing.
let text (info: Info) : string =
    let line name (mutant: Mutant) =
        $"{mutant.File}:{mutant.Span.Line}:{mutant.Span.Column + 1} {name} ({mutant.Mutator}): {messageOf mutant}\n"

    let linesOf status name =
        info.Mutants |> List.filter (fun m -> m.Status = status) |> List.map (line name)

    let lines = linesOf Survived "survived" @ linesOf NoCoverage "no coverage"
    let gap = if lines.IsEmpty then "" else "\n"

    String.concat "" lines + gap + summary info
    |> fun text -> text.Split '\n'
    |> Array.map Text.sanitizeForTerminal
    |> String.concat "\n"

let private node (value: 'a) : JsonNode = JsonValue.Create value

let private obj (properties: (string * JsonNode) list) : JsonNode =
    let result = JsonObject()

    for name, value in properties do
        result.Add(name, value)

    result

/// A report as mutation-testing-report-schema describes it, which the viewers of Stryker can show.
let json (info: Info) : string =
    // Lines and columns are counted from 1 there.
    let position line column =
        obj [ "line", node line; "column", node (column + 1) ]

    let ofMutant (mutant: Mutant) =
        let status, reason =
            match mutant.Status with
            | Ignored reason -> "Ignored", [ "statusReason", node reason ]
            | status -> string status, []

        obj (
            [
                "id", node (string mutant.Id)
                "mutatorName", node mutant.Mutator
                "location",
                obj
                    [
                        "start", position mutant.Span.Line mutant.Span.Column
                        "end", position mutant.Span.EndLine mutant.Span.EndColumn
                    ]
                "status", node status
            ]
            @ (if mutant.Replacement = "" then
                   []
               else
                   [ "replacement", node mutant.Replacement ])
            @ reason
        )

    let byFile = info.Mutants |> List.groupBy _.File |> Map.ofList

    let files =
        [
            for file, source in info.Sources do
                match Map.tryFind file byFile with
                | None -> ()
                | Some mutants ->
                    file,
                    obj
                        [
                            "language", node "fsharp"
                            "source", node source
                            "mutants", JsonArray(mutants |> List.map ofMutant |> Array.ofList)
                        ]
        ]

    let low = info.Threshold |> Option.map (floor >> int) |> Option.defaultValue 60

    let report =
        obj
            [
                "schemaVersion", node "2"
                "thresholds", obj [ "high", node (max 80 low); "low", node low ]
                "framework", obj [ "name", node tool; "version", node info.Version ]
                "files", obj files
            ]

    report.ToJsonString() + "\n"

let private rules: Sarif.RuleDescriptor list =
    [
        for id, short, help, level in
            [
                "FSM001",
                "No test fails when the code is changed",
                "Add or strengthen a test that fails for the changed code.",
                Severity.Warning
                "FSM002",
                "No test reaches the code",
                "Add a test that runs the code and checks its result.",
                Severity.Warning
                "FSM003",
                "The mutation score is too low",
                "Add or strengthen tests for the changes that no test notices.",
                Severity.Error
            ] ->
            {
                Id = id
                ShortDescription = short
                HelpUri = None
                HelpText = Some help
                DefaultLevel = level
            }
    ]

let private findingOf (rule: string) (mutant: Mutant) : Finding =
    {
        Tool = tool
        RuleId = rule
        Severity = Severity.Warning
        Message = messageOf mutant
        Location =
            Some
                {
                    Path = mutant.File
                    StartLine = mutant.Span.Line
                    StartColumn = mutant.Span.Column + 1
                    EndLine = mutant.Span.EndLine
                    EndColumn = mutant.Span.EndColumn + 1
                }
        // The same after other lines were added.
        Fingerprint =
            Findings.fingerprint
                tool
                rule
                mutant.File
                mutant.Symbol
                $"{mutant.Mutator} {Text.normalizeWhitespace mutant.Original}"
        Properties = Map.ofList [ "mutator", mutant.Mutator ]
    }

let sarif (info: Info) : string =
    let mutants =
        info.Mutants
        |> List.choose (fun mutant ->
            match mutant.Status with
            | Survived -> Some(findingOf "FSM001" mutant)
            | NoCoverage -> Some(findingOf "FSM002" mutant)
            | _ -> None)

    let score =
        failure info
        |> Option.map (fun message ->
            {
                Tool = tool
                RuleId = "FSM003"
                Severity = Severity.Error
                Message = message
                Location = None
                Fingerprint = Findings.fingerprint tool "FSM003" "" "" ""
                Properties = Map.empty
            })

    Sarif.write
        [
            {
                ToolName = tool
                ToolVersion = info.Version
                InformationUri = Some "https://github.com/shazmodan/agent-gates"
                Rules = rules
                Findings = Option.toList score @ mutants
            }
        ]
    + "\n"
