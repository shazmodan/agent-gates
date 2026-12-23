/// The step that runs Stryker.NET. A small program stands in for it (see `Helper.main`), with reports as it writes them.
module AgentGates.Gate.Tests.StrykerTests

open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Gate
open AgentGates.TestSupport.FixtureRepo

let private config (more: string) =
    $"{{ \"steps\": [ {{ \"id\": \"mutants\", \"builtin\": \"stryker\", \"project\": \"src/A.csproj\", \"tests\": [ \"tests/T.csproj\" ]{more} }} ] }}"

let private oldCode = "class C\n{\n    bool Old(int a) => a > 1;\n}\n"

/// Line 4 is new.
let private newCode =
    "class C\n{\n    bool Old(int a) => a > 1;\n    bool New(int a) => a > 2;\n}\n"

/// A mutant of `a > <n>` on a line.
let private mutant (status: string) (reason: string) (line: int) =
    $"{{ \"status\": \"{status}\", \"statusReason\": \"{reason}\", \"mutatorName\": \"Equality mutation\", \"replacement\": \"a >= 2\", \"location\": {{ \"start\": {{ \"line\": {line}, \"column\": 24 }}, \"end\": {{ \"line\": {line}, \"column\": 29 }} }} }}"

let private reportOf (files: (string * string * string list) list) =
    let files =
        files
        |> List.map (fun (name, source, mutants) ->
            let all = String.concat ", " mutants
            $"\"{{here}}/{name}\": {{ \"source\": {JsonSerializer.Serialize source}, \"mutants\": [ {all} ] }}")
        |> String.concat ", "

    $"{{ \"projectRoot\": \"{{here}}\", \"files\": {{ {files} }} }}"

type private Result =
    {
        Code: int
        Output: string
        Regressions: (string * string * int) list
        Notes: int
        /// Files and lines that were not tested.
        LeftOut: (string * int) list
        /// What Stryker was told; None when it did not run.
        Told: string option
    }

let private gate (exitCode: string) (report: string) (config: string) (change: FixtureRepo -> unit) : Result =
    let directory = tempDirectory "agent-gates-stryker"

    try
        use repo =
            FixtureRepo.CreateFrom
                [
                    "gate.json", config
                    "src/A.csproj", "<Project />"
                    "src/C.cs", oldCode
                    "tests/T.csproj", "<Project />"
                    "tests/T.cs", "class T { }\n"
                ]

        change repo
        let log = Path.Combine(directory, "log.json")

        let reportFile =
            if report = "" then
                ""
            else
                let path = Path.Combine(directory, "report.json")
                File.WriteAllText(path, report)
                path

        use out = new StringWriter()
        use err = new StringWriter()

        let host: Cli.Host =
            {
                CacheDirectory = Error "nothing runs on the base"
                StepSummary = None
                Analyzers = FSharpAnalyzersStep.installed
                Sightlines = SightlinesStep.installed
                Fsmutate = FsmutateStep.installed
                Stryker = Helper.command [ "stryker"; reportFile; exitCode; log ]
            }

        let args = [| "--full"; "--since"; "HEAD"; "--format"; "agent" |]
        let code = Cli.runWith host repo.Root CancellationToken.None out err args
        Expect.equal (err.ToString()) "" "no tool error"
        let output = out.ToString()
        use parsed = JsonDocument.Parse output

        {
            Code = code
            Output = output
            Regressions =
                [
                    for item in parsed.RootElement.GetProperty("regressions").EnumerateArray() ->
                        let text (name: string) =
                            match item.TryGetProperty name with
                            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
                            | _ -> ""

                        let line =
                            match item.TryGetProperty "line" with
                            | true, value when value.ValueKind = JsonValueKind.Number -> value.GetInt32()
                            | _ -> 0

                        text "rule", text "file", line
                ]
            Notes = parsed.RootElement.GetProperty("counts").GetProperty("notes").GetInt32()
            LeftOut =
                match parsed.RootElement.TryGetProperty "leftOut" with
                | true, items ->
                    [
                        for item in items.EnumerateArray() ->
                            item.GetProperty("file").GetString(),
                            (match item.TryGetProperty "line" with
                             | true, line -> line.GetInt32()
                             | _ -> 0)
                    ]
                | _ -> []
            Told = if File.Exists log then Some(File.ReadAllText log) else None
        }
    finally
        deleteTreeWithRetry directory

