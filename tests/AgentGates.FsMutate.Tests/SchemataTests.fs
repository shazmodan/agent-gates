module AgentGates.FsMutate.Tests.SchemataTests

open System
open System.IO
open System.Threading
open Expecto
open AgentGates.FsMutate
open AgentGates.FsMutate.Model

let private mutant id line column endColumn original replacement : Mutant =
    {
        Id = id
        File = "A.fs"
        Span =
            {
                Line = line
                Column = column
                EndLine = line
                EndColumn = endColumn
            }
        Mutator = "m"
        Symbol = ""
        Original = original
        Replacement = replacement
        Status = Pending
    }

let private on id =
    $"(if global.FsMutateRuntime.Control.active {id} then ("

let private part (text: string) (line: int) (first, last) =
    let lines = text.Split '\n'
    lines[line - 1].Substring(first, last - first)

/// The sources of this repository, as code that nobody wrote for these tests.
let private ownSources =
    let rec find (directory: DirectoryInfo) =
        if File.Exists(Path.Combine(directory.FullName, "agent-gates.sln")) then
            directory.FullName
        else
            find directory.Parent

    let source = Path.Combine(find (DirectoryInfo AppContext.BaseDirectory), "src")

    [
        for project in [ "AgentGates.Core"; "AgentGates.FsMutate" ] do
            for file in Directory.GetFiles(Path.Combine(source, project), "*.fs") do
                Path.GetFileName file, File.ReadAllText file
    ]

[<Tests>]
let tests =
    testList
        "Schemata"
        [
            testCase "a file without mutants stays as it is"
            <| fun () ->
                for text in [ ""; "a"; "a\r\nb\n"; "a\rb" ] do
                    Expect.equal (Schemata.rewrite text []) (text, []) "the same"

            testCase "mutants next to each other and in each other"
            <| fun () ->
                let text = "module A\r\nlet a = 1 + 2, 3 + 4\r\nlet b = true\r\n"

                let mutants =
                    [
                        mutant 0 2 8 13 "1 + 2" "1 - 2"
                        mutant 1 2 8 9 "1" "9"
                        mutant 2 2 15 20 "3 + 4" "3 - 4"
                        mutant 3 3 8 12 "true" "false"
                        { mutant 4 3 8 12 "true" "" with
                            Status = CompileError
                        }
                    ]

                let result, placed = Schemata.rewrite text mutants

                Expect.equal
                    result
                    ("module A\r\nlet a = "
                     + on 0
                     + "1 - 2) else ("
                     + on 1
                     + "9) else (1)) + 2)), "
                     + on 2
                     + "3 - 4) else (3 + 4))\r\nlet b = "
                     + on 3
                     + "false) else (true))\r\n")
                    "the text"

                let parts =
                    placed
                    |> List.sortBy _.Id
                    |> List.map (fun p -> p.Id, part result p.Line p.Changed, (part result p.Line p.Whole).Length)

                Expect.equal
                    (parts |> List.map (fun (id, changed, _) -> id, changed))
                    [ 0, "1 - 2"; 1, "9"; 2, "3 - 4"; 3, "false" ]
                    "where they are"

                Expect.all
                    placed
                    (fun p ->
                        let whole = part result p.Line p.Whole
                        whole.StartsWith(on p.Id) && whole.EndsWith "))")
                    "with their switches"

            testCase "two mutants of the same expression"
            <| fun () ->
                let mutants = [ mutant 0 1 0 1 "a" "b"; mutant 1 1 0 1 "a" "c" ]

                Expect.equal
                    (Schemata.rewrite "a" mutants |> fst)
                    (on 0 + "b) else (" + on 1 + "c) else (a))))")
                    "one in the other"

            testCase "code of this repository can still be parsed"
            <| fun () ->
                for file, text in ownSources do
                    let mutants =
                        Expect.wantOk (Discover.run CancellationToken.None Mutators.all [] [ file, text ]) file

                    let rewritten, placed = Schemata.rewrite text mutants
                    let pending = mutants |> List.filter (fun m -> m.Status = Pending)
                    Expect.equal placed.Length pending.Length "all of them"

                    let again =
                        Expect.wantOk (Discover.run CancellationToken.None Mutators.all [] [ file, rewritten ]) file

                    Expect.isGreaterThanOrEqual again.Length pending.Length "still there"

            testCase "an error in the new text is of that mutant only"
            <| fun () ->
                let _, placed =
                    Schemata.rewrite "a + b" [ mutant 0 1 0 5 "a + b" "a - b"; mutant 1 1 0 1 "a" "c" ]

                let outer = placed |> List.find (fun p -> p.Id = 0)
                let inner = placed |> List.find (fun p -> p.Id = 1)
                let blame = Schemata.blame placed

                Expect.equal (blame [ 1, fst outer.Changed + 2 ]) (set [ 0 ]) "in the new text"

                Expect.equal
                    (blame [ 1, fst outer.Changed + 2; 1, snd inner.Whole - 3 ])
                    (set [ 0 ])
                    "the other one can be a consequence"

                Expect.equal (Schemata.doubtful placed (set [ 0; 1 ])) (set [ 1 ]) "the inner one gets another chance"
                Expect.equal (Schemata.doubtful placed (set [ 1 ])) Set.empty "not alone"
                Expect.equal (blame [ 1, snd inner.Whole - 3 ]) (set [ 1 ]) "in the original of the inner one"
                Expect.equal (blame [ 1, snd outer.Whole - 3 ]) (set [ 0 ]) "in that of the outer one"

            testCase "an error somewhere else is of the line, or of the file"
            <| fun () ->
                let _, placed =
                    Schemata.rewrite "let x = a\nlet y = b" [ mutant 0 1 8 9 "a" "c"; mutant 1 2 8 9 "b" "c" ]

                Expect.equal (Schemata.blame placed [ 2, 4 ]) (set [ 1 ]) "the line"
                Expect.equal (Schemata.blame placed [ 9, 0 ]) (set [ 0; 1 ]) "the file"
                Expect.equal (Schemata.blame [] [ 1, 0 ]) Set.empty "there are none"
        ]
