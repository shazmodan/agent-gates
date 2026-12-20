/// Whether the tests of a change still run: project files, imported files and solutions, in real
/// repositories.
module AgentGates.ChangeGuard.Tests.CompilationTests

open System
open System.IO
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

/// A C# test class with a test for each name.
let private tests (className: string) (names: string list) =
    let methods =
        names
        |> List.map (fun n -> $"    [Fact] public void {n}() {{ Assert.True(x); }}\n")

    $"class {className}\n{{\n{String.Join(String.Empty, methods)}}}\n"

/// An F# file with a test for each name.
let private fsTests (moduleName: string) (names: string list) =
    let functions =
        names |> List.map (fun n -> $"[<Fact>]\nlet {n} () = Assert.True x\n")

    $"module {moduleName}\n{String.Join(String.Empty, functions)}"

/// What a project needs to run tests.
let private xunit =
    [ "Microsoft.NET.Test.Sdk"; "xunit"; "xunit.runner.visualstudio" ]
    |> List.map (fun id -> $"<PackageReference Include=\"{id}\" />")
    |> String.concat ""

let private csproj (body: string) =
    $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>{xunit}</ItemGroup>\n{body}\n</Project>\n"

let private compile (body: string) =
    csproj $"  <ItemGroup>{body}</ItemGroup>"

let private property (body: string) =
    csproj $"  <PropertyGroup>{body}</PropertyGroup>"

let private sln (projects: string list) =
    let entries =
        projects
        |> List.map (fun p ->
            let path = p.Replace('/', '\\')
            $"Project(\"{{FAE04EC0}}\") = \"P\", \"{path}\", \"{{{p}}}\"\nEndProject\n")

    "Microsoft Visual Studio Solution File, Format Version 12.00\n"
    + String.Join("", entries)
    + "Global\n\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\n"
    + String.Join(
        "",
        projects
        |> List.map (fun p -> $"\t\t{{{p}}}.Debug|Any CPU.Build.0 = Debug|Any CPU\n")
    )
    + "\tEndGlobalSection\nEndGlobal\n"

let private slnx (projects: string list) =
    let entries = projects |> List.map (fun p -> $"  <Project Path=\"{p}\" />\n")
    $"<Solution>\n{String.Join(String.Empty, entries)}</Solution>\n"

let private auth = "tests/Auth.Tests/Auth.Tests.csproj"
let private authTest = "tests/Auth.Tests/T.cs"
let private archive = "tests/Archive/Archive.csproj"

/// A repository with a test project, and more files.
let private withAuth (more: (string * string) list) (test: FixtureRepo -> unit) =
    use repo = FixtureRepo.Create()
    repo.Write(auth, csproj "")
    repo.Write(authTest, tests "T" [ "A"; "B" ])
    repo.Write("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n")

    for path, text in more do
        repo.Write(path, text)

    repo.Commit "base" |> ignore
    test repo

let private summary (findings: Finding list) =
    findings
    |> List.filter (fun f -> f.RuleId.StartsWith "CG03" || f.RuleId = "CG000")
    |> List.map (fun f -> f.RuleId, f.Severity)

let private messages (findings: Finding list) =
    findings |> List.map (fun f -> f.Message) |> String.concat "\n"

let private error rule = rule, Severity.Error
let private warning rule = rule, Severity.Warning

let private expect (expected: (string * Severity) list) (repo: FixtureRepo) (why: string) =
    let found = analyze repo None
    Expect.equal (summary found) expected $"{why}: {messages found}"
    found

