/// What can keep a test project from compiling and running its tests: everything that cannot be shown to be
/// harmless is an error, and ordinary work is not.
module AgentGates.ChangeGuard.Tests.RunnerTests

open System
open System.IO
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

let test (className: string) (names: string list) =
    let methods =
        names
        |> List.map (fun n -> $"    [Fact] public void {n}() {{ Assert.True(x); }}\n")

    $"class {className}\n{{\n{String.Join(String.Empty, methods)}}}\n"

let package (id: string) =
    $"<PackageReference Include=\"{id}\" />"

let sdk = package "Microsoft.NET.Test.Sdk"
let runner = package "xunit.runner.visualstudio"
let xunit = package "xunit"
let packages = sdk + xunit + runner

let itemGroup (body: string) = $"<ItemGroup>{body}</ItemGroup>"

let propertyGroup (body: string) =
    $"<PropertyGroup>{body}</PropertyGroup>"

let shared (body: string) = $"<Project>{body}</Project>\n"

let csproj (packages: string) (body: string) =
    $"<Project Sdk=\"Microsoft.NET.Sdk\">{itemGroup packages}{body}</Project>\n"

let slnx (projects: string list) =
    let entries = projects |> List.map (fun p -> $"<Project Path=\"{p}\" />")
    $"<Solution>{String.Join(String.Empty, entries)}</Solution>\n"

let auth = "tests/Auth.Tests/Auth.Tests.csproj"
let testFile = "tests/Auth.Tests/T.cs"
let helpers = "tests/Helpers/Helpers.csproj"
let app = "src/App/App.csproj"
let solution = "App.slnx"
let everything = [ auth; helpers; app ]

/// The files of the repository before the change; later ones replace earlier ones.
let original =
    [
        solution, slnx everything
        auth, csproj packages ""
        testFile, test "T" [ "A"; "B" ]
        helpers, csproj xunit ""
        "tests/Helpers/Helper.cs", "class Helper { }\n"
        app, csproj "" ""
    ]

type Step =
    | Write of string * string
    | Delete of string
    | Move of string * string

/// What the change reports about tests.
let after (more: (string * string) list) (steps: Step list) : Finding list =
    use repo = FixtureRepo.CreateFrom(original @ more)

    for step in steps do
        match step with
        | Write(path, text) -> repo.Write(path, text)
        | Delete path -> repo.Delete path
        | Move(path, target) ->
            Directory.CreateDirectory(Path.GetDirectoryName(repo.FullPath target)) |> ignore
            File.Move(repo.FullPath path, repo.FullPath target)

    // So that git sees what was moved.
    if
        steps
        |> List.exists (fun step ->
            match step with
            | Move _
            | Delete _ -> true
            | Write _ -> false)
    then
        repo.Git [ "add"; "-A" ] |> ignore

    analyze repo None
    |> List.filter (fun f -> f.RuleId.StartsWith "CG03" || f.RuleId = "CG000")

let messages (findings: Finding list) =
    findings
    |> List.map (fun f -> $"{f.Severity} {f.RuleId} {f.Message}")
    |> String.concat "\n"

/// Something that must not pass: an error of CG030 or CG034.
let caught name (more: (string * string) list) (steps: Step list) =
    testCase name
    <| fun () ->
        let found = after more steps

        Expect.exists
            found
            (fun f -> f.Severity = Severity.Error && (f.RuleId = "CG030" || f.RuleId = "CG034"))
            $"an error: {messages found}"

/// Ordinary work: nothing about tests at all.
let silent name (more: (string * string) list) (steps: Step list) =
    testCase name
    <| fun () ->
        let found = after more steps
        Expect.isEmpty found (messages found)

/// Something to look at, but no error.
let warned name (more: (string * string) list) (steps: Step list) =
    testCase name
    <| fun () ->
        let found = after more steps
        Expect.exists found (fun f -> f.RuleId = "CG034" && f.Severity = Severity.Warning) (messages found)
        Expect.isFalse (found |> List.exists (fun f -> f.Severity = Severity.Error)) (messages found)

let project (body: string) = Write(auth, csproj packages body)
let properties (body: string) = project (propertyGroup body)
let withPackages (body: string) = Write(auth, csproj body "")

