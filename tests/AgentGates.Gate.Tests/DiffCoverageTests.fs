/// Coverage of the changed lines.
module AgentGates.Gate.Tests.DiffCoverageTests

open System
open Expecto
open FsCheck
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.DiffCoverage

let private change path status lines : Diff.FileChange =
    {
        Path = path
        Status = status
        AddedLines = set lines
        RemovedLines = Set.empty
        IsBinary = false
    }

let private modified path lines = change path Diff.Modified lines

let private changes files = Classify.changesOf false files []

/// A Cobertura report, as coverlet writes it: each line is there twice.
let private report (sources: string list) (classes: (string * (int * int) list) list) =
    let sources =
        sources |> List.map (fun s -> $"<source>{s}</source>") |> String.concat ""

    let classes =
        classes
        |> List.map (fun (file, lines) ->
            let lines =
                lines
                |> List.map (fun (line, hits) -> $"<line number=\"{line}\" hits=\"{hits}\" branch=\"False\" />")
                |> String.concat ""

            $"<class name=\"C\" filename=\"{file}\"><methods><method name=\"M\"><lines>{lines}</lines></method></methods><lines>{lines}</lines></class>")
        |> String.concat ""

    $"<?xml version=\"1.0\"?><coverage version=\"1.9\"><sources>{sources}</sources><packages><package name=\"p\"><classes>{classes}</classes></package></packages></coverage>"

/// The repository is at /r.
let private place (path: string) =
    if path.StartsWith("/r/", StringComparison.Ordinal) then
        Some(path.Substring 3)
    elif path.StartsWith("C:/r/", StringComparison.Ordinal) then
        Some(path.Substring 5)
    elif path.StartsWith '/' || path.Contains ':' then
        None
    else
        Some path

let private collect texts =
    let collector = Collector(place, (fun _ -> true))
    texts |> List.iter (fun text -> Expect.isOk (collector.Add text) "a report")
    collector.Result

let private messages threshold result =
    toFindings threshold result
    |> List.map (fun f -> f.RuleId, f.Severity, f.Message)

