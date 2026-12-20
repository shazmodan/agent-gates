/// Which projects the solutions of both versions build. Pure.
module AgentGates.ChangeGuard.Solutions

open System
open System.Collections.Generic
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.MsBuildScan

/// The projects that the solutions of both versions contain. In the head, a solution counts when the base
/// had it. A new one only counts for the projects of solutions that are gone, so that a project cannot get
/// a solution of its own. None when there are no solutions at all.
let solutionProjects
    (inBase: (string * FileContents) list)
    (inHead: (string * FileContents) list)
    (newPath: string -> string)
    : HashSet<string> option * HashSet<string> option =
    let projectsOf contents =
        match contents with
        | Solution projects -> projects |> List.map (fun p -> p.Path)
        | _ -> []

    let setOf (projects: string seq) =
        HashSet(projects, StringComparer.OrdinalIgnoreCase)

    let before = inBase |> List.map fst |> set
    let after = inHead |> List.map fst |> set

    let replaced =
        inBase
        |> Seq.filter (fun (path, _) -> not (after.Contains path))
        |> Seq.collect (snd >> projectsOf)
        |> Seq.map newPath
        |> setOf

    let counted (path, contents) =
        if before.Contains path then
            projectsOf contents
        else
            projectsOf contents |> List.filter replaced.Contains

    if inBase.IsEmpty then
        None, None
    else
        Some(inBase |> Seq.collect (snd >> projectsOf) |> setOf),
        (if inHead.IsEmpty then
             None
         else
             Some(inHead |> Seq.collect counted |> setOf))

/// The configurations in which a solution built a project, and does not any more. One that the whole
/// solution lost is not among them: a build that asks for it fails.
let lostConfigurations (before: SolutionProject) (after: SolutionProject) : string list =
    /// `pattern` can be `Release|*`.
    let means (pattern: string) (configuration: string) =
        pattern = everyConfiguration
        || pattern = configuration
        || (let wanted, given = pattern.Split '|', configuration.Split '|'

            wanted.Length = given.Length
            && Array.forall2 (fun w g -> w = "*" || g = "*" || w = g) wanted given)

    let wasBuilt configuration =
        not (before.NotBuilt |> List.exists (fun other -> means other configuration))
        && (before.Built.IsEmpty
            || before.Built
               |> List.exists (fun other -> means other configuration || means configuration other))

    after.NotBuilt |> List.filter wasBuilt