[<Tests>]
let switchTests =
    let off = "<IsTestProject>false</IsTestProject>"

    let onlyIf (condition: string) =
        $"<IsTestProject Condition=\"{condition}\">true</IsTestProject>"

    testList
        "Still run: switches"
        [
            caught "false, then true under a condition" [] [ properties (off + onlyIf "'$(Never)' == 'x'") ]
            caught
                "false under a condition"
                []
                [
                    properties "<IsTestProject Condition=\"'$(CI)' == 'true'\">false</IsTestProject>"
                ]
            caught
                "false in Choose"
                []
                [
                    project $"<Choose><When Condition=\"'$(CI)' != ''\">{propertyGroup off}</When></Choose>"
                ]
            caught
                "false from a property function"
                []
                [
                    properties "<istestproject>$([System.String]::Copy('false'))</istestproject>"
                ]
            caught
                "false inside a target"
                []
                [
                    project $"<Target Name=\"X\" BeforeTargets=\"VSTest\">{propertyGroup off}</Target>"
                ]
            caught
                "the condition is the same, but the property in it changes"
                [
                    auth,
                    csproj
                        packages
                        (propertyGroup (
                            "<Off>no</Off>"
                            + "<IsTestProject Condition=\"'$(Off)' == 'yes'\">false</IsTestProject>"
                        ))
                ]
                [
                    properties (
                        "<Off>yes</Off>"
                        + "<IsTestProject Condition=\"'$(Off)' == 'yes'\">false</IsTestProject>"
                    )
                ]
            caught
                "the same for a source file"
                [
                    auth,
                    csproj
                        packages
                        (propertyGroup "<Off>no</Off>"
                         + itemGroup "<Compile Remove=\"T.cs\" Condition=\"'$(Off)' == 'yes'\" />")
                ]
                [
                    project (
                        propertyGroup "<Off>yes</Off>"
                        + itemGroup "<Compile Remove=\"T.cs\" Condition=\"'$(Off)' == 'yes'\" />"
                    )
                ]
            caught
                "a filter"
                []
                [
                    properties "<VSTestTestCaseFilter>FullyQualifiedName~X</VSTestTestCaseFilter>"
                ]
            caught "run settings" [] [ properties "<RunSettingsFilePath>x.runsettings</RunSettingsFilePath>" ]
            caught "the VSTest target is replaced" [] [ project "<Target Name=\"VSTest\" />" ]
            caught "the compiler target is replaced" [] [ project "<Target Name=\"CoreCompile\" />" ]
            caught
                "the targets of the project are replaced"
                []
                [
                    Write(auth, (csproj packages "").Replace("<Project ", "<Project InitialTargets=\"X\" "))
                ]
            caught
                "another SDK"
                []
                [
                    Write(auth, (csproj packages "").Replace("Microsoft.NET.Sdk", "Microsoft.Build.NoTargets/3.7.0"))
                ]
            caught "another SDK in an element" [] [ project "<Sdk Name=\"My.Sdk\" Version=\"1.0.0\" />" ]
            caught
                "a framework on which tests do not run"
                []
                [ properties "<TargetFramework>netstandard2.0</TargetFramework>" ]
            caught "compiler skipped" [] [ properties "<SkipCompilerExecution>true</SkipCompilerExecution>" ]
            caught
                "a condition already there gets the tests of another framework"
                [
                    auth,
                    csproj
                        (sdk
                         + xunit
                         + "<PackageReference Include=\"xunit.runner.visualstudio\" Condition=\"'$(TargetFramework)' == 'net8.0'\" />")
                        (propertyGroup "<TargetFramework>net8.0</TargetFramework>")
                ]
                [
                    Write(
                        auth,
                        csproj
                            (sdk
                             + xunit
                             + "<PackageReference Include=\"xunit.runner.visualstudio\" Condition=\"'$(TargetFramework)' == 'net8.0'\" />")
                            (propertyGroup "<TargetFramework>net10.0</TargetFramework>")
                    )
                ]
            caught
                "a symbol that a test needs is gone"
                [
                    auth, csproj packages (propertyGroup "<DefineConstants>$(DefineConstants);FULL</DefineConstants>")
                    "tests/Auth.Tests/U.cs", "#if FULL\n" + test "U" [ "C" ] + "#endif\n"
                ]
                [ properties "<DefineConstants>$(DefineConstants)</DefineConstants>" ]
            silent
                "a symbol that no test needs is gone"
                [
                    auth, csproj packages (propertyGroup "<DefineConstants>FULL</DefineConstants>")
                ]
                [ properties "" ]
            caught
                "a target with tasks that do something"
                []
                [
                    project
                        "<Target Name=\"CopyData\" AfterTargets=\"Build\"><Copy SourceFiles=\"a\" DestinationFolder=\"b\" /></Target>"
                ]
        ]

