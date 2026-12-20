/// Chooses the steps of a run and runs them, one after another.
module AgentGates.Gate.Runner

open System
open System.Diagnostics
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// The steps for a mode, or only those that are named, whatever their mode is.
let select (mode: Mode) (only: string list) (steps: Step list) : Result<Step list, string> =
    match only with
    | [] ->
        match steps |> List.filter (fun s -> s.Modes.Contains mode) with
        | [] -> Error "there is no step for this mode"
        | chosen -> Ok chosen
    | _ ->
        match only |> List.filter (fun id -> steps |> List.forall (fun s -> s.Id <> id)) with
        | [] -> Ok(steps |> List.filter (fun s -> List.contains s.Id only))
        | unknown ->
            let unknown = String.Join(", ", unknown)
            let known = steps |> List.map _.Id |> String.concat ", "
            Error $"there is no step '{unknown}' (known: {known})"

/// The order in which steps run: that of the file, except that a step comes after those on which it depends.
/// There must be no circle (`Config.parse` refuses them).
let order (steps: Step list) : Step list =
    let byId = steps |> List.map (fun s -> s.Id, s) |> Map.ofList

    let rec add (ordered: Step list, seen: Set<string>) (step: Step) =
        if seen.Contains step.Id then
            ordered, seen
        else
            let ordered, seen =
                step.DependsOn
                |> List.choose byId.TryFind
                |> List.fold add (ordered, seen.Add step.Id)

            step :: ordered, seen

    (([], Set.empty), steps) ||> List.fold add |> fst |> List.rev

/// Why a step cannot run, when a step on which it depends did not finish. One that is not part of the run is
/// left to the person who chose the steps.
let private obstacle (results: StepResult list) (step: Step) : string option =
    results
    |> List.tryPick (fun result ->
        if List.contains result.Id step.DependsOn then
            match result.Outcome with
            | Finished -> None
            | Failed _ -> Some $"'{result.Id}' failed"
            | Skipped _ -> Some $"'{result.Id}' was skipped"
        else
            None)

/// Runs steps in their order. A step whose dependency did not finish is skipped; the others still run.
let run (runStep: Step -> Async<StepResult>) (steps: Step list) : Async<StepResult list> =
    let rec next (results: StepResult list) (steps: Step list) =
        async {
            match steps with
            | [] -> return List.rev results
            | step :: rest ->
                match obstacle results step with
                | Some reason ->
                    let skipped =
                        { failed step.Id reason [] with
                            Outcome = Skipped reason
                        }

                    return! next (skipped :: results) rest
                | None ->
                    let watch = Stopwatch.StartNew()

                    // Whatever goes wrong in a step, the others still run. Cancelling is no exception here.
                    let! outcome = runStep step |> Async.Catch

                    let result =
                        match outcome with
                        | Choice1Of2 result -> result
                        | Choice2Of2 error -> failed step.Id $"unexpected error: {error.Message}" []

                    return! next ({ result with Duration = watch.Elapsed } :: results) rest
        }

    next [] (order steps)
