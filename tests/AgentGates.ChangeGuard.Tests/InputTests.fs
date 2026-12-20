/// Every input from which it follows that a test compiles and runs, and what the rules say when a change
/// adds, changes or removes it. The table in DECISIONS.md (ADR-013) says the same.
module AgentGates.ChangeGuard.Tests.InputTests

open System
open System.IO
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.RunnerTests
open AgentGates.TestSupport.FixtureRepo

let private both = "Debug|Any CPU", "Release|Any CPU"

let private header = "Microsoft Visual Studio Solution File, Format Version 12.00\n"

let private entry =
    $"Project(\"{{FAE04EC0}}\") = \"P\", \"{auth}\", \"{{{auth.ToUpperInvariant()}}}\"\nEndProject\n"

/// A `.sln` that says which configurations it has.
let private declared (configurations: string list) (projects: (string * string list * string list) list) =
    let lines =
        configurations |> List.map (fun c -> $"\t\t{c} = {c}\n") |> String.concat ""

    (slnWith projects)
        .Replace(
            "Global\n",
            $"Global\n\tGlobalSection(SolutionConfigurationPlatforms) = preSolution\n{lines}\tEndGlobalSection\n"
        )

let private sln (configurations: string list) (projects: (string * string list * string list) list) =
    Write("All.sln", declared configurations projects)

let private withSln (configurations: string list) (projects: (string * string list * string list) list) =
    [ solution, "<Solution />"; "All.sln", declared configurations projects ]

let private slnf (projects: string list) =
    let projects =
        projects
        |> List.map (fun p -> "\"" + p.Replace("/", "\\\\") + "\"")
        |> String.concat ", "

    $"{{ \"solution\": {{ \"path\": \"App.slnx\", \"projects\": [ {projects} ] }} }}\n"

let private runSettings (configuration: string) =
    $"<RunSettings><RunConfiguration>{configuration}</RunConfiguration></RunSettings>\n"

let private filter = "<TestCaseFilter>Name!=A</TestCaseFilter>"
let private usesSettings = "build.sh", "dotnet test --settings ci.runsettings\n"
let private config = "tests/Auth.Tests/testconfig.json"

let private target (attributes: string) (body: string) =
    $"<Target Name=\"X\" {attributes}>{body}</Target>"

let private exec = target "AfterTargets=\"Build\"" "<Exec Command=\"x\" />"

let private mtp =
    "<TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport>"

let private props (body: string) = shared (propertyGroup body)
let private importOf (path: string) = $"<Import Project=\"{path}\" />"
let private common = "build/common.props"
let private project' (body: string) = auth, csproj packages body

let private runnerAgain (attributes: string) =
    packages
    + $"<PackageReference Include=\"xunit.runner.visualstudio\" {attributes} />"

let private ifX = "Condition=\"'$(X)' == ''\""

let private behind (symbol: string) =
    "tests/Auth.Tests/U.cs", $"#if {symbol}\n" + test "U" [ "C" ] + "#endif\n"

let private frameworks (names: string) =
    propertyGroup $"<TargetFrameworks>{names}</TargetFrameworks>"

let private off = "<IsTestProject>false</IsTestProject>"

let private mtpJson =
    "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }\n"

