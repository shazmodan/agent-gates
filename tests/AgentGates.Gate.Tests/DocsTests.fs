/// The snippets in the documents, which people copy.
module AgentGates.Gate.Tests.DocsTests

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Argu
open Expecto
open AgentGates.Core
open AgentGates.Gate

let private root =
    let rec find (directory: string) =
        if File.Exists(Path.Combine(directory, "agent-gates.sln")) then
            directory
        else
            find (Path.GetDirectoryName directory)

    find AppContext.BaseDirectory

let private documents =
    [ "README.md"; "docs/agents.md"; "docs/gate.md"; "docs/configuration.md" ]
    |> List.map (fun name -> name, File.ReadAllText(Path.Combine(root, name)).ReplaceLineEndings "\n")

/// The code blocks: document, language and text.
let private blocks =
    [
        for name, text in documents do
            for found in
                Regex.Matches(text, "^```([a-z]*)\n(.*?)^```$", RegexOptions.Multiline ||| RegexOptions.Singleline) do
                name, found.Groups[1].Value, found.Groups[2].Value
    ]

let private json =
    blocks
    |> List.filter (fun (_, language, _) -> language = "json")
    |> List.map (fun (name, _, text) -> name, text)

/// The arguments of every `dotnet gate` in a text, up to what the shell or the sentence says next.
let private gateCommands (text: string) : string list list =
    Regex.Matches(text, @"dotnet gate\b([^\n`#;>&|""]*)")
    |> Seq.map (fun found ->
        found.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray)
    |> List.ofSeq

let private hookCommand =
    lazy
        (let settings =
            json
            |> List.map snd
            |> List.find (fun text -> text.Contains "\"Stop\"")
            |> JsonDocument.Parse

         let group = settings.RootElement.GetProperty("hooks").GetProperty("Stop")[0]
         let hook = group.GetProperty("hooks")[0]
         Expect.equal (hook.GetProperty("type").GetString()) "command" "type"
         Expect.isGreaterThan (hook.GetProperty("timeout").GetInt32()) 60 "timeout, in seconds"
         hook.GetProperty("command").GetString())

[<Tests>]
let tests =
    testList
        "Documents"
        [
            testCase "JSON is valid"
            <| fun () ->
                Expect.isGreaterThan json.Length 4 "there is some"

                for name, text in json do
                    try
                        use _ = JsonDocument.Parse text
                        ()
                    with :? JsonException as ex ->
                        failtest $"{name}: {ex.Message}"

            testCase "configurations of the gate are valid"
            <| fun () ->
                let configurations =
                    json |> List.filter (fun (_, text) -> text.Contains "\"steps\"")

                Expect.isNonEmpty configurations "there is one"

                for name, text in configurations do
                    Expect.isOk (Config.parse text) name

            testCase "commands have options that exist"
            <| fun () ->
                let parser = ArgumentParser.Create<Cli.Arguments>()

                let commands =
                    blocks
                    |> List.collect (fun (name, _, text) -> gateCommands text |> List.map (fun args -> name, args))

                Expect.isGreaterThan commands.Length 8 "there are some"

                for name, args in commands do
                    try
                        parser.ParseCommandLine(Array.ofList args) |> ignore
                    with :? ArguParseException as ex ->
                        failtest $"{name}: {args}: {ex.Message}"

            testCase "the hook runs the gate for an agent"
            <| fun () ->
                let args = gateCommands hookCommand.Value |> List.exactlyOne
                Expect.equal args [ "--fast"; "--format"; "agent" ] "the command"
                Expect.stringContains hookCommand.Value ">&2" "Claude gets the standard error"

            testCase "the hook only keeps the agent going when the gate fails"
            <| fun () ->
                // Not on every Windows system.
                match Process.resolveExecutable (Environment.GetEnvironmentVariable "PATH") "sh" with
                | None -> Expect.isTrue (OperatingSystem.IsWindows()) "every other system has it"
                | Some shell ->
                    for gate, expected in [ 0, 0; 1, 2; 2, 1 ] do
                        let command =
                            hookCommand.Value.Replace(
                                "dotnet gate --fast --format agent",
                                $"(echo report; exit {gate})"
                            )

                        // Not the real one, which would build this repository.
                        Expect.isFalse (command.Contains "dotnet gate") "replaced"

                        let result =
                            Process.run (Process.spec shell [ "-c"; command ] root)
                            |> Async.RunSynchronously

                        let result = Expect.wantOk result "it ran"
                        Expect.equal (result.ExitCode, result.StdOut) (expected, "") $"the gate ended with {gate}"
                        Expect.stringContains result.StdErr "report" "the report"

            testCase "every rule is in the list"
            <| fun () ->
                let gate = documents |> List.find (fun (name, _) -> name = "docs/gate.md") |> snd

                for id in Hints.ids do
                    let title = (Hints.rule id).ShortDescription.Value
                    Expect.isMatch gate $@"\[{id}\]\(gate-rules/{id}\.md\) \| [a-z ]+ \| {Regex.Escape title} \|" id
        ]