let private withNew (repo: FixtureRepo) = repo.Write("src/C.cs", newCode)

/// The rules of a report for the file with the new line.
let private rules (mutants: string list) =
    let result = gate "0" (reportOf [ "C.cs", newCode, mutants ]) (config "") withNew
    result.Regressions |> List.map (fun (rule, _, _) -> rule)

let private stepTests =
    testList
        "Step"
        [
            testCase "a low score fails with all that no test notices"
            <| fun () ->
                let result =
                    gate
                        "0"
                        (reportOf
                            [
                                "C.cs",
                                newCode,
                                [ mutant "Survived" "" 4; mutant "NoCoverage" "" 4; mutant "Killed" "" 4 ]
                            ])
                        (config "")
                        withNew

                Expect.equal
                    (result.Code, result.Regressions)
                    (1, [ "STK003", "", 0; "STK001", "src/C.cs", 4; "STK002", "src/C.cs", 4 ])
                    result.Output

                Expect.stringContains result.Output "33.3 %" "the score"
                Expect.stringContains result.Output "`a > 2` becomes `a >= 2`" "the change"

            testCase "with a good score the survivors are for information"
            <| fun () ->
                let result =
                    gate
                        "0"
                        (reportOf [ "C.cs", newCode, [ mutant "Survived" "" 4; mutant "Killed" "" 4 ] ])
                        (config ", \"threshold\": 50")
                        withNew

                Expect.equal (result.Code, result.Regressions, result.Notes) (0, [], 1) result.Output

            testCase "mutants in old lines and other files do not count"
            <| fun () ->
                let result =
                    gate
                        "0"
                        (reportOf
                            [
                                "C.cs", newCode, [ mutant "Survived" "" 3; mutant "Killed" "" 4 ]
                                "Old.cs", oldCode, [ mutant "Survived" "" 3 ]
                            ])
                        (config "")
                        withNew

                Expect.equal (result.Code, result.Notes) (0, 0) result.Output

            testCase "what is ignored by Stryker itself does not count, and what the code hides does"
            <| fun () ->
                let ignoredBy reason = [ mutant "Ignored" reason 4 ]
                Expect.equal (rules (ignoredBy "Removed by block already covered filter")) [] "the block"
                Expect.equal (rules [ mutant "CompileError" "" 4 ]) [] "no code"

                for reason in
                    [
                        "Ignored via code comment."
                        "Removed by exclude from code coverage filter"
                        "A new way to hide code"
                        // The file was given to Stryker, so its pattern did not fit.
                        "Removed by mutate filter"
                    ] do
                    Expect.equal (rules (ignoredBy reason)) [ "STK003"; "STK004" ] reason

            testCase "a timeout was noticed"
            <| fun () -> Expect.equal (rules [ mutant "Timeout" "" 4 ]) [] "a test did not end"

            testCase "an expression on several lines changed when one of them did"
            <| fun () ->
                let long =
                    "{ \"status\": \"Survived\", \"replacement\": \"x\", \"location\": { \"start\": { \"line\": 3, \"column\": 1 }, \"end\": { \"line\": 5, \"column\": 2 } } }"

                Expect.equal (rules [ long ]) [ "STK003"; "STK001" ] "line 4 is in it"

            testCase "a comment cannot give the reason of Stryker itself"
            <| fun () ->
                let reason = "Removed by block already covered filter"

                let hidden =
                    newCode.Replace("    bool New", $"    // Stryker disable once all : {reason}\n    bool New")

                let result =
                    gate "0" (reportOf [ "C.cs", hidden, [ mutant "Ignored" reason 5 ] ]) (config "") (fun repo ->
                        repo.Write("src/C.cs", hidden))

                Expect.equal
                    (result.Regressions |> List.map (fun (rule, _, _) -> rule))
                    [ "STK003"; "STK004" ]
                    result.Output

            testCase "nothing in a file moves its code out of the change"
            <| fun () ->
                for name, before in
                    [
                        "more lines for the compiler than for git", "/*" + String.replicate 100 "\u2028" + "*/\n"
                        "a next line", "// a\u0085// b\n"
                        "a carriage return", "// a\r// b\n"
                        "a carriage return that a character nobody sees keeps from its line feed", "/*\r\u00ad\n*/\n"
                        "a directive after a mark that is no space", "\ufeff#line 5000\n"
                        "a directive after a control character", "\u001a # \u001a line 5000\n"
                        "a directive with a character in it that nobody sees", "#li\u200bne 5000\n"
                        "a directive after a line of its own", "// a\u2029#line 5000\n"
                    ] do
                    let moved = newCode.Replace("    bool New", before + "    bool New")

                    let result =
                        gate "0" (reportOf [ "C.cs", moved, [ mutant "Survived" "" 5000 ] ]) (config "") (fun repo ->
                            repo.Write("src/C.cs", moved))

                    Expect.equal (result.Regressions |> List.map (fun (rule, _, _) -> rule)) [ "STK003"; "STK001" ] name

            testCase "a file that git takes for binary counts as a whole"
            <| fun () ->
                let result =
                    gate "0" (reportOf [ "C.cs", newCode, [ mutant "Survived" "" 3 ] ]) (config "") (fun repo ->
                        repo.Write(".gitattributes", "*.cs -diff\n")
                        withNew repo)

                Expect.equal
                    (result.Regressions |> List.map (fun (rule, _, _) -> rule))
                    [ "STK003"; "STK001" ]
                    result.Output

            testCase "new code that the build leaves out is named"
            <| fun () ->
                let conditional (code: string) =
                    newCode.Replace("    bool New", code + "    bool New")

                let resultOf source mutants =
                    gate "0" (reportOf [ "C.cs", source, mutants ]) (config "") (fun repo ->
                        repo.Write("src/C.cs", source))

                let hidden = conditional "#if !DEBUG\n    bool Other(int a) => a > 2;\n#endif\n"
                let result = resultOf hidden [ mutant "Killed" "" 7 ]
                Expect.equal (result.Code, result.LeftOut) (0, [ "src/C.cs", 5 ]) result.Output
                let result = resultOf hidden [ mutant "Killed" "" 5; mutant "Killed" "" 7 ]
                Expect.equal (result.Code, result.LeftOut) (0, []) result.Output

            testCase "each branch without mutants is named, whatever else looks like a directive"
            <| fun () ->
                let other = "    bool Other(int a) => a > 2;\n"

                for name, code, line in
                    [
                        "the other branch", $"#if DEBUG\n{other}#else\n{other}#endif\n", 7
                        "one in another", $"#if DEBUG\n{other}#if NEVER\n{other}#endif\n#endif\n", 7
                        "after one in another", $"#if NEVER\n#if DEBUG\n#endif\n{other}#endif\n", 7
                        "an if in a comment", $"// #if\n#if NEVER\n{other}#endif\n", 6
                        "an end in a comment", $"#if NEVER\n// #endif\n{other}#endif\n", 6
                        "an if in a long comment", $"/*\n#if A\n*/\n#if NEVER\n{other}#endif\n", 8
                        "ends in a long comment",
                        $"#if DEBUG\n/*\n#endif\n*/\n#else\n#if A\n#endif\n{other}#endif\n",
                        11
                    ] do
                    let source = newCode.Replace("    bool New", code + "    bool New")

                    // One in the branch that is built, and one in the code after it.
                    let built = if code.StartsWith "#if DEBUG" then 5 else 3
                    let last = source.Split('\n').Length - 2

                    let result =
                        gate
                            "0"
                            (reportOf [ "C.cs", source, [ mutant "Killed" "" built; mutant "Killed" "" last ] ])
                            (config "")
                            (fun repo -> repo.Write("src/C.cs", source))

                    Expect.contains result.LeftOut ("src/C.cs", line) $"{name}: {result.Output}"

            testCase "without comparable lines a branch is named once, without saying that it was not tested"
            <| fun () ->
                let source =
                    newCode.Replace(
                        "    bool New",
                        "#line 9\n// a\u2028#if NEVER\n    bool X(int a) => a > 2;\n#else\n    bool Y(int a) => a > 2;\n#endif\n    bool New"
                    )

                let result =
                    gate "0" (reportOf [ "C.cs", source, [ mutant "Killed" "" 9 ] ]) (config "") (fun repo ->
                        repo.Write("src/C.cs", source))

                Expect.equal (result.Code, result.LeftOut) (0, [ "src/C.cs", 0 ]) result.Output
                Expect.stringContains result.Output "nothing tells whether" "not as a fact"

            testCase "a file beside other code cannot hide what the project compiles"
            <| fun () ->
                let survives = reportOf [ "../Shared/S.cs", oldCode, [ mutant "Survived" "" 3 ] ]

                let beside =
                    gate "0" survives (config "") (fun repo ->
                        repo.Write("Shared/S.cs", oldCode)
                        repo.Write("Shared/x.proj", "<Project />"))

                Expect.equal beside.Code 1 beside.Output

                let inTests =
                    gate
                        "0"
                        (reportOf [ "../tests/S.cs", oldCode, [ mutant "Survived" "" 3 ] ])
                        (config "")
                        (fun repo ->
                            repo.Write("tests/S.cs", oldCode)
                            repo.Write("src/A.csproj", "<Project><!-- with the file --></Project>"))

                Expect.equal inTests.Code 1 inTests.Output

            testCase "a shared file that says that a tool wrote it is named"
            <| fun () ->
                let result =
                    gate "0" (reportOf []) (config "") (fun repo ->
                        repo.Write("Shared/S.cs", "// <auto-generated/>\n" + oldCode)
                        repo.Write("other/O.cs", oldCode))

                Expect.equal (result.Code, result.LeftOut) (0, [ "Shared/S.cs", 0 ]) result.Output

            testCase "a report with much of the same is judged in time"
            <| fun () ->
                let source = "class C\n{\n// " + String.replicate 1_000_000 "#" + "\n}\n"

                let mutants =
                    List.init 5_000 (fun _ -> mutant "Ignored" "Removed by block already covered filter" 2)

                let clock = System.Diagnostics.Stopwatch.StartNew()

                let result =
                    gate "0" (reportOf [ "C.cs", source, mutants ]) (config "") (fun repo ->
                        repo.Write("src/C.cs", source))

                Expect.equal result.Code 0 result.Output
                Expect.isLessThan clock.Elapsed.TotalSeconds 20.0 "it does not grow with the square"

            testCase "code of the project from another directory counts too"
            <| fun () ->
                let shared =
                    gate
                        "0"
                        (reportOf [ "../Shared/S.cs", oldCode, [ mutant "Survived" "" 3 ] ])
                        (config "")
                        (fun repo -> repo.Write("Shared/S.cs", oldCode))

                Expect.equal shared.Regressions [ "STK003", "", 0; "STK001", "Shared/S.cs", 3 ] shared.Output

                Expect.stringContains shared.Told.Value "../Shared/S.cs" "Stryker gets it"

            testCase "a change cannot choose the tool or the SDK"
            <| fun () ->
                for path in [ "src/.config/dotnet-tools.json"; "src/dotnet-tools.json"; "src/global.json" ] do
                    let result =
                        gate "0" (reportOf [ "C.cs", newCode, [ mutant "Killed" "" 4 ] ]) (config "") (fun repo ->
                            withNew repo
                            repo.Write(path, "{ }"))

                    Expect.equal (result.Code, result.Told) (1, None) result.Output
                    Expect.stringContains result.Output path "the reason"

                // Git does not name it, as when it is behind a link.
                let ignored =
                    gate "0" (reportOf [ "C.cs", newCode, [ mutant "Killed" "" 4 ] ]) (config "") (fun repo ->
                        withNew repo
                        repo.Write(".gitignore", "dotnet-tools.json\n")
                        repo.Write("src/dotnet-tools.json", "{ }"))

                Expect.equal (ignored.Code, ignored.Told) (1, None) ignored.Output

            testCase "a line directive does not move code out of the change"
            <| fun () ->
                let moved = newCode.Replace("    bool New", "#line 5000 \"Other.cs\"\n    bool New")

                let result =
                    gate "0" (reportOf [ "C.cs", moved, [ mutant "Survived" "" 5000 ] ]) (config "") (fun repo ->
                        repo.Write("src/C.cs", moved))

                Expect.equal
                    (result.Code, result.Regressions)
                    (1, [ "STK003", "", 0; "STK001", "src/C.cs", 0 ])
                    result.Output

            testCase "a changed file that is not in the report is said"
            <| fun () ->
                let result = gate "0" (reportOf []) (config "") withNew
                Expect.equal (result.Code, result.Notes) (0, 1) result.Output
                Expect.equal result.LeftOut [ "src/C.cs", 0 ] "it is named"

            testCase "Stryker gets the changed files, and only the configuration of the gate"
            <| fun () ->
                let result =
                    gate "0" (reportOf []) (config "") (fun repo ->
                        withNew repo
                        repo.Write("src/sub/D[1]{2}.cs", "class D { }\n")
                        repo.Write("tests/T.cs", "class T { int a; }\n")
                        // One in the repository is not used.
                        repo.Write("src/stryker-config.json", "{ \"stryker-config\": { \"mutate\": [ \"!**\" ] } }"))

                use told = JsonDocument.Parse(result.Told.Value)
                let told = told.RootElement.GetProperty "stryker-config"

                let mutate =
                    [ for item in told.GetProperty("mutate").EnumerateArray() -> item.GetString() ]

                Expect.equal
                    mutate
                    [ "C.cs"; "sub/D?1??2?.cs"; "../tests/T.cs" ]
                    "without characters that have a meaning"

                Expect.equal (told.GetProperty("project").GetString()) "A.csproj" "the project"

                Expect.stringEnds
                    (told.GetProperty("test-projects").[0].GetString().Replace('\\', '/'))
                    "/tests/T.csproj"
                    "the tests"

            testCase "nothing runs without a change of C# code in the project"
            <| fun () ->
                for name, change in
                    [
                        "nothing", ignore
                        "tests", (fun (repo: FixtureRepo) -> repo.Write("tests/T.cs", "class T { int a; }\n"))
                        "less code", (fun repo -> repo.Write("src/C.cs", "class C\n{\n}\n"))
                    ] do
                    let result = gate "1" "" (config "") change
                    Expect.equal (result.Code, result.Told) (0, None) name

            testCase "a tool that is missing, or could not do its work"
            <| fun () ->
                let failure exitCode report expected =
                    let result = gate exitCode report (config "") withNew
                    Expect.equal (result.Code, result.Regressions) (1, []) result.Output
                    Expect.stringContains result.Output expected expected

                failure "missing" "" "GATE002: Stryker is not installed"
                failure "1" (reportOf []) "Stryker ended with exit code 1"
                failure "0" "" "Stryker gave no result"
                failure "0" "{ }" "Stryker gave no result"
                failure "0" "no json" "Stryker gave no result"
                failure "0" (reportOf [ "C.cs", newCode, [ mutant "Strange" "" 4 ] ]) "the status 'Strange'"
        ]

let private doctorTests =
    testCase "gate doctor looks for the tool"
    <| fun () ->
        use repo = FixtureRepo.CreateFrom [ "a", "a" ]

        for state, expected, isGood in
            [
                Tools.Available, "ok       Stryker is installed", true
                Tools.Missing [ "install it" ], "problem  Stryker is not installed", false
            ] do
            let find tool =
                async.Return(if tool = Tools.stryker then state else Tools.Available)

            let text, good =
                Doctor.run find (Ok "x") (repo.Open()) (Config.parse (config ""))
                |> Async.RunSynchronously
                |> Doctor.report

            Expect.stringContains text expected "the tool"
            Expect.equal good isGood text

[<Tests>]
let tests = testSequenced (testList "Stryker" [ stepTests; doctorTests ])
