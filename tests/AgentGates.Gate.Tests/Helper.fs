/// Small programs for steps, which are the same on every system: this assembly, started with other arguments.
module AgentGates.Gate.Tests.Helper

open System
open System.Diagnostics
open System.IO
open System.Text.Json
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

        if mode = "crash" then
            Console.Out.WriteLine "the reason"

        // One can be there for the build only.
        let filesOf (project: string) =
            Directory.GetFiles(Path.GetDirectoryName project, "*.fs")
            |> Array.filter (fun file -> not ((File.ReadAllText file).Contains "// only for the build"))

        let results =
            [
                if mode <> "silent" && Environment.GetEnvironmentVariable "FCC_REPORT_FILES" = "1" then
                    for file in valuesOf "--project" |> Seq.collect filesOf do
                        let text = $"Analyzed file: {file}"

                        // It writes the messages too.
                        for _ in 1..50 do
                            Console.Out.WriteLine $"{file}(1,1): Info FCC100 : {text}"

                        let message = JsonSerializer.Serialize text
                        $"{{ \"ruleId\": \"FCC100\", \"level\": \"note\", \"message\": {{ \"text\": {message} }} }}"

                for project in valuesOf "--project" do
                    for file in filesOf project do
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
        | "forged" ->
            File.WriteAllText((valuesOf "--report").Head, sarif.Replace("Analyzed file: ", "Seen: "))
            0
        | "unknown" ->
            File.WriteAllText((valuesOf "--report").Head, sarif.Replace("Cognitive complexity of", "Complexity of"))
            0
        | _ ->
            File.WriteAllText((valuesOf "--report").Head, sarif)

            if mode = "ok" || mode = "incomplete" || mode = "silent" then
                0
            else
                127
    // Stands in for Sightlines, with the arguments that it gets. A module is a file with its name in the first line,
    // and `// effect` in it when it has one.
    | "sightlines" :: mode :: log :: "analyze" :: solution :: rest ->
        let directory = Path.GetDirectoryName(Path.GetFullPath solution)

        let modules =
            Directory.GetFiles(directory, "*.fs", SearchOption.AllDirectories)
            |> Array.sort
            |> Array.map (fun file ->
                let text = File.ReadAllText file
                let name = (text.Split('\n')[0]).Trim().Replace("module ", "")

                let effect =
                    if text.Contains "// effect more" then "more"
                    elif text.Contains "// effect" then "effect"
                    else "pure"

                let path = Path.GetRelativePath(directory, file).Replace('\\', '/')
                $"{name}|{path}|{effect}")

        File.AppendAllText(log, "analyze\n")
        let output = (rest |> List.skipWhile ((<>) "-o"))[1]

        match mode with
        | "missing" ->
            Console.Error.WriteLine "dotnet-sightlines does not exist."
            1
        | "crash" -> 2
        | "stale"
        | "stale-failed" ->
            Console.Error.WriteLine "[  5.4s] The build failed; locating MSBuild to load what did build"
            // From the build, about another tool. It is also what `dotnet` says when Sightlines itself is missing.
            Console.Error.WriteLine "Run \"dotnet tool restore\" to make the \"other\" command available."
            Directory.CreateDirectory output |> ignore
            File.WriteAllText(Path.Combine(output, "sightlines.json"), JsonSerializer.Serialize modules)
            // Version 0.1.0 ends with 0 then, later ones with 1.
            if mode = "stale" then 0 else 1
        | _ ->
            Directory.CreateDirectory output |> ignore
            File.WriteAllText(Path.Combine(output, "sightlines.json"), JsonSerializer.Serialize modules)
            0
    | "sightlines" :: mode :: _ :: "diff" :: before :: now :: rest ->
        let valueOf option =
            rest |> List.skipWhile ((<>) option) |> List.tryItem 1

        let read (path: string) =
            JsonSerializer.Deserialize<string array>(File.ReadAllText path)
            |> List.ofArray
            |> List.map (fun line ->
                let parts = line.Split '|'
                parts[0], (parts[1], parts[2]))

        let before = Map.ofList (read before)

        let rules =
            valueOf "--config" |> Option.map File.ReadAllText |> Option.defaultValue ""

        let result rule level name path =
            $"{{ \"ruleId\": \"{rule}\", \"level\": \"{level}\", \"message\": {{ \"text\": \"{name} has an effect\" }}, \"partialFingerprints\": {{ \"sightlinesFingerprint/v1\": \"{rule}{name}\" }}, \"locations\": [ {{ \"physicalLocation\": {{ \"artifactLocation\": {{ \"uri\": \"{path}\", \"uriBaseId\": \"%%SRCROOT%%\" }} }} }} ] }}"

        let results =
            [
                for name, (path, effect) in read now do
                    if effect <> "pure" then
                        match before.TryFind name with
                        | Some(_, "pure") -> result "FP001" "warning" name path
                        | Some(_, "effect") when effect = "more" -> result "FP002" "note" name path
                        | Some _
                        | None -> ()

                        if rules.Contains $"\"{name}\"" then
                            result "FP013" "error" name path
            ]

        let all = String.concat ", " results

        File.WriteAllText(
            (valueOf "-o").Value,
            $"{{ \"version\": \"2.1.0\", \"runs\": [ {{ \"tool\": {{ \"driver\": {{ \"name\": \"sightlines\", \"rules\": [ {{ \"id\": \"FP001\" }}, {{ \"id\": \"FP030\" }} ] }} }}, \"results\": [ {all} ] }} ] }}"
        )

        if mode = "wrong-code" then 0
        elif all.Contains "FP013" then 1
        else 0
    // Stands in for fsmutate, with the arguments that it gets.
    | "mutate" :: mode :: log :: rest ->
        File.WriteAllLines(log, rest)
        let output = (rest |> List.skipWhile ((<>) "--output"))[1]

        let result rule level place =
            $"{{ \"ruleId\": \"{rule}\", \"level\": \"{level}\", \"message\": {{ \"text\": \"{rule} says so\" }}{place} }}"

        let placed =
            ", \"locations\": [ { \"physicalLocation\": { \"artifactLocation\": { \"uri\": \"src/A.fs\" }, \"region\": { \"startLine\": 1 } } } ]"

        let isLow = mode = "low" || mode = "wrong-code"

        let results =
            [
                if isLow then
                    result "FSM003" "error" ""

                result "FSM001" "warning" placed
                result "FSM002" "warning" placed
            ]
            |> String.concat ", "

        match mode with
        | "missing" ->
            Console.Error.WriteLine "dotnet-fsmutate does not exist."
            1
        | "crash" ->
            Console.Error.WriteLine "fsmutate: the tests do not pass"
            2
        | "nothing" -> 0
        | _ ->
            File.WriteAllText(
                output,
                $"{{ \"version\": \"2.1.0\", \"runs\": [ {{ \"tool\": {{ \"driver\": {{ \"name\": \"fsmutate\" }} }}, \"results\": [ {results} ] }} ] }}"
            )

            if mode = "low" || mode = "wrong-result" then 1 else 0
    // Stands in for Stryker: writes a report that is given, with the directory that it runs in.
    | "stryker" :: report :: exitCode :: log :: rest ->
        let valueOf option =
            (rest |> List.skipWhile ((<>) option))[1]

        File.WriteAllText(log, File.ReadAllText(valueOf "--config-file"))

        match exitCode with
        | "missing" ->
            Console.Error.WriteLine "dotnet-stryker does not exist."
            1
        | _ ->
            if report <> "" then
                let directory = Path.Combine(valueOf "--output", "reports")
                Directory.CreateDirectory directory |> ignore
                let here = JsonSerializer.Serialize(Directory.GetCurrentDirectory()).Trim '"'

                File.WriteAllText(
                    Path.Combine(directory, "stryker.json"),
                    File.ReadAllText(report).Replace("{here}", here)
                )

            int exitCode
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
