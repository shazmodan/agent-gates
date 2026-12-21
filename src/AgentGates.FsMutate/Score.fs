/// How many of the mutants the tests notice.
module AgentGates.FsMutate.Score

open System.Globalization
open AgentGates.FsMutate.Model

/// The number of mutants with each status.
type Counts =
    {
        Killed: int
        Timeout: int
        Survived: int
        NoCoverage: int
        CompileError: int
        Ignored: int
        /// Not run.
        Pending: int
    }

let count (mutants: Mutant list) : Counts =
    let number status =
        mutants |> List.filter (fun m -> m.Status = status) |> List.length

    {
        Killed = number Killed
        Timeout = number Timeout
        Survived = number Survived
        NoCoverage = number NoCoverage
        CompileError = number CompileError
        Ignored = mutants |> List.filter (fun m -> m.Status.IsIgnored) |> List.length
        Pending = number Pending
    }

/// The part of the mutants that the tests notice, in percent. None when there are none that could be tested.
let ofCounts (counts: Counts) : float option =
    let noticed = counts.Killed + counts.Timeout

    match noticed + counts.Survived + counts.NoCoverage with
    | 0 -> None
    | all -> Some(100.0 * float noticed / float all)

/// Whether a score is too low. Without mutants there is nothing that a test could notice, which is no failure.
let isBelow (threshold: float) (score: float option) : bool =
    match score with
    | Some score -> score < threshold
    | None -> false

/// With one decimal, rounded down: a score that is too low never looks like the threshold.
let show (percent: float) : string =
    // 29 of 100 is a little less than 29.0 as a float.
    let shown = floor (percent * 10.0 + 1e-9) / 10.0
    shown.ToString("0.#", CultureInfo.InvariantCulture) + " %"
