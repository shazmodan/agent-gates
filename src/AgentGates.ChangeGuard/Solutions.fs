/// Which projects the solutions of both versions build. Pure.
module AgentGates.ChangeGuard.Solutions

open System
open System.Collections.Generic
open AgentGates.ChangeGuard.Model

/// The projects that the solutions of both versions contain. In the head, a solution counts when the base
/// had it. A new one only counts when it replaces one that is gone: it must have all projects of that one,
/// so that a project cannot get a solution of its own. None when there are no solutions at all.
let solutionProjects
    (inBase: (string * FileContents) list)
    (inHead: (string * FileContents) list)
    (newPath: string -> string)
    (existsInHead: string -> bool)
    : HashSet<string> option * HashSet<string> option =
    let projectsOf contents =
        match contents with
        | Solution projects -> projects |> List.map (fun p -> p.Path)
        | _ -> []

    let union solutions =
        if List.isEmpty solutions then
            None
        else
            Some(HashSet(Seq.collect (snd >> projectsOf) solutions, StringComparer.OrdinalIgnoreCase))

    let before = inBase |> List.map fst |> set
    let after = inHead |> List.map fst |> set

    let gone =
        inBase
        |> List.filter (fun (path, _) -> not (after.Contains path))
        |> List.map (fun (_, contents) -> projectsOf contents |> List.map newPath |> List.filter existsInHead)
        |> List.filter (List.isEmpty >> not)

    let counts (path, contents) =
        before.Contains path
        || (not gone.IsEmpty
            && (let projects = HashSet(projectsOf contents, StringComparer.OrdinalIgnoreCase)
                gone |> List.exists (List.forall projects.Contains)))

    let counted =
        match union (List.filter counts inHead) with
        | None when not inHead.IsEmpty && not inBase.IsEmpty -> Some(HashSet())
        | counted -> counted

    union inBase, (if inBase.IsEmpty then None else counted)

/// The configurations in which a solution built a project, and does not any more.
let lostConfigurations (before: SolutionProject) (after: SolutionProject) : string list =
    let wasBuilt configuration =
        if before.Built.IsEmpty then
            not (List.contains configuration before.NotBuilt)
        else
            List.contains configuration before.Built

    after.NotBuilt |> List.filter wasBuilt
