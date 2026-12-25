/// The rules of the gate itself, and those that it measures. Their documents,
/// `docs/gate-rules/*.md`, are part of the tool, and the hints in the reports come from them.
module AgentGates.Gate.Hints

open System
open System.IO
open System.Reflection
open AgentGates.Core

/// The IDs of all rules.
let ids: string list =
    [
        "GATE001"
        "GATE002"
        "GATE003"
        "GATE010"
        "GATE020"
        "GATE030"
        "GATE031"
        "GATE040"
        "GATE041"
        "GATE050"
        "GATE051"
        // Of the analyzers of FSharp.CognitiveComplexity, which describe no rules in their results.
        "FCC001"
        "FCC002"
        "FCC003"
        "FCC004"
        // Of the step csharp-complexity.
        "CSM001"
        "CSM002"
        "CSM003"
        "CSM004"
        // Of Sightlines, those that can fail the gate.
        "FP001"
        "FP003"
        "FP010"
        "FP012"
        "FP013"
        "FP021"
        // Of fsmutate.
        "FSM001"
        "FSM002"
        "FSM003"
        // Of the step stryker.
        "STK001"
        "STK002"
        "STK003"
        "STK004"
    ]

/// The document of a rule. The case of the ID does not matter.
let document (id: string) : string option =
    ids
    |> List.tryFind (fun known -> known.Equals(id, StringComparison.OrdinalIgnoreCase))
    |> Option.map (fun known ->
        use stream =
            Assembly.GetExecutingAssembly().GetManifestResourceStream $"gate-rules/{known}"

        if isNull stream then
            invalidOp $"there is no document for {known}"

        use reader = new StreamReader(stream)
        reader.ReadToEnd().ReplaceLineEndings "\n")

/// The rule for a report: the title of its document, and what it says about how to fix it.
let rule (id: string) : Sarif.ReadRule =
    let text = document id |> Option.defaultValue ""
    let title = (text.Split('\n')[0]).Split(" — ", 2) |> Array.last

    {
        Id = id
        ShortDescription = Some title
        HelpText = Some(Text.section "How to fix it" text)
    }
