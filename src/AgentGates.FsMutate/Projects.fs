/// Reads project files with the MSBuild of the SDK (ADR-025). That runs code of the repository, so only in the copy.
module AgentGates.FsMutate.Projects

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open AgentGates.Core

/// What fsmutate needs to know about a project.
type Project =
    {
        /// The project file in the copy.
        Path: string
        TargetFramework: string
        Defines: string list
        /// The files that are compiled, in their order.
        Files: string list
    }

/// Runs `dotnet` in the copy. Its processes end with it.
let dotnet (directory: string) (timeout: TimeSpan) (args: string list) =
    let spec = Process.spec "dotnet" args directory

    Process.run
        { spec with
            Timeout = timeout
            Environment =
                { spec.Environment with
                    Set =
                        [
                            "MSBUILDDISABLENODEREUSE", "1"
                            "DOTNET_CLI_USE_MSBUILD_SERVER", "0"
                            "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
                        ]
                        @ spec.Environment.Set
                }
        }

let private split (value: string) =
    value.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    |> List.ofArray

/// The project and its list of frameworks, from what MSBuild writes.
let private parse (path: string) (json: string) : Result<Project * string list, string> =
    try
        use document = JsonDocument.Parse json
        let properties = document.RootElement.GetProperty "Properties"

        let property (name: string) =
            properties.GetProperty(name).GetString().Trim()

        let compile = document.RootElement.GetProperty("Items").GetProperty "Compile"

        Ok(
            {
                Path = path
                TargetFramework = property "TargetFramework"
                Defines = split (property "DefineConstants")
                Files =
                    [
                        for item in compile.EnumerateArray() -> item.GetProperty("FullPath").GetString()
                    ]
            },
            split (property "TargetFrameworks")
        )
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? KeyNotFoundException -> Error "MSBuild gave no data of the project"

let private evaluate (path: string) (framework: string option) =
    async {
        let forFramework =
            match framework with
            // Without a framework of its own, a project with several of them has no such targets.
            | None -> []
            // The targets add the symbols of the framework, such as NET8_0_OR_GREATER.
            | Some framework ->
                [
                    $"-property:TargetFramework={framework}"
                    "-target:GenerateTargetFrameworkDefineConstants,AddImplicitDefineConstants"
                ]

        let! result =
            dotnet
                (Path.GetDirectoryName path)
                (TimeSpan.FromMinutes 2.0)
                ([ "msbuild"; path; "-nologo" ]
                 @ forFramework
                 @ [
                     "-getItem:Compile"
                     "-getProperty:TargetFramework,TargetFrameworks,DefineConstants"
                 ])

        return
            match result with
            | Error e -> Error(Process.describe e)
            | Ok result when result.ExitCode <> 0 ->
                (result.StdErr + "\n" + result.StdOut).Trim()
                |> Text.splitLines
                |> List.tryHead
                |> Option.defaultValue $"exit code {result.ExitCode}"
                |> Error
            | Ok result -> parse path result.StdOut
    }

/// Reads a project. Of several frameworks, the first is used.
let read (path: string) : Async<Result<Project, string>> =
    async {
        let! first = evaluate path None

        let framework =
            first
            |> Result.bind (fun (project, frameworks) ->
                match project.TargetFramework, frameworks with
                | "", [] -> Error "it has no TargetFramework"
                | "", framework :: _
                | framework, _ -> Ok framework)

        let! project =
            match framework with
            | Error reason -> async.Return(Error reason)
            | Ok framework -> evaluate path (Some framework)

        return
            project
            |> Result.map fst
            |> Result.mapError (fun reason -> $"cannot read {Path.GetFileName path}: {reason}")
    }
