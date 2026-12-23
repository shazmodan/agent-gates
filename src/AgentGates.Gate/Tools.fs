/// The .NET tools that steps need.
module AgentGates.Gate.Tools

open System
open System.IO
open AgentGates.Core
open AgentGates.Core.Process

/// A tool that `dotnet <Command>` runs.
type Tool =
    {
        Command: string
        Package: string
        /// The option that only shows something.
        Probe: string
        /// More options that installing it needs.
        InstallOptions: string
    }

let changeGuard =
    {
        Command = "change-guard"
        Package = "AgentGates.ChangeGuard"
        Probe = "--version"
        InstallOptions = ""
    }

let fantomas =
    {
        Command = "fantomas"
        Package = "fantomas"
        Probe = "--version"
        InstallOptions = ""
    }

/// Analyzers only load in a tool with the same version of their SDK.
let fsharpAnalyzersVersion = "0.43.1"

let fsharpAnalyzers =
    {
        Command = "fsharp-analyzers"
        Package = "fsharp-analyzers"
        // It has no option for its version.
        Probe = "--help"
        InstallOptions = $" --version {fsharpAnalyzersVersion}"
    }

let sightlines =
    {
        Command = "sightlines"
        Package = "Sightlines"
        Probe = "--version"
        // It is not on nuget.org: a package with this name there would be of somebody else.
        InstallOptions = " --source <directory with its package>"
    }

let fsmutate =
    {
        Command = "fsmutate"
        Package = "AgentGates.FsMutate"
        Probe = "--version"
        InstallOptions = ""
    }

let stryker =
    {
        Command = "stryker"
        Package = "dotnet-stryker"
        // Its option --version is the version of the project.
        Probe = "--help"
        InstallOptions = ""
    }

/// Whether a tool can be used.
type State =
    | Available
    /// With the commands that install it.
    | Missing of install: string list
    | Broken of reason: string

/// The commands that install a tool for the repository.
let installCommands (root: string) (tool: Tool) : string list =
    let hasManifest =
        [ "dotnet-tools.json"; ".config/dotnet-tools.json" ]
        |> List.exists (fun path -> File.Exists(Path.Combine(root, path)))

    [
        if not hasManifest then
            "dotnet new tool-manifest"

        $"dotnet tool install {tool.Package}{tool.InstallOptions}"
    ]

/// Starts a tool to see whether it is there.
let find (root: string) (tool: Tool) : Async<State> =
    async {
        let! result =
            Process.run
                { Process.spec "dotnet" [ tool.Command; tool.Probe ] root with
                    Timeout = TimeSpan.FromMinutes 1.0
                }

        return
            match result with
            | Error e -> Broken(Process.describe e)
            | Ok result when result.ExitCode = 0 -> Available
            | Ok result when (result.StdOut + result.StdErr).Contains("dotnet tool restore", StringComparison.Ordinal) ->
                Missing [ "dotnet tool restore" ]
            | Ok result when Step.isMissingTool tool.Command result -> Missing(installCommands root tool)
            | Ok result -> Broken $"`dotnet {tool.Command} {tool.Probe}` ended with exit code {result.ExitCode}"
    }