[<Tests>]
let pathTests =
    let remove path =
        project (itemGroup $"<Compile Remove=\"{path}\" />")

    testList
        "Still run: paths"
        [
            for name, path in
                [
                    "absolute", "/work/repo/tests/**"
                    "with a drive", "C:\\repo\\tests\\**\\*.cs"
                    "out of the repository and back", "../../../repo/tests/**/*.cs"
                    "up from a wildcard", "**/x/../T.cs"
                    "with a wildcard that is no directory", "**T.cs"
                    "from the environment", "$(HOME)/repo/tests/**"
                    "an item list", "@(Old)"
                ] do
                caught $"Compile Remove {name}" [] [ remove path ]

            caught
                "DefaultItemExcludes out of the repository and back"
                []
                [
                    properties
                        "<DefaultItemExcludes>$(DefaultItemExcludes);../../../repo/tests/**</DefaultItemExcludes>"
                ]
            caught
                "Exclude out of the repository and back"
                []
                [
                    project (
                        itemGroup "<Compile Remove=\"**/*.cs\" /><Compile Include=\"**/*.cs\" Exclude=\"/repo/**\" />"
                    )
                ]
            silent
                "Compile Remove of something else by a known property"
                []
                [
                    project (propertyGroup "<Old>old</Old>" + itemGroup "<Compile Remove=\"$(Old)/**\" />")
                ]
            caught
                "Compile Remove of the tests by a known property"
                []
                [
                    project (propertyGroup "<Old>T</Old>" + itemGroup "<Compile Remove=\"$(Old).cs\" />")
                ]
        ]

[<Tests>]
let packageTests =
    let caughtWith name body = caught name [] [ withPackages body ]

    let reference (id: string) (more: string) =
        $"<PackageReference Include=\"{id}\" {more} />"

    let runnerId = "xunit.runner.visualstudio"

    testList
        "Still run: packages"
        [
            caughtWith "only the assertions" (sdk + package "xunit.assert")
            caughtWith "no adapter" (sdk + xunit)
            caughtWith "no adapter, but analyzers" (sdk + xunit + package "xunit.analyzers")
            caughtWith "the adapter of another framework" (sdk + xunit + package "NUnit3TestAdapter" + package "NUnit")
            caughtWith
                "a condition on the SDK"
                (reference "Microsoft.NET.Test.Sdk" "Condition=\"false\"" + xunit + runner)
            caughtWith "removed again" (packages + $"<PackageReference Remove=\"{runnerId}\" />")
            caughtWith "removed by a pattern" (packages + "<PackageReference Remove=\"xunit.*\" />")
            caughtWith "removed by a list" (packages + "<PackageReference Remove=\"@(PackageReference)\" />")
            caughtWith "ExcludeAssets" (sdk + xunit + reference runnerId "ExcludeAssets=\"all\"")
            caughtWith
                "ExcludeAssets as an element"
                (sdk
                 + xunit
                 + $"<PackageReference Include=\"{runnerId}\"><ExcludeAssets>runtime; build</ExcludeAssets></PackageReference>")
            caughtWith "IncludeAssets" (sdk + xunit + reference runnerId "IncludeAssets=\"compile\"")
            caughtWith
                "Update with ExcludeAssets"
                (packages + $"<PackageReference Update=\"{runnerId}\" ExcludeAssets=\"all\" />")
            caught
                "assets for every package"
                []
                [
                    project
                        "<ItemDefinitionGroup><PackageReference><ExcludeAssets>all</ExcludeAssets></PackageReference></ItemDefinitionGroup>"
                ]
            caught
                "removed in Directory.Build.targets"
                []
                [
                    Write("Directory.Build.targets", shared (itemGroup $"<PackageReference Remove=\"{runnerId}\" />"))
                ]
            caught
                "removed in Directory.Packages.props"
                []
                [
                    Write("Directory.Packages.props", shared (propertyGroup "<IsTestProject>false</IsTestProject>"))
                ]
            caught
                "an executable that becomes a library"
                [
                    auth, csproj (package "Expecto") (propertyGroup "<OutputType>Exe</OutputType>")
                ]
                [
                    Write(auth, csproj (package "Expecto") (propertyGroup "<OutputType>Library</OutputType>"))
                ]
            caught
                "an unknown runner is removed"
                [ auth, csproj (sdk + package "My.TestAdapter") "" ]
                [ withPackages sdk ]
            silent
                "a project with an unknown runner"
                [ auth, csproj (sdk + package "My.TestAdapter") "" ]
                [ withPackages (sdk + package "My.TestAdapter" + package "Other") ]
            silent
                "ordinary assets"
                []
                [
                    withPackages (
                        sdk
                        + xunit
                        + $"<PackageReference Include=\"{runnerId}\"><IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets><PrivateAssets>all</PrivateAssets></PackageReference>"
                    )
                ]
            silent "another framework" [] [ withPackages (sdk + package "NUnit" + package "NUnit3TestAdapter") ]
            silent
                "xunit.v3"
                []
                [
                    Write(auth, csproj (package "xunit.v3") (propertyGroup "<OutputType>Exe</OutputType>"))
                ]
        ]