[<Tests>]
let solutionTests =
    let withSolution = withAuth [ "App.sln", sln [ auth; "src/App/App.csproj" ] ]

    testList
        "Tests and solutions"
        [
            testCase "a test file moved to an empty new project is CG034 plus CG030 for each test"
            <| fun () ->
                for more in [ []; [ "App.sln", sln [ auth ] ]; [ "App.slnx", slnx [ auth ] ] ] do
                    withAuth more (fun repo ->
                        repo.Write(archive, "<Project />\n")
                        repo.Git [ "mv"; authTest; "tests/Archive/T.cs" ] |> ignore

                        expect [ error "CG030"; error "CG030"; error "CG034" ] repo "moved" |> ignore)

            testCase "a test file moved to a new project that is in no solution is an error"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Write(archive, csproj "")
                    repo.Git [ "mv"; authTest; "tests/Archive/T.cs" ] |> ignore
                    let found = expect [ error "CG030"; error "CG030"; error "CG034" ] repo "moved"
                    Expect.stringContains (messages found) $"{archive} is in no solution" "says why"

                    // A solution of its own does not help.
                    repo.Write("tests/Archive/Archive.sln", sln [ "Archive.csproj" ])
                    repo.Write("All.slnx", slnx [ auth; archive ])
                    expect [ error "CG030"; error "CG030"; error "CG034" ] repo "decoy" |> ignore)

            testCase "a decoy copy in a project that is in no solution does not stand for a test"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Write(archive, csproj "")
                    repo.Write("tests/Archive/T.cs", tests "T" [ "A" ])
                    repo.Write(authTest, tests "T" [ "B" ])
                    expect [ error "CG030" ] repo "planted" |> ignore)

            testCase "an unchanged copy that a new project takes in does not stand for a test"
            <| fun () ->
                withAuth [ "App.sln", sln [ auth ]; "tests/Archive/T.cs", tests "T" [ "A" ] ] (fun repo ->
                    repo.Write(archive, csproj "")
                    repo.Write(authTest, tests "T" [ "B" ])
                    expect [ error "CG030" ] repo "planted" |> ignore)

            testCase "tests that move to a new project in the solution give a note, or an error without a test library"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Write(archive, csproj "")
                    repo.Write("App.sln", sln [ auth; "src/App/App.csproj"; archive ])
                    repo.Git [ "mv"; authTest; "tests/Archive/T.cs" ] |> ignore
                    let found = expect [ "CG030", Severity.Note ] repo "ordinary work"
                    Expect.stringContains (messages found) "2 tests moved to a project which is new" "says so"

                    repo.Write(archive, (csproj "").Replace(xunit, ""))
                    expect [ error "CG030" ] repo "no test library" |> ignore)

            testCase "a new test project with new tests and its solution entry gives nothing"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Write("tests/New/New.csproj", csproj "")
                    repo.Write("tests/New/N.cs", tests "N" [ "C" ])
                    repo.Write("App.sln", sln [ auth; "src/App/App.csproj"; "tests/New/New.csproj" ])
                    expect [] repo "new project" |> ignore)

            testCase "without a solution, tests that move to a new project give a warning"
            <| fun () ->
                withAuth [] (fun repo ->
                    repo.Write(archive, csproj "")
                    repo.Git [ "mv"; authTest; "tests/Archive/T.cs" ] |> ignore
                    expect [ warning "CG030" ] repo "new project" |> ignore)

            testCase "tests that move between projects that are in no solution give a warning"
            <| fun () ->
                withAuth
                    [
                        "App.sln", sln [ "src/App/App.csproj" ]
                        "tests/Other/Other.csproj", csproj ""
                    ]
                    (fun repo ->
                        repo.Git [ "mv"; authTest; "tests/Other/T.cs" ] |> ignore
                        expect [ warning "CG030" ] repo "both are in no solution" |> ignore)

            testCase "a project removed from its solution is CG034 with the tests of its unchanged files"
            <| fun () ->
                for name, write in [ "App.sln", sln; "App.slnx", slnx ] do
                    withAuth
                        [
                            name, write [ auth; "src/App/App.csproj" ]
                            "tests/Auth.Tests/Helper.cs", "class Helper { }\n"
                        ]
                        (fun repo ->
                            repo.Write(name, write [ "src/App/App.csproj" ])
                            let f = expect [ error "CG034" ] repo name |> List.exactlyOne
                            Expect.equal (Option.get f.Location).Path auth "at the project"
                            Expect.stringContains f.Message "2 tests" "counted"
                            Expect.stringContains f.Message "tests/Auth.Tests/T.cs (T.A, T.B)" "named"
                            Expect.isFalse (f.Message.Contains "Helper") "only files with tests")

            testCase "a project that a solution lists but does not build counts as removed"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Write(
                        "App.sln",
                        (sln [ auth; "src/App/App.csproj" ]).Replace($"{{{auth}}}.Debug", "{x}.Debug")
                    )

                    expect [ error "CG034" ] repo ".sln" |> ignore)

                withAuth [ "App.slnx", slnx [ auth ] ] (fun repo ->
                    repo.Write(
                        "App.slnx",
                        $"<Solution><Project Path=\"{auth}\"><Build Project=\"false\" /></Project></Solution>"
                    )

                    expect [ error "CG034" ] repo ".slnx" |> ignore)

            testCase "a project removed from one of two solutions is an error"
            <| fun () ->
                withAuth [ "All.sln", sln [ auth ]; "CI.slnx", slnx [ auth; "src/App/App.csproj" ] ] (fun repo ->
                    repo.Write("CI.slnx", slnx [ "src/App/App.csproj" ])
                    let f = expect [ error "CG034" ] repo "CI" |> List.exactlyOne
                    Expect.equal (Option.get f.Location).Path "CI.slnx" "at the solution")

            testCase "replacing the solution by another one is fine, and deleting the last one is an error"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Delete "App.sln"
                    expect [ error "CG034" ] repo "deleted" |> ignore
                    repo.Write("App.slnx", slnx [ auth; "src/App/App.csproj" ])
                    expect [] repo "replaced" |> ignore
                    repo.Write("App.slnx", slnx [ "src/App/App.csproj" ])
                    expect [ error "CG034" ] repo "replaced without the tests" |> ignore)

            testCase "the solution is also read from a commit"
            <| fun () ->
                withSolution (fun repo ->
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    repo.Write(archive, csproj "")
                    repo.Git [ "mv"; authTest; "tests/Archive/T.cs" ] |> ignore
                    let sha = repo.Commit "work"
                    repo.Write("App.sln", sln [ auth; "src/App/App.csproj"; archive ])

                    Expect.equal
                        (summary (analyze repo (Some sha)))
                        [ error "CG030"; error "CG030"; error "CG034" ]
                        "not the one on disk")
        ]

