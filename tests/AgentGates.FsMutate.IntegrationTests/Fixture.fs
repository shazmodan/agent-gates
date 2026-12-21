/// Copies of the fixture Calc, and programs that run there.
module AgentGates.FsMutate.IntegrationTests.Fixture

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.TestSupport.FixtureRepo

let private repository =
    let rec find (directory: DirectoryInfo) =
        if isNull directory then
            failwith "agent-gates.sln is not above the tests"
        elif File.Exists(Path.Combine(directory.FullName, "agent-gates.sln")) then
            directory.FullName
        else
            find directory.Parent

    find (DirectoryInfo AppContext.BaseDirectory)

/// Runs `dotnet` with variables of the environment, and gives its exit code and output.
let dotnet (directory: string) (variables: (string * string) list) (args: string list) : int * string =
    let spec = Process.spec "dotnet" args directory

    let result =
        Process.run
            { spec with
                Timeout = TimeSpan.FromMinutes 5.0
                Environment =
                    { spec.Environment with
                        Set =
                            [ "MSBUILDDISABLENODEREUSE", "1"; "DOTNET_CLI_USE_MSBUILD_SERVER", "0" ]
                            @ variables
                            @ spec.Environment.Set
                    }
            }
        |> Async.RunSynchronously

    match result with
    | Ok result -> result.ExitCode, result.StdOut + result.StdErr
    | Error e -> failtest (Process.describe e)

/// The files of the fixture, with their paths from its top.
let files: (string * string) list =
    let source = Path.Combine(repository, "tests", "fixtures", "Calc")

    [
        for file in Directory.GetFiles(source, "*", SearchOption.AllDirectories) do
            let path = Path.GetRelativePath(source, file).Replace('\\', '/')
            let parts = path.Split '/'

            if not (Array.contains "bin" parts || Array.contains "obj" parts) then
                path, File.ReadAllText file

        // The same SDK as here.
        "global.json", File.ReadAllText(Path.Combine(repository, "global.json"))
        ".gitignore", "bin/\nobj/\n"
    ]

/// Calls `work` with the directory of a copy, which is removed afterwards.
let withCalc (work: string -> 'a) : 'a =
    let directory = tempDirectory "agent-gates-calc"

    try
        for path, text in files do
            let target = Path.Combine(directory, path)
            Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
            File.WriteAllText(target, text)

        work directory
    finally
        deleteTreeWithRetry directory