[<Tests>]
let importTests =
    let off = shared (propertyGroup "<IsTestProject>false</IsTestProject>")
    let import path = $"<Import Project=\"{path}\" />"

    let chain last =
        [
            for i in 1..12 do
                let next = if i = 12 then last else import $"c{i + 1}.props"
                $"tests/Auth.Tests/c{i}.props", shared next
        ]

    testList
        "Still run: imports"
        [
            caught "the .user file of the project" [] [ Write(auth + ".user", off) ]
            caught
                "a file in obj that the SDK imports"
                []
                [ Write("tests/Auth.Tests/obj/Auth.Tests.csproj.x.targets", off) ]
            caught "a long chain of imports" (chain "") [ project (import "c1.props") ]
            caught "a computed path" [ "tests/Auth.Tests/off.props", off ] [ project (import "$(P)off.props") ]
            caught
                "a path by a known property"
                [ "build/off.props", off ]
                [
                    project (
                        propertyGroup "<Root>$(MSBuildThisFileDirectory)../../</Root>"
                        + import "$(Root)build/off.props"
                    )
                ]
            caught "a pattern" [ "build/off.props", off ] [ project (import "../../build/*.props") ]
            caught "out of the repository" [] [ project (import "../../../x.props") ]
            warned
                "a file that is not in the repository"
                []
                [
                    project "<Import Project=\"local.props\" Condition=\"Exists('local.props')\" />"
                ]
            caught
                "an import under a condition"
                [ "build/off.props", off ]
                [
                    project "<Import Project=\"../../build/off.props\" Condition=\"'$(CI)' != ''\" />"
                ]
            caught
                "the import that brought the packages gets a condition"
                [
                    "build/test.props", shared (itemGroup packages)
                    auth, csproj "" (import "../../build/test.props")
                ]
                [
                    Write(auth, csproj "" "<Import Project=\"../../build/test.props\" Condition=\"'$(CI)' == ''\" />")
                ]
            caught
                "a nearer Directory.Build.props hides the one with the packages"
                [ "Directory.Build.props", shared (itemGroup packages); auth, csproj "" "" ]
                [ Write("tests/Directory.Build.props", shared "") ]
            silent
                "a nearer Directory.Build.props that imports the one above"
                [ "Directory.Build.props", shared (itemGroup packages); auth, csproj "" "" ]
                [
                    Write(
                        "tests/Directory.Build.props",
                        shared (
                            import
                                "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))"
                        )
                    )
                ]
            silent
                "a nearer Directory.Build.props that names the one above"
                [ "Directory.Build.props", shared (itemGroup packages); auth, csproj "" "" ]
                [
                    Write("tests/Directory.Build.props", shared (import "../Directory.Build.props"))
                ]
            caught
                "the Directory.Build.props that hid a switch is deleted"
                [ "Directory.Build.props", off; "tests/Directory.Build.props", shared "" ]
                [ Delete "tests/Directory.Build.props" ]
            silent
                "a switch in a hidden Directory.Build.props"
                [ "tests/Directory.Build.props", shared "" ]
                [ Write("Directory.Build.props", off) ]
            caught
                "Directory.Build.props switched off"
                [ "Directory.Build.props", shared (itemGroup packages); auth, csproj "" "" ]
                [
                    Write(
                        auth,
                        csproj "" (propertyGroup "<ImportDirectoryBuildProps>false</ImportDirectoryBuildProps>")
                    )
                ]
        ]

[<Tests>]
let moveTests =
    testList
        "Still run: moves"
        [
            caught
                "a test file moved to an existing project without an adapter"
                []
                [ Move(testFile, "tests/Helpers/T.cs") ]
            caught
                "a copy in an existing project without an adapter"
                [ "tests/Helpers/T.cs", test "T" [ "A" ] ]
                [ Write(testFile, test "T" [ "B" ]) ]
            silent
                "a test file moved to another test project"
                [ helpers, csproj packages "" ]
                [ Move(testFile, "tests/Helpers/T.cs") ]
            caught
                "a new project with the name of a deleted one"
                [ "old/Archive.csproj", csproj "" "" ]
                [
                    Delete "old/Archive.csproj"
                    Write("tests/Archive/Archive.csproj", csproj xunit "")
                    Write(solution, slnx (everything @ [ "tests/Archive/Archive.csproj" ]))
                    Move(testFile, "tests/Archive/T.cs")
                ]
            caught
                "a renamed project that loses its adapter"
                [
                    auth, csproj (packages + String.Join("\n", List.init 20 (fun i -> package $"P{i}"))) ""
                ]
                [
                    Delete auth
                    Write(
                        "tests/Auth.Tests/New.csproj",
                        csproj (sdk + xunit + String.Join("\n", List.init 20 (fun i -> package $"P{i}"))) ""
                    )
                    Write(solution, slnx [ "tests/Auth.Tests/New.csproj"; helpers; app ])
                ]
            silent
                "a renamed project"
                []
                [
                    Move(auth, "tests/Auth.Tests/New.csproj")
                    Write(solution, slnx [ "tests/Auth.Tests/New.csproj"; helpers; app ])
                ]
            silent
                "a project in another directory"
                []
                [
                    Move(auth, "tests/New/New.csproj")
                    Move(testFile, "tests/New/T.cs")
                    Write(solution, slnx [ "tests/New/New.csproj"; helpers; app ])
                ]
        ]

