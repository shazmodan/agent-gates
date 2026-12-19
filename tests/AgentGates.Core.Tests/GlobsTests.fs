module AgentGates.Core.Tests.GlobsTests

open System
open Expecto
open AgentGates.Core

[<Tests>]
let tests =
    testList
        "Globs"
        [
            testCase "paths match patterns"
            <| fun () ->
                for pattern, path, expected in
                    [
                        "tests/**", "tests/a.fs", true
                        "tests/**", "tests/a/b/c.fs", true
                        "tests/**", "TESTS/a.fs", true
                        "tests/**", "src/tests/a.fs", false
                        "tests/**", "tests", false
                        "**/*.Tests/**", "My.Tests/a.fs", true
                        "**/*.Tests/**", "src/My.Tests/b/a.fs", true
                        "**/*.Tests/**", "src/My.Tests.Old/a.fs", false
                        "**/*Tests.fsproj", "src/MyTests/MyTests.fsproj", true
                        "**/*Tests.fsproj", "MyTests.fsproj", true
                        "src/*.cs", "src/a.cs", true
                        "src/*.cs", "src/a/b.cs", false
                        "../x/**", "x/a.cs", false
                        "../*.cs", "a.cs", false
                        "", "a.cs", false
                        "src/a.cs", "src/a.cs", true
                        "src/a.cs", "SRC/A.cs", true
                        "src/a.cs", "src/a.cs/b.cs", false
                        "src/a.cs", "x/src/a.cs", false
                        "src/a/b.cs", "src/a/b.cs", true
                        "a.cs", "a.cs", true
                        "a.cs", "src/a.cs", false
                        "src", "src/a.cs", false
                    ] do
                    Expect.equal (Globs.isMatch (Globs.create [ pattern ]) path) expected $"{pattern} on {path}"

            testCase "one of several patterns is enough, and no pattern matches nothing"
            <| fun () ->
                Expect.isTrue (Globs.isMatch (Globs.create [ "a/**"; "b/**" ]) "b/x") "second"
                Expect.isFalse (Globs.isMatch (Globs.create []) "b/x") "none"

            testCase "names are taken as they are"
            <| fun () ->
                let tests = Globs.create [ "tests/**" ]
                // Windows drops the space and the dot when it resolves a path.
                Expect.isFalse (Globs.isMatch tests "tests /a.fs") "another directory"
                Expect.isFalse (Globs.isMatch tests "tests./a.fs") "another directory"
                Expect.isTrue (Globs.isMatch tests "tests/ a:b\\c .") "odd file name"

            testCase "a very deep path is handled up to a limit, and an error above it"
            <| fun () ->
                let tests = Globs.create [ "**/*.Tests/**" ]

                let path depth =
                    String.replicate (depth - 1) "a/" + "My.Tests/a.fs"

                Expect.isTrue (Globs.isMatch tests (path Globs.maxDepth)) "at the limit"

                let name length = String('a', length - 3) + ".fs"
                Expect.isFalse (Globs.isMatch tests (name Globs.maxLength)) "a long name at the limit"

                for path in [ path (Globs.maxDepth + 1); path 100_000; name (Globs.maxLength + 1) ] do
                    Expect.isFalse (Globs.isWithinLimits path) "above the limit"

                    Expect.throwsT<ArgumentException>
                        (fun () -> Globs.isMatch tests path |> ignore)
                        "not a path without a match"
        ]
