/// The documents say what the tool does.
module AgentGates.FsMutate.Tests.DocsTests

open System
open System.IO
open System.Text.RegularExpressions
open System.Threading
open Expecto
open AgentGates.FsMutate

let private root =
    let rec find (directory: string) =
        if File.Exists(Path.Combine(directory, "agent-gates.sln")) then
            directory
        else
            find (Path.GetDirectoryName directory)

    find AppContext.BaseDirectory

let private read (name: string) =
    File.ReadAllText(Path.Combine(root, name)).ReplaceLineEndings "\n"

let private document = lazy (read "docs/fsmutate.md")

let private optionsIn (text: string) =
    Regex.Matches(text, @"(?<![\w-])--[a-z][a-z-]*") |> Seq.map _.Value |> Set.ofSeq

/// The options that the tool has.
let private options =
    lazy
        (use out = new StringWriter()
         use err = new StringWriter()

         Cli.runIn { Directory = Error "" } root CancellationToken.None out err [| "--help" |]
         |> ignore

         let usage = out.ToString()
         let start = usage.IndexOf "OPTIONS:"
         Expect.isGreaterThan start 0 "the first part of the help lists the options"
         optionsIn (usage.Substring(0, start)) - set [ "--help" ])

/// The first columns of the table with a heading.
let private table (heading: string) =
    let lines = document.Value.Split '\n' |> List.ofArray

    lines
    |> List.skipWhile (fun line -> not (line.StartsWith $"| {heading} |"))
    |> List.skip 2
    |> List.takeWhile _.StartsWith("|")
    |> List.map (fun line ->
        // A `|` in the text has a '\\' before it.
        Regex.Split(line, @"(?<!\\)\|")
        |> Array.map _.Trim()
        |> List.ofArray
        |> List.tail)

[<Tests>]
let tests =
    testList
        "Documents"
        [
            testCase "commands have only options that the tool has"
            <| fun () ->
                let commands =
                    [
                        for text in [ document.Value; read "README.md" ] do
                            for found in Regex.Matches(text, @"dotnet fsmutate\b([^\n`]*)") do
                                found.Value
                    ]

                Expect.isGreaterThan commands.Length 4 "there are some"

                for command in commands do
                    Expect.isEmpty (optionsIn command - options.Value) command

            testCase "every option is in the table, and no other"
            <| fun () ->
                let documented =
                    table "Option" |> List.map (fun row -> row.Head |> optionsIn) |> Set.unionMany

                Expect.equal documented options.Value "options"

            testCase "every mutator is in the table, with its default"
            <| fun () ->
                Expect.equal
                    (table "Id" |> List.map (fun row -> row[0].Trim '`', row[1]))
                    (Mutators.all |> List.map (fun m -> m.Id, (if m.IsDefault then "on" else "off")))
                    "mutators"
        ]