[<Tests>]
let tests =
    testList
        "Diff coverage"
        [
            testCase "paths in a report"
            <| fun () ->
                for sources, file in
                    [
                        [ "/" ], "r/src/A.cs"
                        [ "/r/" ], "src/A.cs"
                        [ "/r/src" ], "A.cs"
                        [ "C:\\" ], "r\\src\\A.cs"
                        [ "C:\\r" ], "src\\A.cs"
                        [ "D:\\x\\"; "C:\\r\\" ], "src\\A.cs"
                        [ "/other" ], "C:\\r\\src\\A.cs"
                        [ "/other" ], "/r/src/A.cs"
                        [], "src/A.cs"
                    ] do
                    Expect.equal
                        (collect [ report sources [ file, [ 3, 1 ] ] ])
                        (Map [ "src/A.cs", Map [ 3, true ] ])
                        $"{sources} {file}"

                Expect.isEmpty (collect [ report [ "/other" ] [ "A.cs", [ 3, 1 ] ] ]) "not in the repository"

            testCase "a name that can be two files is an error, also when only one of them is wanted"
            <| fun () ->
                let collector = Collector(place, (fun path -> path = "a/X.cs"))
                Expect.isError (collector.Add(report [ "/r/a"; "/r/b" ] [ "X.cs", [ 1, 1 ] ])) "refused"

            testCase "a line is covered when one report says so"
            <| fun () ->
                let a = report [ "/r" ] [ "A.cs", [ 1, 0; 2, 5; 3, 0 ]; "A.cs", [ 4, 1 ] ]
                let b = report [ "/r" ] [ "A.cs", [ 1, 1; 2, 0; 3, 0 ] ]

                Expect.equal (collect [ a; b ]) (Map [ "A.cs", Map [ 1, true; 2, true; 3, false; 4, true ] ]) "lines"

            testCase "the coverage of all test steps counts"
            <| fun () ->
                let step: Config.Step =
                    {
                        Id = "cover"
                        Work = Config.Builtin Config.DiffCoverage
                        Args = []
                        Modes = Set.empty
                        DependsOn = []
                        Timeout = TimeSpan.FromMinutes 1.0
                        Threshold = None
                    }

                let run coverages =
                    TestStep.diffCoverage
                        (changes [ modified "A.cs" [ 1..3 ]; modified "B.cs" [ 1 ] ])
                        100
                        coverages
                        step

                let a = Map [ "A.cs", Map [ 1, true; 2, false ] ]
                let b = Map [ "A.cs", Map [ 1, false; 2, true; 3, true ]; "B.cs", Map [ 1, true ] ]
                Expect.isEmpty (run [ Ok a; Ok b ]).Findings "each line is in one of them"
                Expect.isNonEmpty (run [ Ok a ]).Findings "not in the first"

                for coverages in [ []; [ Ok b; Error "no" ]; [ Error "no"; Ok b ] ] do
                    match (run coverages).Outcome with
                    | Step.Failed _ -> ()
                    | other -> failtest $"{other}"

            testCase "what is no report is an error"
            <| fun () ->
                for text in
                    [
                        "x"
                        "<a />"
                        (report [ "/r" ] [ "A.cs", [ 1, 1 ] ]).Replace("hits=\"1\"", "hits=\"x\"")
                        (report [ "/r" ] [ "A.cs", [ 1, 1 ] ]).Replace("number=\"1\"", "")
                    ] do
                    Expect.isError (Collector(place, (fun _ -> true)).Add text) text

            testCase "only added lines that can be covered count"
            <| fun () ->
                let coverage =
                    Map
                        [
                            "A.cs", Map [ 1, false; 5, true; 6, false; 9, false ]
                            "Old.cs", Map [ 1, false ]
                            "New.cs", Map [ 2, true ]
                        ]

                let result =
                    compute
                        (changes
                            [
                                // 4 is a comment, and 1 and 9 were there before.
                                modified "A.cs" [ 4; 5; 6 ]
                                change "New.cs" Diff.Added []
                                modified "Comments.cs" [ 1 ]
                                modified "README.md" [ 1 ]
                                change "Gone.cs" Diff.Deleted []
                            ])
                        coverage

                Expect.equal (result.Covered, result.Coverable) (2, 3) "lines"

                Expect.equal
                    result.Files
                    [
                        {
                            Path = "A.cs"
                            Coverable = 2
                            Uncovered = [ 6 ]
                        }
                        {
                            Path = "New.cs"
                            Coverable = 1
                            Uncovered = []
                        }
                    ]
                    "files"

                Expect.equal result.WithoutData [ "Comments.cs" ] "without data"

            testCase "a name in another case is the same file where the system says so"
            <| fun () ->
                let changes = Classify.changesOf true [ modified "src/A.cs" [ 1 ] ] []
                let result = compute changes (Map [ "SRC/a.cs", Map [ 1, true ] ])
                Expect.equal (result.Coverable, result.WithoutData) (1, []) "found"

            testCase "79.9 % is below 80 %, and 80 % is not"
            <| fun () ->
                let withCovered covered =
                    compute
                        (changes [ modified "A.cs" [ 1..1000 ] ])
                        (Map [ "A.cs", Map [ for line in 1..1000 -> line, line <= covered ] ])

                Expect.equal
                    (messages 80 (withCovered 799))
                    [
                        "GATE030",
                        Severity.Error,
                        "tests run 79.9 % of the changed lines (799 of 1000), and 80 % are needed; not run: A.cs: 800-1000"
                    ]
                    "below"

                Expect.isEmpty (messages 80 (withCovered 800)) "enough"

            testCase "a share just below the threshold does not look like it"
            <| fun () ->
                let result =
                    {
                        Files =
                            [
                                {
                                    Path = "A.cs"
                                    Coverable = 100_000
                                    Uncovered = [ 1..20_001 ]
                                }
                            ]
                        WithoutData = []
                    }

                let _, _, message = (messages 80 result)[0]
                Expect.stringContains message "79.9 %" "rounded down"

            testCase "no line that can be covered is enough, and files without data are notes"
            <| fun () ->
                let result = compute (changes [ modified "A.fs" [ 1 ] ]) Map.empty

                Expect.equal
                    (toFindings 80 result
                     |> List.map (fun f -> f.RuleId, f.Severity, f.Location.Value.Path))
                    [ "GATE031", Severity.Note, "A.fs" ]
                    "a note"

            testCase "the message has at most ten files, the worst first"
            <| fun () ->
                let result =
                    {
                        Files =
                            [
                                for i in 1..12 ->
                                    {
                                        Path = $"F{i:D2}.cs"
                                        Coverable = i
                                        Uncovered = [ 1..i ]
                                    }
                            ]
                        WithoutData = []
                    }

                let _, _, message = (messages 1 result)[0]
                Expect.stringContains message "not run: F12.cs: 1-12; F11.cs: 1-11; " "order"
                Expect.stringEnds message "F03.cs: 1-3; and 2 more files" "end"

            testCase "ranges"
            <| fun () ->
                Expect.equal (ranges [ 51; 42; 43; 44; 45; 46; 47 ]) [ "42-47"; "51" ] "collapsed"
                Expect.isEmpty (ranges []) "none"

            // The reference looks at every line on its own.
            testPropertyWithConfig
                { FsCheckConfig.defaultConfig with
                    maxTest = 500
                }
                "the share is that of a simple reference"
            <| fun (files: (PositiveInt list * (PositiveInt * NonNegativeInt) list) list) (threshold: byte) ->
                let threshold = int threshold % 101

                let files =
                    files
                    |> List.mapi (fun i (added, lines) ->
                        $"F{i}.cs",
                        added |> List.map (fun line -> line.Get),
                        lines |> List.map (fun (line, hits) -> line.Get, hits.Get))

                let result =
                    [ report [ "/r" ] (files |> List.map (fun (path, _, lines) -> path, lines)) ]
                    |> collect
                    |> compute (changes (files |> List.map (fun (path, added, _) -> modified path added)))

                let mutable coverable = 0
                let mutable covered = 0

                for _, added, lines in files do
                    for line in 1..1000 do
                        if List.contains line added && lines |> List.exists (fun (n, _) -> n = line) then
                            coverable <- coverable + 1

                            if lines |> List.exists (fun (n, hits) -> n = line && hits > 0) then
                                covered <- covered + 1

                Expect.equal (result.Covered, result.Coverable) (covered, coverable) "lines"

                let fails =
                    coverable > 0
                    && float covered / float coverable * 100.0 < float threshold - 1e-9

                Expect.equal
                    (toFindings threshold result |> List.exists (fun f -> f.RuleId = "GATE030"))
                    fails
                    "below the threshold"
        ]