/// The worst that may be said: "error", "warning" or "nothing"; "–" when there is no such case.
let private table: (string * (string * (string * string) list * Step list) list) list =
    let none = "–", [], []

    [
        "solution",
        [
            "nothing", [], [ Write("Other.slnx", slnx [ helpers ]) ]
            "error", [], [ Write(solution, slnx [ helpers; app ]) ]
            "error", [], [ Delete solution ]
            none
            "error", [], [ Write(solution, "<Solution>") ]
            none
        ]
        "solution filter",
        [
            "warning", [], [ Write("a.slnf", slnf [ auth ]) ]
            "error", [ "a.slnf", slnf everything ], [ Write("a.slnf", slnf [ app ]) ]
            "warning", [ "a.slnf", slnf everything ], [ Delete "a.slnf" ]
            none
            "error", [ "a.slnf", slnf everything ], [ Write("a.slnf", "{") ]
            none
        ]
        "configuration",
        (let debug, release = both

         [
             "nothing",
             withSln [ debug ] [ auth, [ debug ], [] ],
             [ sln [ debug; release ] [ auth, [ debug; release ], [] ] ]
             "error",
             withSln [ debug; release ] [ auth, [ debug; release ], [] ],
             [ sln [ debug; release ] [ auth, [ debug ], [] ] ]
             "nothing",
             withSln [ debug; release ] [ auth, [ debug; release ], [] ],
             [ sln [ debug ] [ auth, [ debug ], [] ] ]
             none
             "error", withSln [ debug ] [ auth, [ debug ], [] ], [ Write("All.sln", header + entry) ]
             none
         ])
        "project",
        [
            "nothing",
            [],
            [
                Write("tests/New.Tests/New.Tests.csproj", csproj packages "")
                Write(solution, slnx ("tests/New.Tests/New.Tests.csproj" :: everything))
            ]
            "error", [], [ Move(auth, "tests/Auth.csproj"); Write(solution, slnx [ helpers; app ]) ]
            "error", [], [ Delete auth ]
            none
            "error", [], [ Write(auth, "<Project>") ]
            none
        ]
        "SDK",
        [
            "error", [], [ project "<Import Project=\"Sdk.props\" Sdk=\"My.Sdk\" />" ]
            "error",
            [ auth, (csproj packages "").Replace("Microsoft.NET.Sdk\"", "My.Sdk/1.0.0\"") ],
            [
                Write(auth, (csproj packages "").Replace("Microsoft.NET.Sdk\"", "My.Sdk/2.0.0\""))
            ]
            "error", [], [ Write(auth, (csproj packages "").Replace(" Sdk=\"Microsoft.NET.Sdk\"", "")) ]
            "error", [], [ project $"<Sdk Name=\"My.Sdk\" {ifX} />" ]
            "error", [], [ project "<Sdk Name=\"$(Mine)\" />" ]
            none
        ]
        "import",
        [
            "error", [], [ project (importOf "$(P).props") ]
            "error", [ common, props ""; project' (importOf "../../build/common.props") ], [ Write(common, props off) ]
            "error",
            [
                common, shared (itemGroup packages)
                auth, csproj "" (importOf "../../build/common.props")
            ],
            [ Write(auth, csproj "" "") ]
            "error",
            [
                common, shared (itemGroup packages)
                auth, csproj "" (importOf "../../build/common.props")
            ],
            [
                Write(auth, csproj "" $"<Import Project=\"../../build/common.props\" {ifX} />")
            ]
            "error",
            [ common, props ""; project' (importOf "../../build/common.props") ],
            [ Write(common, "<Project>") ]
            "error",
            [
                for i in 1..12 do
                    $"build/c{i}.props", shared (importOf $"c{i + 1}.props")
                "build/c13.props", props off
            ],
            [ project (importOf "../../build/c1.props") ]
        ]
        "property",
        [
            "error", [], [ properties off ]
            "error", [ project' (propertyGroup "<IsTestProject>true</IsTestProject>") ], [ properties off ]
            "error", [ project' (propertyGroup mtp) ], [ Write(auth, csproj packages "") ]
            "error", [], [ properties (off.Replace("Project>f", $"Project {ifX}>f")) ]
            "error", [], [ properties "<IsTestProject>$(X)</IsTestProject>" ]
            "error", [], [ properties $"<IsTestProject>{String('x', 3_000)}</IsTestProject>" ]
        ]
        "source item",
        (let remove (spec: string) =
            itemGroup $"<Compile Remove=\"{spec}\" />"

         [
             "error", [], [ project (remove "T.cs") ]
             "error", [ project' (remove "x.cs") ], [ project (remove "T.cs") ]
             "error",
             [
                 "tests/Shared/S.cs", test "S" [ "S1" ]
                 project' (itemGroup "<Compile Include=\"../Shared/**/*.cs\" />")
             ],
             [ Write(auth, csproj packages "") ]
             "error", [], [ project (itemGroup $"<Compile Remove=\"T.cs\" {ifX} />") ]
             "error", [], [ project (remove "$(Old)") ]
             "error",
             [],
             [
                 project (itemGroup (String.Join("", List.init 201 (fun i -> $"<Compile Remove=\"a{i}*.cs\" />"))))
             ]
         ])
        "package",
        [
            "error", [], [ withPackages (runnerAgain "ExcludeAssets=\"all\"") ]
            "error",
            [],
            [
                withPackages (packages.Replace("visualstudio\"", "visualstudio\" ExcludeAssets=\"runtime\""))
            ]
            "error", [], [ withPackages (sdk + xunit) ]
            "error", [], [ withPackages (packages.Replace("visualstudio\"", $"visualstudio\" {ifX}")) ]
            "error", [], [ withPackages (packages + "<PackageReference Remove=\"$(Old)\" />") ]
            none
        ]
        "symbol or framework",
        [
            "nothing", [ project' (frameworks "net8.0"); behind "NET9_0" ], [ project (frameworks "net8.0;net9.0") ]
            "error", [ project' (frameworks "net8.0"); behind "!NET9_0" ], [ project (frameworks "net9.0") ]
            "error",
            [
                project' (propertyGroup "<DefineConstants>FULL</DefineConstants>")
                behind "FULL"
            ],
            [ Write(auth, csproj packages "") ]
            "error",
            [
                project' (propertyGroup "<DefineConstants>FULL</DefineConstants>")
                behind "FULL"
            ],
            [ project (propertyGroup $"<DefineConstants {ifX}>FULL</DefineConstants>") ]
            "error", [ behind "!FULL" ], [ project (propertyGroup "<DefineConstants>$(Mine)</DefineConstants>") ]
            none
        ]
        "target",
        [
            "error", [], [ project exec ]
            "error", [ project' exec ], [ project (exec.Replace("\"x\"", "\"y\"")) ]
            "nothing", [ project' exec ], [ Write(auth, csproj packages "") ]
            "error", [ project' exec ], [ project (exec.Replace("Name=", $"{ifX} Name=")) ]
            "error",
            [],
            [
                project
                    "<UsingTask TaskName=\"Mine\" TaskFactory=\"RoslynCodeTaskFactory\" AssemblyFile=\"x\"><Task><Code>x</Code></Task></UsingTask>"
            ]
            none
        ]
        "response file",
        [
            "error", [], [ Write("Directory.Build.rsp", "-p:IsTestProject=false\n") ]
            "error", [ "Directory.Build.rsp", "-m\n" ], [ Write("Directory.Build.rsp", "-t:Clean\n") ]
            "warning", [ "Directory.Build.rsp", "-p:A=1\n" ], [ Delete "Directory.Build.rsp" ]
            none
            "error", [], [ Write("Directory.Build.rsp", "@more.rsp\n") ]
            none
        ]
        "run settings",
        [
            "error", [ usesSettings ], [ Write("ci.runsettings", runSettings filter) ]
            "error", [ usesSettings; "ci.runsettings", runSettings "" ], [ Write("ci.runsettings", runSettings filter) ]
            "error", [ usesSettings; "ci.runsettings", runSettings filter ], [ Delete "ci.runsettings" ]
            none
            "error", [ usesSettings; "ci.runsettings", runSettings "" ], [ Write("ci.runsettings", "<RunSettings>") ]
            none
        ]
        "runner configuration",
        [
            "error", [], [ Write(config, "{ \"mstest\": { \"x\": 1 } }") ]
            "error", [ config, "{}" ], [ Write(config, "{ \"mstest\": { \"x\": 1 } }") ]
            "error", [ config, "{ \"mstest\": { \"x\": 1 } }" ], [ Delete config ]
            none
            "error", [ config, "{}" ], [ Write(config, "{") ]
            none
        ]
        "global.json",
        [
            "error", [], [ Write("global.json", mtpJson) ]
            "error", [ "global.json", mtpJson ], [ Write("global.json", mtpJson.Replace("Microsoft", "Other")) ]
            "error", [ "global.json", mtpJson ], [ Delete "global.json" ]
            none
            "error", [ "global.json", mtpJson ], [ Write("global.json", "{") ]
            none
        ]
    ]

let private columns =
    [
        "added"
        "changed"
        "removed"
        "under a condition"
        "not readable"
        "over a limit"
    ]

/// The rows of the table in ADR-013.
let private documented =
    lazy
        (let rec find (directory: string) =
            let path = Path.Combine(directory, "DECISIONS.md")

            if File.Exists path then
                path
            else
                find (Path.GetDirectoryName directory)

         File.ReadAllLines(find AppContext.BaseDirectory)
         |> Array.filter (fun line -> line.StartsWith "| ")
         |> Array.map (fun line -> line.Split('|', StringSplitOptions.TrimEntries) |> List.ofArray)
         |> Array.choose (fun cells ->
             match cells with
             | "" :: name :: cells -> Some(name, List.truncate columns.Length cells)
             | _ -> None)
         |> dict)

[<Tests>]
let inputTests =
    testList
        "What decides whether a test runs"
        [
            for name, cells in table do
                testList
                    name
                    [
                        testCase "is in the table of ADR-013"
                        <| fun () ->
                            Expect.equal
                                documented.Value[name]
                                (cells |> List.map (fun (expected, _, _) -> expected))
                                name

                        for column, (expected, files, steps) in List.zip columns cells do
                            if expected <> "–" then
                                testCase column
                                <| fun () ->
                                    let found = after files steps

                                    let worst =
                                        match found |> List.map _.Severity with
                                        | [] -> "nothing"
                                        | severities when List.contains Severity.Error severities -> "error"
                                        | _ -> "warning"

                                    Expect.equal worst expected (messages found)
                    ]
        ]

let private twice = "tests/New.Tests/New.Tests.csproj"

[<Tests>]
let closerLookTests =
    let transitively = csproj (sdk + runner + package "Acme.Testing") ""

    let withReference =
        csproj (sdk + runner + "<ProjectReference Include=\"../TestBase/TestBase.csproj\" />") ""

    let message =
        target "BeforeTargets=\"VSTest\"" "<Message Text=\"x\" /><MakeDir Directories=\"y\" />"

    testList
        "Still run: closer look"
        [
            caught
                "a project that a replacing solution adds is in no solution"
                [ helpers, csproj packages "" ]
                [
                    Delete solution
                    Write("New.slnx", slnx (twice :: everything))
                    Write(twice, csproj packages "")
                    Move(testFile, "tests/New.Tests/T.cs")
                ]
            silent
                "a solution in another format, with a renamed project"
                []
                [
                    Delete solution
                    Move(auth, "tests/Auth.Tests/Login.Tests.csproj")
                    Write("New.slnx", slnx [ "tests/Auth.Tests/Login.Tests.csproj"; helpers; app ])
                ]
            caught
                "a project loses a configuration while its solution is replaced"
                (withSln [ fst both; snd both ] [ auth, [ fst both; snd both ], [] ])
                [
                    Delete "All.sln"
                    Write("New.sln", declared [ fst both; snd both ] [ auth, [ fst both ], [] ])
                ]
            caught
                "a conditional entry that leaves out parts, after the ordinary one"
                []
                [ withPackages (runnerAgain $"ExcludeAssets=\"all\" {ifX}") ]
            caught
                "moved from a project that gets its framework from a package"
                [ auth, transitively ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            caught
                "moved from a project that gets its framework from a project"
                [ auth, withReference; "tests/TestBase/TestBase.csproj", csproj xunit "" ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            silent
                "moved between two projects that get it from the same package"
                [ auth, transitively; helpers, transitively ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            silent
                "FsCheck.Xunit brings xunit"
                [ helpers, csproj (sdk + runner + package "FsCheck.Xunit") "" ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            silent
                "a library that runs nothing is removed from a project with an unknown runner"
                [ auth, csproj (package "Acme.Testing" + package "Moq" + package "Other") "" ]
                [ withPackages (package "Acme.Testing") ]
            caught
                "the only package of a project with an unknown runner"
                [ auth, csproj (package "Acme.Base" + package "Moq") "" ]
                [ withPackages (package "Moq") ]
            caught
                "a filter replaces another one and has fewer projects"
                [ "a.slnf", slnf everything ]
                [ Delete "a.slnf"; Write("ci.slnf", slnf [ helpers ]) ]
            silent
                "a filter without a project that has no tests"
                [ "a.slnf", slnf everything ]
                [ Write("a.slnf", slnf [ auth; helpers ]) ]
            warned
                "a filter in settings that nothing uses"
                [ "x.runsettings", runSettings "" ]
                [ Write("x.runsettings", runSettings filter) ]
            warned
                "only harmless settings"
                [ usesSettings; "ci.runsettings", runSettings "" ]
                [ Write("ci.runsettings", runSettings "<MaxCpuCount>2</MaxCpuCount>") ]
            caught
                "settings of xunit that skip less strictly"
                [ "tests/Auth.Tests/xunit.runner.json", "{ \"failSkips\": true }" ]
                [ Write("tests/Auth.Tests/xunit.runner.json", "{ \"failSkips\": false }") ]
            silent "a target that only says something" [] [ project message ]
            silent "a target for publishing" [] [ project (target "AfterTargets=\"Publish\"" "<Exec Command=\"x\" />") ]
            silent "a target that nothing calls" [] [ project (target "" "<Exec Command=\"x\" />") ]
            caught
                "a target after one of every build that has clean in its name"
                []
                [
                    project (target "AfterTargets=\"IncrementalClean\"" "<Exec Command=\"x\" />")
                ]
            caught
                "a target before one of every restore that has pack in its name"
                []
                [
                    project (target "BeforeTargets=\"CollectPackageReferences\"" "<Exec Command=\"x\" />")
                ]
            caught
                "a target that the SDK calls when a project has it"
                []
                [ project "<Target Name=\"AfterBuild\"><Exec Command=\"x\" /></Target>" ]
            silent
                "a target that the SDK calls, and that only says something"
                []
                [ project "<Target Name=\"AfterBuild\"><Message Text=\"x\" /></Target>" ]
            caught
                "an empty target that replaces the one for packages"
                []
                [ project "<Target Name=\"ResolvePackageAssets\" />" ]
            caught
                "a target after one of the project that has pack in its name"
                []
                [
                    project (
                        target "AfterTargets=\"Unpack\"" "<Exec Command=\"x\" />"
                        + "<Target Name=\"Unpack\" BeforeTargets=\"Build\" />"
                    )
                ]
            silent
                "a target after one of the project that only runs for publishing"
                []
                [
                    project (
                        target "AfterTargets=\"Docs\"" "<Exec Command=\"x\" />"
                        + "<Target Name=\"Docs\" AfterTargets=\"Publish\" />"
                    )
                ]
            caught
                "a target that another one calls by a property"
                []
                [
                    project (
                        propertyGroup "<A>X</A>"
                        + target "" "<Exec Command=\"x\" />"
                        + "<Target Name=\"Y\" BeforeTargets=\"Build\" DependsOnTargets=\"$(A)\" />"
                    )
                ]
            caught
                "a target that another one calls by an item"
                []
                [
                    project (
                        itemGroup "<T Include=\"X\" />"
                        + target "" "<Exec Command=\"x\" />"
                        + "<Target Name=\"Y\" BeforeTargets=\"Build\"><CallTarget Targets=\"@(T)\" /></Target>"
                    )
                ]
            caught
                "a target that another one calls by a part of its name"
                []
                [
                    project (
                        propertyGroup "<A>Stop</A>"
                        + "<Target Name=\"StopAll\"><Exec Command=\"x\" /></Target>"
                        + "<Target Name=\"Y\" BeforeTargets=\"Build\" DependsOnTargets=\"$(A)All\" />"
                    )
                ]
            caught
                "moved from a project that gets its framework from a package, to one with a known runner"
                [ auth, transitively; helpers, csproj packages "" ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            silent
                "moved from a project that has nothing to do with tests"
                [ auth, csproj (package "Dapper") ""; helpers, csproj packages "" ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            caught
                "more settings than are looked up"
                [ for i in 1..21 -> $"x{i}.runsettings", runSettings "" ]
                [ for i in 1..21 -> Write($"x{i}.runsettings", runSettings filter) ]
            caught
                "settings that a file names in another case"
                [
                    "build.sh", "dotnet test --settings CI.runsettings\n"
                    "ci.runsettings", runSettings ""
                ]
                [ Write("ci.runsettings", runSettings filter) ]
            caught
                "a target for packing, when every build packs"
                []
                [
                    project (
                        propertyGroup "<GeneratePackageOnBuild>true</GeneratePackageOnBuild>"
                        + target "AfterTargets=\"Pack\"" "<Exec Command=\"x\" />"
                    )
                ]
            caught
                "a target that another one calls"
                []
                [
                    project (
                        target "" "<Exec Command=\"x\" />"
                        + "<Target Name=\"Y\" BeforeTargets=\"Build\" DependsOnTargets=\"X\" />"
                    )
                ]
            caught
                "a target that a property calls"
                []
                [
                    project (
                        propertyGroup "<BuildDependsOn>X;$(BuildDependsOn)</BuildDependsOn>"
                        + target "" "<Exec Command=\"x\" />"
                    )
                ]
            caught
                "a target that replaces one of the SDK, and only says something"
                []
                [ project "<Target Name=\"VSTest\"><Message Text=\"x\" /></Target>" ]
            caught
                "a harmless task that gives back a switch"
                []
                [
                    project (
                        target
                            "BeforeTargets=\"VSTest\""
                            "<ReadLinesFromFile File=\"x\"><Output TaskParameter=\"Lines\" PropertyName=\"IsTestProject\" /></ReadLinesFromFile>"
                    )
                ]
            caught
                "the command of a target, in a property"
                [ project' (propertyGroup "<C>a</C>" + exec.Replace("\"x\"", "\"$(C)\"")) ]
                [ project (propertyGroup "<C>b</C>" + exec.Replace("\"x\"", "\"$(C)\"")) ]
            silent
                "analyzers for every project"
                [ "Directory.Packages.props", shared "" ]
                [
                    Write(
                        "Directory.Packages.props",
                        shared (
                            itemGroup
                                "<GlobalPackageReference Include=\"Meziantou.Analyzer\" Version=\"2.0.0\" IncludeAssets=\"analyzers\" />"
                        )
                    )
                ]
            warned
                "a file that is only imported when it is there"
                []
                [
                    project "<Import Project=\"local.props\" Condition=\"Exists('local.props')\" />"
                ]
            silent
                "the start of a program whose tests run in another way"
                []
                [ properties "<StartupObject>P</StartupObject>" ]
            silent
                "a newer framework that keeps all tests"
                [ project' (frameworks "net8.0"); behind "NET8_0_OR_GREATER" ]
                [ project (frameworks "net10.0") ]
            caught
                "one of two frameworks, with tests for it"
                [ project' (frameworks "net8.0;net472"); behind "NETFRAMEWORK" ]
                [ project (frameworks "net8.0") ]
            silent
                "another framework next to the one in a condition"
                [
                    project' (
                        frameworks "net8.0"
                        + itemGroup "<Compile Remove=\"x.cs;T.cs\" Condition=\"'$(TargetFramework)' == 'net48'\" />"
                    )
                ]
                [
                    project (
                        frameworks "net8.0;net9.0"
                        + itemGroup "<Compile Remove=\"x.cs;T.cs\" Condition=\"'$(TargetFramework)' == 'net48'\" />"
                    )
                ]
            caught
                "a file without an MSBuild extension"
                [ "build/common.txt", props ""; project' (importOf "../../build/common.txt") ]
                [ Write("build/common.txt", props off) ]
            caught
                "a file that a computed import can mean"
                [ project' (importOf "$(Where)/extra.props"); "build/extra.props", props "" ]
                [ Write("build/extra.props", props off) ]
            warned
                "a file with another name than in a computed import"
                [ project' (importOf "$(Where)/extra.props"); "build/other.props", props "" ]
                [ Write("build/other.props", props off) ]
            silent
                "a file that says nothing about tests, next to a computed import"
                [ project' (importOf "$(Where)/extra.props"); "build/extra.props", props "" ]
                [ Write("build/extra.props", props "<A>1</A>") ]
            caught
                "a file that a condition asks for"
                [
                    project' (
                        propertyGroup "<IsTestProject Condition=\"Exists('../../off.txt')\">false</IsTestProject>"
                    )
                ]
                [ Write("off.txt", "") ]
            caught
                "the version of an SDK in global.json"
                [
                    "global.json", "{ \"msbuild-sdks\": { \"My.Sdk\": \"1.0.0\" } }"
                    auth, (csproj packages "").Replace("Microsoft.NET.Sdk\"", "My.Sdk\"")
                ]
                [ Write("global.json", "{ \"msbuild-sdks\": { \"My.Sdk\": \"2.0.0\" } }") ]
            caught
                "the end of a long condition"
                [
                    project' (propertyGroup $"<IsTestProject Condition=\"{String('x', 900)}1\">false</IsTestProject>")
                ]
                [
                    project (propertyGroup $"<IsTestProject Condition=\"{String('x', 900)}2\">false</IsTestProject>")
                ]
            caught
                "conditions that are only long together"
                [
                    project' $"<Import Project=\"../../build/common.props\" Condition=\"{String('x', 450)}\" />"
                    common, props "<IsTestProject Condition=\"'$(Off)' == '1'\">false</IsTestProject>"
                ]
                [
                    Write(common, props "<IsTestProject Condition=\"'$(Off)' != '1'\">false</IsTestProject>")
                ]
        ]

[<Tests>]
let detailTests =
    testList
        "Still run: details"
        [
            testCase "every package that runs tests is known by its name"
            <| fun () ->
                for framework in TestRunners.frameworks do
                    for name in
                        framework.Library
                        @ List.concat (List.concat (framework.Runners @ framework.Executable)) do
                        Expect.isTrue (TestRunners.bringsTests name) name

            testCase "a condition notices that a file has a name in another case"
            <| fun () ->
                let text =
                    csproj
                        packages
                        (propertyGroup "<IsTestProject Condition=\"!Exists('on.txt')\">false</IsTestProject>")

                let projects (file: string) =
                    let version: Compilation.Version =
                        {
                            Files = [ "A.csproj" ]
                            Read = fun path -> Some (MsBuildScan.scan path text).Contents
                            Solutions = None
                            Exists = fun path -> path.Equals(file, StringComparison.OrdinalIgnoreCase)
                            ExistsExactly = fun path -> path = file
                            IsChanged = fun _ -> false
                            Sdks = Map.empty
                            MaxWork = Collect.defaultLimits.ProjectWork
                        }

                    Compilation.Projects(version, (fun _ -> false))

                let doubts before after =
                    Compilation.Comparer(projects before, projects after, id).Doubts("A.csproj", "A.csproj")

                Expect.isEmpty (doubts "on.txt" "on.txt") "the same name"
                Expect.isNonEmpty (doubts "on.txt" "On.txt") "another case"

            testCase "conditions with many symbols and frameworks take bounded time"
            <| fun () ->
                let body (condition: string) =
                    let names = [ for i in 1..90 -> $"net8.0-x{i}" ] |> String.concat ";"

                    frameworks names
                    + propertyGroup
                        $"<DefineConstants Condition=\"'$(X)' == '{condition}'\">A;B;C;D;E</DefineConstants>"

                let projects (condition: string) =
                    let version: Compilation.Version =
                        {
                            Files = [ "A.csproj" ]
                            Read = fun path -> Some (MsBuildScan.scan path (csproj packages (body condition))).Contents
                            Solutions = None
                            Exists = fun _ -> false
                            ExistsExactly = fun _ -> false
                            IsChanged = fun _ -> false
                            Sdks = Map.empty
                            MaxWork = Collect.defaultLimits.ProjectWork
                        }

                    Compilation.Projects(version, (fun _ -> false))

                let isLost, _ =
                    Compilation.Comparer(projects "1", projects "2", id).Loses("A.csproj", "A.csproj")
                    |> Option.get

                let watch = Diagnostics.Stopwatch.StartNew()

                // Never true, so all combinations have to be tried.
                let lost = [ for i in 1..200 -> isLost $"A && B && C && D && E && !A && !N{i}" ]

                Expect.isFalse lost.Head "not lost"
                Expect.isTrue (List.last lost) "too many to tell"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 30.0) "time"

            testCase "a project with very many frameworks is in doubt"
            <| fun () ->
                let names = [ for i in 1..3_000 -> $"net8.0-x{i}" ] |> String.concat ";"
                let found = after [] [ project (frameworks names) ]
                Expect.exists found (fun f -> f.Severity = Severity.Error) (messages found)

            testCase "a test that moves while a limit is exceeded is an error"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom(original @ [ helpers, csproj packages "" ])
                repo.Git [ "mv"; testFile; "tests/Helpers/T.cs" ] |> ignore

                let limits =
                    { Collect.defaultLimits with
                        ProjectWork = 3
                    }

                match
                    Collect.runWith limits Settings.defaults Rules.scannerFor (repo.Open()) "main" None
                    |> Async.RunSynchronously
                with
                | Error e -> failtest (Collect.describe e)
                | Ok changes ->
                    let found = Rules.evaluate changes
                    Expect.exists found (fun f -> f.Severity = Severity.Error) (messages found)
        ]

/// With limits that the repository exceeds, a change of a project is an error and one of a test is not.
let private limited name (limits: Collect.SearchLimits) =
    testCase name
    <| fun () ->
        for path, text, severity in
            [
                auth, csproj packages (propertyGroup "<A>1</A>"), Severity.Error
                testFile, test "T" [ "A"; "B"; "C" ], Severity.Warning
                testFile, test "T" [ "A" ], Severity.Error
            ] do
            use repo = FixtureRepo.CreateFrom original
            repo.Write(path, text)

            match
                Collect.runWith limits Settings.defaults Rules.scannerFor (repo.Open()) "main" None
                |> Async.RunSynchronously
            with
            | Error e -> failtest (Collect.describe e)
            | Ok changes ->
                let found =
                    Rules.evaluate changes
                    |> List.filter (fun f -> f.Message.Contains "project files")

                Expect.isNonEmpty found path

                for f in found do
                    Expect.equal f.Severity severity path

[<Tests>]
let limitTests =
    testList
        "Still run: limits"
        [
            limited
                "too many project files"
                { Collect.defaultLimits with
                    ProjectFiles = 0
                }
            limited
                "project files that say too much"
                { Collect.defaultLimits with
                    ProjectWork = 3
                }
        ]
