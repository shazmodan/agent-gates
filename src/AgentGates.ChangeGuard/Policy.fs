/// What a repository decided about findings: other severities, and exceptions. Pure.
module AgentGates.ChangeGuard.Policy

open AgentGates.Core
open AgentGates.Core.Findings

/// What becomes of the findings of a rule.
type RuleChange =
    {
        /// None when the rule is off.
        Severity: Severity option
        /// Where this applies; everywhere when empty.
        Paths: string list
    }

/// Findings of a rule that are fine in these files.
type Exception =
    {
        Rule: string
        Path: string
        Reason: string
    }

/// The decisions of a repository.
type Policy =
    {
        Rules: Map<string, RuleChange>
        Allow: Exception list
    }

/// Every finding as it is.
let none: Policy = { Rules = Map.empty; Allow = [] }

/// The rule that guards the configuration. No configuration has an effect on it.
let guardRule = "CG090"

/// Says that something was not checked. It can only be excepted for a file, with a reason: switched off,
/// it would turn "not checked" into "fine" everywhere.
let notCheckedRule = "CG000"

/// Applies the decisions. Also gives the number of findings that an exception covers.
let apply (policy: Policy) (findings: Finding list) : Finding list * int =
    let isIn (globs: Globs.Globs) (f: Finding) =
        match f.Location with
        | Some l -> Globs.isWithinLimits l.Path && Globs.isMatch globs l.Path
        | None -> false

    let changes =
        policy.Rules |> Map.map (fun _ change -> change, Globs.create change.Paths)

    let exceptions =
        policy.Allow
        |> List.groupBy _.Rule
        |> List.map (fun (rule, entries) -> rule, entries |> List.map _.Path |> Globs.create)
        |> Map.ofList

    let guarded, others = findings |> List.partition (fun f -> f.RuleId = guardRule)

    let allowed, others =
        others
        |> List.partition (fun f ->
            match exceptions.TryFind f.RuleId with
            | Some paths -> isIn paths f
            | None -> false)

    let changed =
        others
        |> List.choose (fun f ->
            match changes.TryFind f.RuleId with
            | Some(change, paths) when change.Paths.IsEmpty || isIn paths f ->
                change.Severity |> Option.map (fun severity -> { f with Severity = severity })
            | _ -> Some f)

    Rules.sort (guarded @ changed), allowed.Length
