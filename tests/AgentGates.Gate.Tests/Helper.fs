/// Small programs for steps, which are the same on every system: this assembly, started with other arguments.
module AgentGates.Gate.Tests.Helper

open System
open System.Diagnostics
open System.IO
open System.Threading

let private assembly = Reflection.Assembly.GetExecutingAssembly().Location

/// The program and arguments that start a small program.
let command (args: string list) : string * string list = "dotnet", [ assembly; "helper" ] @ args

/// The small programs.
let main (args: string list) : int =
    match args with
    | [ "copy"; source; target; exitCode ] ->
        File.Copy(source, target)
        int exitCode
    | [ "print"; text; exitCode ] ->
        Console.Error.WriteLine text
        int exitCode
    // Stands in for `dotnet list package`, with the arguments that it gets.
    | "show" :: source :: exitCode :: "list" :: _ ->
        Console.Out.Write(
            File.ReadAllText(source).Replace("{root}", Directory.GetCurrentDirectory().Replace('\\', '/'))
        )

        int exitCode
    // Stands in for change-guard, with the arguments that it gets.
    | "guard" :: source :: exitCode :: rest ->
        let output = rest |> List.skipWhile ((<>) "--output")

        if source <> "" then
            File.Copy(source, output[1])

        int exitCode
    // Stands in for fsharp-analyzers, with the arguments that it gets.
    | "analyze" :: mode :: rest ->
        let valuesOf option =
            rest
            |> List.skipWhile ((<>) option)
            |> List.skip 1
            |> List.takeWhile (fun argument -> not (argument.StartsWith "--"))

        let root = (valuesOf "--code-root").Head

        let results =
            [
                for project in valuesOf "--project" do
                    for file in Directory.GetFiles(Path.GetDirectoryName project, "*.fs") do
                        for index, line in Seq.indexed (File.ReadLines file) do
                            let parts = line.Split ' '

                            if parts.Length = 4 && line.StartsWith "// FCC001 " then
                                let name, value = parts[2], parts[3]
                                let uri = Path.GetRelativePath(root, file).Replace('\\', '/')

                                let message =
                                    $"Cognitive complexity of '{name}' is {value} (limit 6). Top contributors: +{value} if at line {index}"

                                let level = if mode = "error" then "error" else "warning"

                                $"{{ \"ruleId\": \"FCC001\", \"level\": \"{level}\", \"message\": {{ \"text\": \"{message}\" }}, \"locations\": [ {{ \"physicalLocation\": {{ \"artifactLocation\": {{ \"uri\": \"{uri}\" }}, \"region\": {{ \"startLine\": {index + 1} }} }} }} ] }}"
            ]
            |> String.concat ", "

        let isSuccessful = if mode = "incomplete" then "false" else "true"

        let sarif =
            $"{{ \"version\": \"2.1.0\", \"runs\": [ {{ \"tool\": {{ \"driver\": {{ \"name\": \"Ionide.Analyzers.Cli\" }} }}, \"invocations\": [ {{ \"executionSuccessful\": {isSuccessful} }} ], \"results\": [ {results} ] }} ] }}"

        match mode with
        | "missing" ->
            Console.Error.WriteLine "dotnet-fsharp-analyzers does not exist."
            1
        | "nothing" -> 127
        // It logs this, and ends as if nothing happened.
        | "unwritten" ->
            Console.Out.WriteLine "[10:00:00.000] [FSharp.Analyzers.Cli] error: Could not write sarif to x"
            File.WriteAllText((valuesOf "--report").Head, sarif)
            0
        | "unknown" ->
            File.WriteAllText((valuesOf "--report").Head, sarif.Replace("Cognitive complexity of", "Complexity of"))
            0
        | _ ->
            File.WriteAllText((valuesOf "--report").Head, sarif)
            if mode = "ok" || mode = "incomplete" then 0 else 127
    | [ "sleep" ] ->
        Thread.Sleep(TimeSpan.FromMinutes 2.0)
        0
    | [ "sleep-with-child"; file ] ->
        let psi = ProcessStartInfo("dotnet", UseShellExecute = false)
        [ assembly; "helper"; "sleep" ] |> List.iter psi.ArgumentList.Add
        use child = Process.Start psi
        File.WriteAllText(file, string child.Id)
        child.WaitForExit()
        0
    | _ ->
        Console.Error.WriteLine "unknown helper"
        3