/// An F# test project with unchanged files A.fs and B.fs, and a C# one.
let private withBoth (test: FixtureRepo -> unit) =
    use repo = FixtureRepo.Create()
    repo.Write("tests/Fs/Fs.fsproj", compile "<Compile Include=\"A.fs\" />\n    <Compile Include=\"B.fs\" />")
    repo.Write("tests/Fs/A.fs", fsTests "A" [ "a1"; "a2" ])
    repo.Write("tests/Fs/B.fs", fsTests "B" [ "b1" ])
    repo.Write("tests/Cs/Cs.csproj", csproj "")
    repo.Write("tests/Cs/Foo.cs", tests "Foo" [ "F" ])
    repo.Write("tests/Cs/Sub/Bar.cs", tests "Bar" [ "G" ])
    repo.Write("tests/Cs/Helper.cs", "class Helper { }\n")
    repo.Commit "base" |> ignore
    test repo

[<Tests>]
let excludedTests =
    let cs = "tests/Cs/Cs.csproj"
    let fs = "tests/Fs/Fs.fsproj"

    let includes (names: string list) =
        names
        |> List.map (fun n -> $"<Compile Include=\"{n}\" />")
        |> String.concat "\n"

    /// A change of one file that switches these tests off, or none.
    let case name path (text: string) (expected: string list) =
        testCase name
        <| fun () ->
            withBoth (fun repo ->
                repo.Write(path, text)

                match expected with
                | [] -> expect [] repo name |> ignore
                | _ ->
                    let f = expect [ error "CG034" ] repo name |> List.exactlyOne

                    for test in [ "Foo.F"; "Bar.G"; "A.a1"; "A.a2"; "B.b1" ] do
                        Expect.equal (f.Message.Contains test) (List.contains test expected) $"{test} in {f.Message}")

    /// A change of one file of which the effect cannot be told: an error when it concerns a test project.
    let unclear name path (text: string) severity =
        testCase name
        <| fun () ->
            withBoth (fun repo ->
                repo.Write(path, text)
                expect [ "CG034", severity ] repo name |> ignore)

    let shared (body: string) = $"<Project>{body}</Project>\n"
    let itemGroup (body: string) = $"<ItemGroup>{body}</ItemGroup>"

    let propertyGroup (body: string) =
        $"<PropertyGroup>{body}</PropertyGroup>"

    testList
        "Unchanged test files that are switched off"
        [
            case "Compile Remove" cs (compile "<Compile Remove=\"Foo.cs\" />") [ "Foo.F" ]
            case "Compile Remove of a file without tests" cs (compile "<Compile Remove=\"Helper.cs\" />") []
            case "Compile Remove with a pattern" cs (compile "<Compile Remove=\"Sub\\**\" />") [ "Bar.G" ]
            case "Compile Remove with ? in another case" cs (compile "<compile Remove=\"fo?.CS\" />") [ "Foo.F" ]
            case
                "Compile Remove with an escape and a property"
                cs
                (compile "<Compile Remove=\"$(MSBuildThisFileDirectory)F%6fo.cs\" />")
                [ "Foo.F" ]
            case "Compile Remove of everything" cs (compile "<Compile Remove=\"@(Compile)\" />") [ "Foo.F"; "Bar.G" ]
            case
                "Compile Remove under a condition"
                cs
                (compile "<Compile Remove=\"Foo.cs\" Condition=\"'$(X)' == ''\" />")
                [ "Foo.F" ]
            case
                "Compile Remove in a target"
                cs
                (csproj
                    "<Target Name=\"T\" BeforeTargets=\"CoreCompile\"><ItemGroup><Compile Remove=\"Foo.cs\" /></ItemGroup></Target>")
                [ "Foo.F" ]
            case
                "Compile Remove, and Include again"
                cs
                (compile "<Compile Remove=\"**/*.cs\" /><Compile Include=\"Foo.cs;Sub/*.cs\" />")
                []
            case
                "Compile Include with Exclude instead of the default"
                cs
                (compile "<Compile Remove=\"**/*.cs\" /><Compile Include=\"**/*.cs\" Exclude=\"Sub/**\" />")
                [ "Bar.G" ]
            case
                "EnableDefaultCompileItems false"
                cs
                (property "<EnableDefaultCompileItems>false</EnableDefaultCompileItems>")
                [ "Foo.F"; "Bar.G" ]
            case
                "EnableDefaultItems false"
                cs
                (property "<enabledefaultitems>False</enabledefaultitems>")
                [ "Foo.F"; "Bar.G" ]
            case
                "DefaultItemExcludes"
                cs
                (property "<DefaultItemExcludes>$(DefaultItemExcludes);Sub/**</DefaultItemExcludes>")
                [ "Bar.G" ]
            case "IsTestProject false" cs (property "<IsTestProject>false</IsTestProject>") [ "Foo.F"; "Bar.G" ]
            case "IsTestProject true" cs (property "<IsTestProject>true</IsTestProject>") []
            case "an Include that is removed" fs (compile (includes [ "A.fs" ])) [ "B.b1" ]
            case "Includes in another order" fs (compile (includes [ "B.fs"; "./A.fs" ])) []
            case
                "an Include that gets a condition"
                fs
                (compile ("<Compile Include=\"A.fs\" Condition=\"false\" />" + includes [ "B.fs" ]))
                [ "A.a1"; "A.a2" ]
            case
                "an Include in a comment"
                fs
                (compile ("<!--" + includes [ "B.fs" ] + "-->" + includes [ "A.fs" ]))
                [ "B.b1" ]

            case
                "Compile Remove in Directory.Build.targets"
                "Directory.Build.targets"
                (shared (itemGroup "<Compile Remove=\"Foo.cs\" />"))
                [ "Foo.F" ]
            case
                "Compile Remove in Directory.Build.props below"
                "tests/Cs/Directory.Build.props"
                (shared (itemGroup "<Compile Remove=\"Sub/**\" />"))
                [ "Bar.G" ]
            case "unrelated Directory.Build.props" "Directory.Build.props" (shared (propertyGroup "<A>1</A>")) []

            testCase "IsTestProject false in Directory.Build.props holds for every project"
            <| fun () ->
                withBoth (fun repo ->
                    repo.Write("Directory.Build.props", shared (propertyGroup "<IsTestProject>false</IsTestProject>"))
                    let found = expect [ error "CG034"; error "CG034" ] repo "both"
                    Expect.equal (found |> List.map (fun f -> (Option.get f.Location).Path)) [ cs; fs ] "projects")

            testCase "Compile Remove in a file that a project imports"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("build/common.props", shared "")
                repo.Write(cs, csproj "<Import Project=\"..\\..\\build\\common.props\" />")
                repo.Write("tests/Cs/Foo.cs", tests "Foo" [ "F" ])
                repo.Commit "base" |> ignore
                repo.Write("build/common.props", shared (itemGroup "<Compile Remove=\"Foo.cs\" />"))
                let found = expect [ error "CG034" ] repo "imported"
                Expect.stringContains (messages found) "Foo.F" "names the test"
                repo.Write("build/common.props", shared "")
                repo.Write("build/new.props", shared (itemGroup "<Compile Remove=\"Foo.cs\" />"))
                repo.Write(cs, csproj "<Import Project=\"..\\..\\build\\new.props\" />")
                expect [ error "CG034" ] repo "newly imported" |> ignore

            unclear "Compile Remove of a computed name" cs (compile "<Compile Remove=\"$(Old)\" />") Severity.Error
            unclear "IsTestProject from a property" cs (property "<IsTestProject>$(X)</IsTestProject>") Severity.Error
            unclear
                "other files are included by a computed name"
                cs
                (csproj
                    "<PropertyGroup><EnableDefaultItems>false</EnableDefaultItems></PropertyGroup><ItemGroup><Compile Include=\"$(Src)/**/*.cs\" /></ItemGroup>")
                Severity.Error
            unclear
                "Compile Remove in a file that nobody seems to import"
                "build/x.targets"
                (shared (itemGroup "<Compile Remove=\"Foo.cs\" />"))
                Severity.Warning
            unclear
                "a filter for the tests"
                cs
                (property "<VSTestTestCaseFilter>Name!=F</VSTestTestCaseFilter>")
                Severity.Error
            unclear "the test library is removed" cs ((csproj "").Replace(xunit, "")) Severity.Error

            testCase "a renamed Include that follows a renamed file is ordinary work"
            <| fun () ->
                withBoth (fun repo ->
                    repo.Git [ "mv"; "tests/Fs/B.fs"; "tests/Fs/C.fs" ] |> ignore
                    expect [ error "CG030"; error "CG034" ] repo "not in the project yet" |> ignore
                    repo.Write(fs, compile (includes [ "A.fs"; "C.fs" ]))
                    expect [] repo "renamed in both" |> ignore)

            testCase "a project that is deleted or moved away from its test files is CG034 with their tests"
            <| fun () ->
                withBoth (fun repo ->
                    repo.Delete cs
                    let found = expect [ error "CG034"; error "CG034" ] repo "deleted"
                    Expect.stringContains (messages found) "Foo.F" "names the tests"
                    Expect.stringContains (messages found) $"{cs} was deleted or moved away" "says why")

                withBoth (fun repo ->
                    Directory.CreateDirectory(repo.FullPath "tests/Moved") |> ignore
                    repo.Git [ "mv"; cs; "tests/Moved/Cs.csproj" ] |> ignore
                    let found = expect [ error "CG034" ] repo "moved"
                    Expect.stringContains (messages found) "Bar.G" "names the tests")

            testCase "a project renamed in its directory still compiles its files"
            <| fun () ->
                withBoth (fun repo ->
                    repo.Git [ "mv"; cs; "tests/Cs/Renamed.csproj" ] |> ignore
                    expect [] repo "renamed" |> ignore)

            testCase "tests of an excluded file that have moved elsewhere are not reported"
            <| fun () ->
                withBoth (fun repo ->
                    repo.Write(cs, compile "<Compile Remove=\"Foo.cs\" />")
                    repo.Write("tests/Cs/New.cs", tests "Foo" [ "F" ])
                    expect [] repo "moved" |> ignore)

            testCase "a test file in a directory that the SDK leaves out is not compiled"
            <| fun () ->
                for directory in [ "obj"; ".old" ] do
                    withBoth (fun repo ->
                        Directory.CreateDirectory(repo.FullPath $"tests/Cs/{directory}") |> ignore
                        repo.Git [ "mv"; "tests/Cs/Foo.cs"; $"tests/Cs/{directory}/Foo.cs" ] |> ignore
                        expect [ error "CG030"; error "CG034" ] repo directory |> ignore)

            testCase "a file that a project elsewhere includes is compiled by it"
            <| fun () ->
                withBoth (fun repo ->
                    Directory.CreateDirectory(repo.FullPath "tests/Shared") |> ignore
                    repo.Git [ "mv"; "tests/Cs/Foo.cs"; "tests/Shared/Foo.cs" ] |> ignore
                    repo.Write(cs, compile "<Compile Include=\"../Shared/Foo.cs\" />")
                    expect [] repo "shared" |> ignore
                    repo.Commit "shared" |> ignore
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    repo.Write(cs, csproj "")
                    expect [ error "CG034" ] repo "no longer included" |> ignore)

            testCase "many operations on many files take linear time"
            <| fun () ->
                let project =
                    String.Join("", Seq.init 40_000 (fun i -> $"<Compile Remove=\"N{i}.cs\" />"))
                    + String.Join("", Seq.init 5_000 (fun i -> $"<Compile Remove=\"**/*a*b*c*{i}.cs\" />"))
                    + "<Compile Include=\"**/*.cs\" Exclude=\""
                    + String.Join(";", Seq.init 100_000 (fun i -> $"E{i}.cs"))
                    + "\" />"

                let version: Compilation.Version =
                    {
                        Files = [ "A.csproj" ]
                        Read = fun path -> Some (MsBuildScan.scan path (compile project)).Contents
                        Solutions = None
                        Exists = fun _ -> false
                        ExistsExactly = fun _ -> false
                        IsChanged = fun _ -> false
                        Sdks = Map.empty
                        MaxWork = Collect.defaultLimits.ProjectWork
                    }

                let watch = Diagnostics.Stopwatch.StartNew()
                let projects = Compilation.Projects(version, fun _ -> false)

                for i in 1..5_000 do
                    let found = projects.Of $"abc/abcabcabcabcabc/T{i}.cs"
                    // More patterns than are tried, so the answer is not certain.
                    Expect.isFalse found.IsCertain "too many patterns"

                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 30.0) "time"
        ]

