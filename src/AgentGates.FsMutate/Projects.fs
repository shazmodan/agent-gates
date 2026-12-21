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

/// A project with tests, after it was built.
type TestProject =
    {
        Path: string
        TargetFramework: string
        /// What the build made.
        Assembly: string
        /// Whether the assembly is a program that runs its Expecto tests itself.
        IsExpectoProgram: bool
    }

/// Runs `dotnet` in the copy, with more variables of the environment. Its processes end with it.
let dotnetWith (variables: (string * string) list) (directory: string) (timeout: TimeSpan) (args: string list) =
    let spec = Process.spec "dotnet" args directory

    Process.run
        { spec with
            Timeout = timeout
            Environment =
                { spec.Environment with
                    // Those of a run that this one is a part of.
                    RemovePrefixes = [ "FSMUTATE_" ]
                    Set =
                        [
                            "MSBUILDDISABLENODEREUSE", "1"
                            "DOTNET_CLI_USE_MSBUILD_SERVER", "0"
                            "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
                        ]
                        @ variables
                }
        }

/// Runs `dotnet` in the copy.
let dotnet directory timeout args = dotnetWith [] directory timeout args

let private split (value: string) =
    value.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    |> List.ofArray

/// What MSBuild knows of a project.
type private Evaluated =
    {
        Property: string -> string
        /// A field of all items of a kind.
        Items: string -> string -> string list
    }

let private parse (json: string) : Result<Evaluated, string> =
    try
        use document = JsonDocument.Parse json
        // It lives longer than the document.
        let root = document.RootElement.Clone()

        Ok
            {
                Property = fun name -> root.GetProperty("Properties").GetProperty(name).GetString().Trim()
                Items =
                    fun kind field ->
                        [
                            for item in root.GetProperty("Items").GetProperty(kind).EnumerateArray() ->
                                item.GetProperty(field).GetString()
                        ]
            }
    with
    | :? JsonException
    | :? InvalidOperationException -> Error "MSBuild gave no data of the project"

let private evaluate (path: string) (framework: string option) (items: string) (properties: string) =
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
                 @ [ $"-getItem:{items}"; $"-getProperty:{properties}" ])

        return
            match result with
            | Error e -> Error(Process.describe e)
            | Ok result when result.ExitCode <> 0 ->
                (result.StdErr + "\n" + result.StdOut).Trim()
                |> Text.splitLines
                |> List.tryHead
                |> Option.defaultValue $"exit code {result.ExitCode}"
                |> Error
            | Ok result -> parse result.StdOut
    }

/// Reads a project for its framework, or for the first of several.
let private readWith (path: string) (items: string) (properties: string) (make: Evaluated -> 'a) =
    async {
        let! first = evaluate path None items "TargetFramework,TargetFrameworks"

        let framework =
            first
            |> Result.bind (fun project ->
                match project.Property "TargetFramework", split (project.Property "TargetFrameworks") with
                | "", [] -> Error "it has no TargetFramework"
                | "", framework :: _
                | framework, _ -> Ok framework)

        let! project =
            match framework with
            | Error reason -> async.Return(Error reason)
            | Ok framework -> evaluate path (Some framework) items $"TargetFramework,{properties}"

        return
            try
                project |> Result.map make
            with
            | :? InvalidOperationException
            | :? KeyNotFoundException -> Error "MSBuild gave no data of the project"
            |> Result.mapError (fun reason -> $"cannot read {Path.GetFileName path}: {reason}")
    }

let read (path: string) : Async<Result<Project, string>> =
    readWith path "Compile" "DefineConstants" (fun project ->
        {
            Path = path
            TargetFramework = project.Property "TargetFramework"
            Defines = split (project.Property "DefineConstants")
            Files = project.Items "Compile" "FullPath"
        })

/// Refuses what the build made when it is not a file in the copy. The tests run in its directory, and must not do so
/// in the one where fsmutate was started.
let checkAssembly (copy: string) (project: TestProject) : Result<TestProject, string> =
    let isInCopy =
        Path.IsPathFullyQualified project.Assembly
        && Paths.toRepoPath copy project.Assembly
           |> Result.bind (Paths.resolveWithin copy)
           |> Result.isOk

    if isInCopy && File.Exists project.Assembly then
        Ok project
    else
        Error $"{Path.GetFileName project.Path} makes no file in the repository: its TargetPath is '{project.Assembly}'"

let private readTestProject (path: string) : Async<Result<TestProject, string>> =
    readWith path "PackageReference" "TargetPath,OutputType,GenerateProgramFile" (fun project ->
        let isTrue name =
            (project.Property name).Equals("true", StringComparison.OrdinalIgnoreCase)

        {
            Path = path
            TargetFramework = project.Property "TargetFramework"
            Assembly = project.Property "TargetPath"
            IsExpectoProgram =
                (project.Property "OutputType").Equals("Exe", StringComparison.OrdinalIgnoreCase)
                && project.Items "PackageReference" "Identity"
                   |> List.exists (fun name -> name.Equals("Expecto", StringComparison.OrdinalIgnoreCase))
                // The program that Microsoft.NET.Test.Sdk makes runs no tests.
                && not (isTrue "GenerateProgramFile")
        })

/// Reads a project with tests in the copy, which was built. What packages set is known only after a restore.
let readTests (copy: string) (path: string) : Async<Result<TestProject, string>> =
    async {
        let! project = readTestProject path
        return project |> Result.bind (checkAssembly copy)
    }
