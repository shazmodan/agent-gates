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

            testCase "a very deep path is handled"
            <| fun () ->
                let path = String.replicate 2_000 "a/" + "My.Tests/a.fs"
                Expect.isTrue (Globs.isMatch (Globs.create [ "**/*.Tests/**" ]) path) "found"
        ]