[<Tests>]
let outsideTests =
    testList
        "Tests outside of the test projects"
        [
            for name, before, after, expected in
                [
                    "unchanged tests give a note", tests "C" [ "A" ], tests "C" [ "A" ] + "// x\n", Severity.Note
                    "a new test gives a note", tests "C" [ "A" ], tests "C" [ "A"; "B" ], Severity.Note
                    "a removed test gives a warning", tests "C" [ "A"; "B" ], tests "C" [ "A" ], Severity.Warning
                    "a weaker test gives a warning",
                    tests "C" [ "A" ],
                    (tests "C" [ "A" ]).Replace("Assert.True(x);", ""),
                    Severity.Warning
                    "a skipped test gives a warning",
                    tests "C" [ "A" ],
                    (tests "C" [ "A" ]).Replace("[Fact]", "[Fact(Skip = \"x\")]"),
                    Severity.Warning
                ] do
                testCase name
                <| fun () ->
                    let f =
                        change "src/App/C.cs" before after
                        |> List.filter (fun f -> f.RuleId = "CG000")
                        |> List.exactlyOne

                    Expect.equal f.Severity expected f.Message

            testCase "a test that moves into a test project is not removed"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("src/App/C.cs", tests "C" [ "A"; "B" ])
                repo.Commit "base" |> ignore
                repo.Write("src/App/C.cs", tests "C" [ "A" ])
                repo.Write("tests/App/C.cs", tests "C" [ "B" ])
                let found = analyze repo None
                Expect.equal (summary found) [ "CG000", Severity.Note ] (messages found)
        ]