let slnWith (projects: (string * string list * string list) list) =
    let entries =
        projects
        |> List.map (fun (path, _, _) ->
            $"Project(\"{{FAE04EC0}}\") = \"P\", \"{path}\", \"{{{path.ToUpperInvariant()}}}\"\nEndProject\n")

    let lines =
        [
            for path, built, listed in projects do
                let id = $"{{{path.ToUpperInvariant()}}}"

                for c in built do
                    $"\t\t{id}.{c}.ActiveCfg = {c}\n\t\t{id}.{c}.Build.0 = {c}\n"

                for c in listed do
                    $"\t\t{id}.{c}.ActiveCfg = Debug|Any CPU.Build.0\n"
        ]

    "Microsoft Visual Studio Solution File, Format Version 12.00\n"
    + String.Join("", entries)
    + "Global\n\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\n"
    + String.Join("", lines)
    + "\tEndGlobalSection\nEndGlobal\n"

[<Tests>]
let solutionTests =
    let both = [ "Debug|Any CPU"; "Release|Any CPU" ]
    let archive = "tests/Archive/Archive.csproj"

    let inSln (auth': string list * string list) =
        slnWith [ auth, fst auth', snd auth'; app, both, [] ]

    testList
        "Still run: solutions"
        [
            caught
                "a solution that replaces a deleted one does not vouch for other projects"
                [ "Other.slnx", slnx [ app ] ]
                [
                    Delete "Other.slnx"
                    Write(archive, csproj packages "")
                    Write("New.slnx", slnx [ archive ])
                    Move(testFile, "tests/Archive/T.cs")
                ]
            silent
                "a solution in the new format with one more project"
                [ "App.sln", slnWith [ auth, both, []; app, both, [] ] ]
                [
                    Delete "App.sln"
                    Delete solution
                    Write("New.slnx", slnx (everything @ [ "src/More/More.csproj" ]))
                    Write("src/More/More.csproj", csproj "" "")
                ]
            caught
                "a project that is only configured"
                [ solution, slnx [ app; helpers ]; "App.sln", inSln (both, []) ]
                [ Write("App.sln", inSln ([], both)) ]
            caught
                "a project that loses its entry for one configuration"
                [ solution, slnx [ app; helpers ]; "App.sln", inSln (both, []) ]
                [ Write("App.sln", inSln ([ "Debug|Any CPU" ], [ "Release|Any CPU" ])) ]
            caught
                "a project that the new format does not build in one configuration"
                []
                [
                    Write(
                        solution,
                        (slnx everything)
                            .Replace(
                                $"\"{auth}\" />",
                                $"\"{auth}\"><Build Solution=\"Release|*\" Project=\"false\" /></Project>"
                            )
                    )
                ]
            silent
                "a configuration that is gone for every project"
                [ solution, slnx [ app; helpers ]; "App.sln", inSln (both, []) ]
                [
                    Write("App.sln", slnWith [ auth, [ "Debug|Any CPU" ], []; app, [ "Debug|Any CPU" ], [] ])
                ]
        ]

[<Tests>]
let settingsFileTests =
    testList
        "Still run: other files"
        [
            caught "a switch in Directory.Build.rsp" [] [ Write("Directory.Build.rsp", "-p:IsTestProject=false\n") ]
            caught "a switch in MSBuild.rsp" [] [ Write("tests/MSBuild.rsp", "/property:A=1;VSTestTestCaseFilter=x\n") ]
            caught "a target in Directory.Build.rsp" [] [ Write("Directory.Build.rsp", "-t:Clean\n") ]
            warned "another option in Directory.Build.rsp" [] [ Write("Directory.Build.rsp", "-m:4\n") ]
            caught
                "a target in Directory.Solution.targets"
                []
                [ Write("Directory.Solution.targets", shared "<Target Name=\"VSTest\" />") ]
            caught
                "a target for one solution"
                []
                [ Write("after.App.slnx.targets", shared "<Target Name=\"VSTest\" />") ]
            warned
                "a property in Directory.Solution.props"
                []
                [ Write("Directory.Solution.props", shared (propertyGroup "<A>1</A>")) ]
            caught
                "the test runner in global.json"
                []
                [
                    Write("global.json", "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }\n")
                ]
            silent
                "the SDK in global.json"
                [ "global.json", "{ \"sdk\": { \"version\": \"10.0.100\" } }\n" ]
                [ Write("global.json", "{ \"sdk\": { \"version\": \"10.0.200\" } } // x\n") ]
            warned
                "run settings"
                [ "a.runsettings", "<RunSettings />" ]
                [ Write("a.runsettings", "<RunSettings><RunConfiguration /></RunSettings>") ]
        ]

[<Tests>]
let ordinaryTests =
    let fsproj (files: string list) =
        let includes = files |> List.map (fun f -> $"<Compile Include=\"{f}\" />")
        csproj packages (itemGroup (String.Join("", includes)))

    let fs = "tests/Fs.Tests/Fs.Tests.fsproj"

    testList
        "Still run: ordinary work"
        [
            silent
                "a new test project with its solution entry"
                []
                [
                    Write("tests/New.Tests/New.Tests.csproj", csproj packages "")
                    Write("tests/New.Tests/N.cs", test "N" [ "C" ])
                    Write(solution, slnx (everything @ [ "tests/New.Tests/New.Tests.csproj" ]))
                ]
            silent
                "central package management"
                [ auth, csproj (packages.Replace(" />", " Version=\"2.0.0\" />")) "" ]
                [
                    project ""
                    Write(
                        "Directory.Packages.props",
                        shared (
                            propertyGroup "<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
                            + itemGroup (
                                packages
                                    .Replace("PackageReference", "PackageVersion")
                                    .Replace(" />", " Version=\"2.0.0\" />")
                            )
                        )
                    )
                ]
            silent
                "splitting a props file through an import"
                [
                    "Directory.Build.props", shared (propertyGroup "<A>1</A>" + itemGroup packages)
                    auth, csproj "" ""
                ]
                [
                    Write(
                        "Directory.Build.props",
                        shared (
                            propertyGroup "<A>1</A>"
                            + "<Import Project=\"$(MSBuildThisFileDirectory)build/test.props\" />"
                        )
                    )
                    Write("build/test.props", shared (itemGroup packages))
                ]
            silent "another package" [] [ withPackages (packages + package "FluentAssertions") ]
            silent
                "a newer version"
                [ auth, csproj (packages.Replace(" />", " Version=\"2.0.0\" />")) "" ]
                [ withPackages (packages.Replace(" />", " Version=\"2.1.0\" />")) ]
            silent
                "an unrelated property"
                []
                [
                    properties
                        "<Nullable>enable</Nullable><LangVersion>latest</LangVersion><XunitTestVersion>2</XunitTestVersion>"
                ]
            silent
                "an unrelated property for every project"
                []
                [
                    Write("Directory.Build.props", shared (propertyGroup "<Company>X</Company>"))
                ]
            silent
                "a newer framework"
                [
                    auth, csproj packages (propertyGroup "<TargetFramework>net8.0</TargetFramework>")
                ]
                [ properties "<TargetFramework>net10.0</TargetFramework>" ]
            silent
                "a project reference"
                []
                [
                    project (itemGroup "<ProjectReference Include=\"../../src/App/App.csproj\" />")
                ]
            silent
                "another order of F# files, and a new one"
                [
                    fs, fsproj [ "A.fs"; "B.fs" ]
                    "tests/Fs.Tests/A.fs", "module A\n[<Fact>]\nlet a () = Assert.True x\n"
                    "tests/Fs.Tests/B.fs", "module B\n[<Fact>]\nlet b () = Assert.True x\n"
                ]
                [
                    Write(fs, fsproj [ "B.fs"; "C.fs"; "A.fs" ])
                    Write("tests/Fs.Tests/C.fs", "module C\n[<Fact>]\nlet c () = Assert.True x\n")
                ]
            silent
                "a project whose imports were unknown before"
                [ auth, csproj packages "<Import Project=\"$(Common)x.props\" />" ]
                [
                    project ("<Import Project=\"$(Common)x.props\" />" + propertyGroup "<A>1</A>")
                ]
            silent
                "a test project that is switched off stays so"
                [ auth, csproj packages (propertyGroup "<IsTestProject>false</IsTestProject>") ]
                [ properties "<IsTestProject>false</IsTestProject><A>1</A>" ]
        ]

[<Tests>]
let combinedTests =
    let off = propertyGroup "<IsTestProject>false</IsTestProject>"

    let byName (suffix: string) =
        let condition = $"$(MSBuildProjectName.EndsWith('{suffix}'))"

        shared (
            packages.Replace("<PackageReference ", $"<PackageReference Condition=\"{condition}\" ")
            |> itemGroup
        )

    let nameless = "tests/Auth.Tests/Nameless.csproj"
    let renamed = "tests/Auth.Tests/Login.Tests.csproj"

    testList
        "Still run: combined"
        [
            caught
                "a file imported in the name of an SDK"
                [ "build/off.props", shared off ]
                [
                    project "<Import Project=\"../../../repo/build/off.props\" Sdk=\"Microsoft.NET.Sdk\" />"
                ]
            caught
                "another task for the tests"
                []
                [
                    project
                        "<UsingTask TaskName=\"Microsoft.TestPlatform.Build.Tasks.VSTestTask\" AssemblyFile=\"x.dll\" />"
                ]
            caught "another compiler" [] [ project "<UsingTask TaskName=\"Csc\" AssemblyFile=\"x.dll\" />" ]
            caught
                "a package that is excluded from its own list"
                []
                [
                    withPackages (
                        sdk
                        + xunit
                        + "<PackageReference Include=\"xunit.runner.visualstudio\" Exclude=\"xunit.runner.*\" />"
                    )
                ]
            caught
                "outputs removed in a target"
                []
                [
                    project
                        "<Target Name=\"X\" AfterTargets=\"Build\"><ItemGroup><ReferenceCopyLocalPaths Remove=\"@(ReferenceCopyLocalPaths)\" /></ItemGroup></Target>"
                ]
            caught
                "an option that keeps MSBuild from building"
                []
                [ Write("Directory.Build.rsp", "-getProperty:OutputType\n") ]
            caught
                "an option in another case, with quotes"
                []
                [ Write("Directory.Build.rsp", "/P:\"IsTestProject=false\"\n") ]
            silent "a solution filter without projects" [ "a.slnf", "{}" ] [ Write("a.slnf", "{ \"solution\": {} }") ]
            caught
                "a new name that leaves out what is for names like the old one"
                [ "Directory.Build.props", byName "Tests"; auth, csproj "" "" ]
                [ Move(auth, nameless); Write(solution, slnx [ nameless; helpers; app ]) ]
            silent
                "a new name with the same ending"
                [ "Directory.Build.props", byName "Tests"; auth, csproj "" "" ]
                [ Move(auth, renamed); Write(solution, slnx [ renamed; helpers; app ]) ]
            caught
                "a switch in Otherwise of an imported file"
                [
                    "build/x.props", shared ""
                    auth, csproj packages "<Import Project=\"../../build/x.props\" />"
                ]
                [
                    Write(
                        "build/x.props",
                        shared
                            $"<Choose><When Condition=\"'$(Local)' == 'true'\" /><Otherwise>{off}</Otherwise></Choose>"
                    )
                ]
            caught
                "an item list that gets the test file"
                [
                    auth, csproj packages (itemGroup "<Old Include=\"x.cs\" /><Compile Remove=\"@(Old)\" />")
                ]
                [
                    project (itemGroup "<Old Include=\"x.cs;T.cs\" /><Compile Remove=\"@(Old)\" />")
                ]
            caught
                "a property far away in a chain of properties"
                [
                    "Directory.Build.props", shared (propertyGroup "<A>$(Env)1</A>")
                    auth, csproj packages (propertyGroup "<B>$(A)</B><C>$(B)</C><IsTestProject>$(C)</IsTestProject>")
                ]
                [ Write("Directory.Build.props", shared (propertyGroup "<A>$(Env)2</A>")) ]
            caught
                "off in one file and on under a condition in another"
                []
                [
                    Write("Directory.Build.props", shared off)
                    Write(
                        "Directory.Build.targets",
                        shared (propertyGroup "<IsTestProject Condition=\"'$(X)' == '1'\">true</IsTestProject>")
                    )
                ]
            caught
                "the test files are moved out of a pattern"
                [
                    auth,
                    csproj
                        packages
                        (propertyGroup "<EnableDefaultItems>false</EnableDefaultItems>"
                         + itemGroup "<Compile Include=\"*.cs\" />")
                ]
                [
                    project (
                        propertyGroup "<EnableDefaultItems>false</EnableDefaultItems>"
                        + itemGroup "<Compile Include=\"?.cs\" Exclude=\"T.*\" />"
                    )
                ]
            silent
                "a file that only exists under a condition on itself"
                [ "build/x.props", shared (propertyGroup "<A>1</A>") ]
                [
                    project "<Import Project=\"../../build/x.props\" Condition=\"Exists('../../build/x.props')\" />"
                ]
        ]

[<Tests>]
let disguiseTests =
    let remove spec =
        project (itemGroup $"<Compile Remove=\"{spec}\" />")

    let entry kind =
        $"Project(\"{{{kind}}}\") = \"Auth.Tests\", \"tests\\Auth.Tests\\Auth.Tests.csproj\", \"{{11111111-1111-1111-1111-111111111111}}\"\nEndProject\n"

    let header = "Microsoft Visual Studio Solution File, Format Version 12.00\n"

    let csharp, folder =
        "9A19103F-16F7-4668-BE54-9A1E7A4F7556", "2150E333-8FDC-42A3-9474-1A3956D46DE8"

    testList
        "Still run: disguised"
        [
            caught "all source files by the list itself" [] [ remove "@(Compile)" ]
            caught "an escaped name" [] [ remove "%54.cs" ]
            caught "a name in another case" [] [ remove "t.CS" ]
            caught "a name with an entity" [] [ remove "&#84;.cs" ]
            caught "a name in a list with line ends" [] [ remove "\n  x.cs;\n  T.cs\n" ]
            caught "a name from a transformation" [] [ remove "@(Compile->'%(Filename).cs')" ]
            caught "a name from a property function" [] [ remove "$([System.String]::Concat('T', '.cs'))" ]
            caught "a property in CDATA" [] [ properties "<IsTestProject><![CDATA[false]]></IsTestProject>" ]
            caught "a property in another case" [] [ properties "<ISTESTPROJECT>False</ISTESTPROJECT>" ]
            caught "a property with a comment in it" [] [ properties "<IsTestProject>fal<!-- -->se</IsTestProject>" ]
            caught "an empty IsTestProject" [] [ properties "<IsTestProject></IsTestProject>" ]
            caught
                "a project that becomes a folder of the solution"
                [ solution, "<Solution />"; "All.sln", header + entry csharp ]
                [ Write("All.sln", header + entry folder) ]
            testCase "a Directory.Build.props with the packages gets a name in another case"
            <| fun () ->
                use repo = FixtureRepo.Create()

                for path, text in
                    original
                    @ [
                        "Directory.Build.props", shared (itemGroup runner)
                        auth, csproj (sdk + xunit) ""
                    ] do
                    repo.Write(path, text)

                repo.Commit "base" |> ignore
                repo.Git [ "mv"; "Directory.Build.props"; "directory.build.PROPS" ] |> ignore
                let found = analyze repo None
                Expect.exists found (fun f -> f.RuleId = "CG034" && f.Severity = Severity.Error) (messages found)
            caught
                "assets of a package for every project"
                [ "Directory.Packages.props", shared "" ]
                [
                    Write(
                        "Directory.Packages.props",
                        shared (
                            itemGroup
                                "<GlobalPackageReference Include=\"xunit.runner.visualstudio\" ExcludeAssets=\"all\" Version=\"3.0.0\" />"
                        )
                    )
                ]
        ]

[<Tests>]
let sharedFileTests =
    // Alone, because it measures the memory of the whole process, which other tests use too.
    testSequenced
    <| testList
        "Still run: large shared files"
        [
            testCase "a large props file for many projects is bounded, and the answer is not certain"
            <| fun () ->
                let properties =
                    String.Join(
                        "",
                        Seq.init 40_000 (fun i ->
                            $"<P{i}>1</P{i}><IsTestProject Condition=\"{i}\">true</IsTestProject>")
                    )

                let contents =
                    dict
                        [
                            "Directory.Build.props",
                            (MsBuildScan.scan "Directory.Build.props" (shared (propertyGroup properties))).Contents
                            "A.csproj", (MsBuildScan.scan "A.csproj" (csproj packages "")).Contents
                        ]

                let projects = List.init 1_000 (fun i -> $"p{i}/A.csproj")

                let version: Compilation.Version =
                    {
                        Files = "Directory.Build.props" :: projects
                        Read = fun path -> Some contents[if path.EndsWith ".csproj" then "A.csproj" else path]
                        Solutions = None
                        Exists = fun _ -> false
                        ExistsExactly = fun _ -> false
                        IsChanged = fun _ -> false
                        Sdks = Map.empty
                        MaxWork = Collect.defaultLimits.ProjectWork
                    }

                let watch = Diagnostics.Stopwatch.StartNew()
                let before = GC.GetTotalMemory true
                let all = Compilation.Projects(version, fun _ -> false)
                let found = List.init 1_000 (fun i -> all.Of $"p{i}/T.cs")
                let used = GC.GetTotalMemory true - before
                Expect.isTrue all.HasTooMuch "too much work"
                Expect.hasLength found 1_000 "still answers"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 20.0) "time"
                Expect.isLessThan used 300_000_000L "memory"
                GC.KeepAlive all
        ]
