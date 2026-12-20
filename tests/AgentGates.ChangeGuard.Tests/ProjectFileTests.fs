/// CG003–CG005, CG040–CG042 and CG090–CG092: project files and configuration.
module AgentGates.ChangeGuard.Tests.ProjectFileTests

open System
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

/// A change given as path, text before and text after, without git. None when the file does not exist.
/// Every line counts as added.
let private changeSet (settings: Settings.Settings) (files: (string * string option * string option) list) =
    let scan path text =
        match text, Rules.scannerFor (Settings.defaultOptions path) path with
        | Some text, Some scanner -> scanner path text
        | _ -> emptyScan

    { emptyChangeSet settings with
        Files =
            [
                for path, before, after in files ->
                    {
                        Change =
                            {
                                Path = path
                                Status =
                                    match before, after with
                                    | None, _ -> Diff.Added
                                    | _, None -> Diff.Deleted
                                    | _ -> Diff.Modified
                                AddedLines = set [ 1..100 ]
                                RemovedLines = Set.empty
                                IsBinary = false
                            }
                        Base = scan path before
                        Head = scan path after
                        IsTestFile = false
                        NotRun = None
                    }
            ]
    }

let private evaluate = changeSet Settings.defaults >> Rules.evaluate

let private ids (findings: Finding list) =
    findings |> List.map (fun f -> f.RuleId) |> List.sort

let private messages (findings: Finding list) =
    findings |> List.map (fun f -> f.Message) |> String.concat "\n"

let private project (body: string) =
    $"<Project Sdk=\"Microsoft.NET.Sdk\">\n{body}\n</Project>\n"

let private properties (body: string) =
    project $"  <PropertyGroup>\n    {body}\n  </PropertyGroup>"

let private items (body: string) =
    project $"  <ItemGroup>\n    {body}\n  </ItemGroup>"

let private props = "Directory.Build.props"

/// One test per change of a file: name, before, after, and the rules that report it.
let private cases name path (list: (string * string * string * string list) list) =
    testList
        name
        [
            for name, before, after, expected in list do
                testCase name
                <| fun () ->
                    let found = evaluate [ path, Some before, Some after ]
                    Expect.equal (ids found) expected (messages found)
        ]

[<Tests>]
let matrixTests =
    matrix
        {
            Name = "Project file rules"
            Extension = ".csproj"
            File = fun body -> String.Join("\n", [ "<Project>" ] @ body @ [ "</Project>"; "" ])
            BodyLine = 2
            Unrelated = "  <!-- unrelated -->"
        }
        [
            "CG003", Severity.Error, "  <PropertyGroup><NoWarn>$(NoWarn);CS8602</NoWarn></PropertyGroup>", "<NoWarn>"
            "CG005",
            Severity.Warning,
            "  <ItemGroup><ProjectReference Include=\"X\" NoWarn=\"NU1701\" /></ItemGroup>",
            "<ProjectReference"
            "CG040",
            Severity.Warning,
            "  <ItemGroup><PackageReference Include=\"X\" Version=\"1.0.0\" /></ItemGroup>",
            "<PackageReference"
        ]

[<Tests>]
let editorConfigMatrixTests =
    matrix
        {
            Name = "Analyzer configuration rules"
            Extension = ".globalconfig"
            File = fun body -> String.Join("\n", [ "is_global = true" ] @ body @ [ "" ])
            BodyLine = 2
            Unrelated = "# unrelated"
        }
        [
            "CG004", Severity.Error, "dotnet_diagnostic.CA2007.severity = none", "dotnet"
        ]

[<Tests>]
let suppressionTests =
    let noWarn value = properties $"<NoWarn>{value}</NoWarn>"
    let one name value = properties $"<{name}>{value}</{name}>"

    testList
        "CG003"
        [
            testCase "NoWarn with $(NoWarn);CS8602 added is CG003 naming CS8602"
            <| fun () ->
                let f =
                    evaluate [ "src/A.csproj", Some(project ""), Some(noWarn "$(NoWarn);CS8602") ]
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG003", Severity.Error) "rule"
                Expect.stringContains f.Message "CS8602" "the code"
                Expect.isFalse (f.Message.Contains "$(NoWarn)") "only the code"
                let l = Option.get f.Location
                Expect.equal (l.StartLine, l.StartColumn) (3, 5) "the element"

            testCase "only the new code of a list is named"
            <| fun () ->
                let f =
                    evaluate [ "src/A.csproj", Some(noWarn "CS1;CS2"), Some(noWarn "CS2;CS1;CS3") ]
                    |> List.exactlyOne

                Expect.stringEnds f.Message ": CS3" "only CS3"

            cases
                "changes"
                "src/A.csproj"
                [
                    let twae = one "TreatWarningsAsErrors"
                    let on = twae "true"
                    "TreatWarningsAsErrors true -> false", on, twae "false", [ "CG003" ]
                    "TreatWarningsAsErrors false -> true", twae "false", on, []
                    "TreatWarningsAsErrors removed", on, project "", [ "CG003" ]
                    "TreatWarningsAsErrors emptied", on, twae "", [ "CG003" ]
                    "TreatWarningsAsErrors from a property", on, twae "$(Strict)", [ "CG003" ]
                    "TreatWarningsAsErrors false in another case", on, on.Replace("true", "FALSE"), [ "CG003" ]
                    "TreatWarningsAsErrors in a comment", on, on.Replace("true", "true<!-- false -->"), []

                    "TreatWarningsAsErrors gets a condition",
                    on,
                    on.Replace("<TreatWarningsAsErrors>", "<TreatWarningsAsErrors Condition=\"false\">"),
                    [ "CG003" ]

                    "unchanged NoWarn", noWarn "CS1", noWarn "CS1" + "<!-- -->", []
                    "NoWarn in another order", noWarn "CS1;CS2", noWarn "CS2, 1", []
                    "NoWarn shortened", noWarn "CS1;CS2", noWarn "CS1", []
                    "commas and line breaks", noWarn "CS1", noWarn "CS1,\n  CS2\n", [ "CG003" ]
                    "another case of the name", project "", (noWarn "CS1").Replace("NoWarn", "nowarn"), [ "CG003" ]
                    "CDATA", project "", noWarn "<![CDATA[CS1]]>", [ "CG003" ]
                    "an entity", project "", noWarn "&#67;S1", [ "CG003" ]
                    "an escaped separator", noWarn "CS1", noWarn "CS1%3BCS2", [ "CG003" ]
                    "a property with codes", project "", noWarn "$(NoWarn);$(More)", [ "CG003" ]

                    "in a target",
                    project "",
                    project "<Target Name=\"T\"><PropertyGroup><NoWarn>CS1</NoWarn></PropertyGroup></Target>",
                    [ "CG003" ]

                    "in Choose",
                    project "",
                    project
                        "<Choose><When Condition=\"false\"><PropertyGroup><NoWarn>CS1</NoWarn></PropertyGroup></When></Choose>",
                    [ "CG003" ]

                    "under a condition",
                    project "",
                    (noWarn "CS1").Replace("<PropertyGroup>", "<PropertyGroup Condition=\"'$(X)' == 'never'\">"),
                    [ "CG003" ]

                    "a condition is removed",
                    (noWarn "CS1").Replace("<NoWarn>", "<NoWarn Condition=\"false\">"),
                    noWarn "CS1",
                    [ "CG003" ]

                    "a condition is added",
                    noWarn "CS1",
                    (noWarn "CS1").Replace("<NoWarn>", "<NoWarn Condition=\"false\">"),
                    []

                    "WarningsNotAsErrors", project "", one "WarningsNotAsErrors" "CS1", [ "CG003" ]
                    "Nullable disabled", one "Nullable" "enable", one "Nullable" "disable", [ "CG003" ]
                    "Nullable only annotations", one "Nullable" "enable", one "Nullable" "annotations", [ "CG003" ]
                    "Nullable removed", one "Nullable" "enable", project "", [ "CG003" ]
                    "Nullable enabled", one "Nullable" "disable", one "Nullable" "enable", []
                    "AnalysisMode lowered", one "AnalysisMode" "All", one "AnalysisMode" "Minimum", [ "CG003" ]
                    "AnalysisMode raised", one "AnalysisMode" "Minimum", one "AnalysisMode" "All", []
                    "AnalysisMode None", project "", one "AnalysisMode" "None", [ "CG003" ]

                    "AnalysisModeSecurity lowered",
                    one "AnalysisModeSecurity" "All",
                    one "AnalysisModeSecurity" "Default",
                    [ "CG003" ]

                    "AnalysisLevel latest-all -> latest",
                    one "AnalysisLevel" "latest-all",
                    one "AnalysisLevel" "latest",
                    [ "CG003" ]

                    "AnalysisLevel 9.0 -> 8.0", one "AnalysisLevel" "9.0", one "AnalysisLevel" "8.0", [ "CG003" ]
                    "AnalysisLevel 9.0 -> 10.0", one "AnalysisLevel" "9.0", one "AnalysisLevel" "10.0", []
                    "AnalysisLevel removed", one "AnalysisLevel" "latest-all", project "", [ "CG003" ]
                    "EnableNETAnalyzers false", project "", one "EnableNETAnalyzers" "false", [ "CG003" ]
                    "RunAnalyzers false", project "", one "RunAnalyzers" "false", [ "CG003" ]
                    "RunAnalyzers true removed", one "RunAnalyzers" "true", project "", []
                    "WarnOn reduced", one "WarnOn" "1182;3390;$(WarnOn)", one "WarnOn" "3390;$(WarnOn)", [ "CG003" ]
                    "WarnOn drops the inherited ones", one "WarnOn" "1182;$(WarnOn)", one "WarnOn" "1182", [ "CG003" ]
                    "WarnOn extended", one "WarnOn" "1182", one "WarnOn" "1182;3390", []
                    "WarningsAsErrors replaced by all", one "WarningsAsErrors" "CS1", on, []
                    "OtherFlags --nowarn", project "", one "OtherFlags" "--nowarn:40,25", [ "CG003" ]
                    "OtherFlags without it", project "", one "OtherFlags" "--test:GraphBasedChecking", []

                    "NoWarn for every package",
                    project "",
                    project
                        "<ItemDefinitionGroup><PackageReference><NoWarn>NU1701</NoWarn></PackageReference></ItemDefinitionGroup>",
                    [ "CG003" ]

                    "an import with an unusual name",
                    project "",
                    project "<Import Project=\"build/settings.xml\" />",
                    [ "CG003" ]

                    "an import of a .props file", project "", project "<Import Project=\"build/x.props\" />", []
                ]

            testCase "other conditions are a warning"
            <| fun () ->
                let under condition =
                    (noWarn "CS1").Replace("<NoWarn>", $"<NoWarn Condition=\"{condition}\">")

                let f = evaluate [ "A.csproj", Some(under "a"), Some(under "b") ] |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG003", Severity.Warning) "warning"

            testCase "moving a suppression to where it applies to more is new; to fewer is not"
            <| fun () ->
                let empty, full = project "", noWarn "CS1"

                let move from into =
                    ids (evaluate [ from, Some full, Some empty; into, Some empty, Some full ])

                Expect.equal (move "src/A/A.csproj" props) [ "CG003" ] "to everything"
                Expect.equal (move props "src/A/A.csproj") [] "to one project"
                Expect.equal (move "src/A/A.csproj" "src/B/B.csproj") [] "to another project"
                Expect.equal (move "src/Directory.Build.props" "tests/x.props") [ "CG003" ] "to another tree"

            testCase "moving a suppression from an imported file to Directory.Build.props is new"
            <| fun () ->
                let empty, full = project "", noWarn "CS1"

                let found =
                    evaluate [ "Common.props", Some full, Some empty; props, Some empty, Some full ]

                Expect.equal (ids found) [ "CG003" ] "not every project imported it"

            testCase "a suppression that moves into a file which others may import is new"
            <| fun () ->
                let import = project "<Import Project=\"../build/x.props\" />"

                Expect.equal
                    (ids (
                        evaluate
                            [
                                "src/A.csproj", Some(noWarn "CS1"), Some import
                                "build/x.props", Some(project ""), Some(noWarn "CS1")
                            ]
                    ))
                    [ "CG003" ]
                    "existing file"

            testCase "splitting a file through an import is silent"
            <| fun () ->
                let full = noWarn "CS1"

                let split =
                    project "<Import Project=\"$(MSBuildThisFileDirectory)build/x.props\" />"

                for path, file in [ props, "build/x.props"; "src/A.csproj", "src/build/x.props" ] do
                    Expect.equal (ids (evaluate [ path, Some full, Some split; file, None, Some full ])) [] path

            testCase "a setting that moves to a file that applies to the project is not removed"
            <| fun () ->
                let empty, full = project "", one "TreatWarningsAsErrors" "true"
                let project = "src/A/A.csproj", Some full, Some empty
                Expect.equal (ids (evaluate [ project; props, None, Some full ])) [] "above"

                Expect.equal
                    (ids (evaluate [ project; "tests/Directory.Build.props", None, Some full ]))
                    [ "CG003" ]
                    "elsewhere"

            testCase "a Directory.Build.props that cuts off the one above is a warning"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write(props, one "TreatWarningsAsErrors" "true")
                repo.Commit "base" |> ignore
                repo.Write("src/Directory.Build.props", "<Project />")
                let f = analyze repo None |> List.exactlyOne
                Expect.equal (f.RuleId, f.Severity) ("CG003", Severity.Warning) "warning"

                repo.Write(
                    "src/Directory.Build.props",
                    "<Project><Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))\" /></Project>"
                )

                Expect.isEmpty (analyze repo None) "imports the one above"

            testCase "a setting that an unchanged Directory.Build.props has too is not removed"
            <| fun () ->
                use repo = FixtureRepo.Create()
                let on = one "TreatWarningsAsErrors" "true"
                repo.Write(props, on)
                repo.Write("src/A.csproj", on)
                repo.Commit "base" |> ignore
                repo.Write("src/A.csproj", project "")
                Expect.isEmpty (analyze repo None) "still on"
        ]

[<Tests>]
let packageTests =
    let package version =
        items $"<PackageVersion Include=\"X\" Version=\"{version}\" />"

    let reference (attributes: string) =
        items $"<PackageReference {attributes} />"

    testList
        "CG005, CG040 and CG041"
        [
            testCase "a package 2.0.0 -> 1.9.0 in Directory.Packages.props is CG041"
            <| fun () ->
                let f =
                    evaluate [ "Directory.Packages.props", Some(package "2.0.0"), Some(package "1.9.0") ]
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG041", Severity.Warning) "rule"
                Expect.stringContains f.Message "X 2.0.0 -> 1.9.0" "names it"

            testCase "a new package is named with its version, also when that is in another file"
            <| fun () ->
                let found =
                    evaluate
                        [
                            "src/A.csproj", Some(project ""), Some(reference "Include=\"X\"")
                            "Directory.Packages.props", Some(project ""), Some(package "1.2.3")
                        ]

                Expect.equal (found |> List.map (fun f -> f.Message)) [ "new dependency: X 1.2.3" ] "once"

            cases
                "versions"
                "Directory.Packages.props"
                [
                    for before, after, expected in
                        [
                            "1.9.0", "2.0.0", []
                            "1.10.0", "1.9.0", [ "CG041" ]
                            "1.0", "1.0.0", []
                            "1.0.0", "1.0.0-rc.1", [ "CG041" ]
                            "1.0.0-rc.2", "1.0.0-rc.10", []
                            "1.0.0-rc.1", "1.0.0", []
                            "[2.0.0]", "[1.0.0, 3.0.0)", [ "CG041" ]
                            "2.*", "2.1.0", [ "CG041" ]
                            "2.1.0", "2.*", []
                            "99999999999999999999.0", "9.0", [ "CG041" ]
                            "2.0.0", "$(Other)", []
                        ] do
                        $"{before} -> {after}", package before, package after, expected
                ]

            cases
                "references"
                "src/A.csproj"
                [
                    let x = reference "Include=\"X\" Version=\"2.0.0\""

                    "an element instead of an attribute",
                    x,
                    items "<PackageReference Include=\"X\"><Version>2.0.0</Version></PackageReference>",
                    []

                    "a lower version as an element",
                    x,
                    items "<PackageReference Include=\"X\"><version>1.0.0</version></PackageReference>",
                    [ "CG041" ]

                    "VersionOverride", x, reference "Include=\"X\" VersionOverride=\"1.0.0\"", [ "CG041" ]
                    "another case of the name", x, reference "Include=\"x\" Version=\"2.0.0\"", []
                    "a list", x, reference "Include=\"X;Y\" Version=\"2.0.0\"", [ "CG040" ]
                    "Update is no new package", project "", reference "Update=\"X\" Version=\"2.0.0\"", []

                    "Update with a lower version",
                    reference "Update=\"X\" Version=\"2.0.0\"",
                    reference "Update=\"X\" Version=\"1.0.0\"",
                    [ "CG041" ]

                    "under a condition",
                    project "",
                    reference "Include=\"X\" Version=\"1.0.0\" Condition=\"false\"",
                    [ "CG040" ]

                    "a lower version next to the old one",
                    x,
                    x.Replace("/>", "/><PackageReference Include=\"X\" Version=\"1.0.0\" Condition=\"true\" />"),
                    [ "CG041" ]

                    "GlobalPackageReference",
                    project "",
                    items "<GlobalPackageReference Include=\"X\" Version=\"1.0.0\" />",
                    [ "CG040" ]

                    "both versions of two frameworks are raised",
                    items
                        "<PackageReference Include=\"X\" Version=\"8.0.0\" Condition=\"a\" /><PackageReference Include=\"X\" Version=\"9.0.0\" Condition=\"b\" />",
                    items
                        "<PackageReference Include=\"X\" Version=\"8.0.1\" Condition=\"a\" /><PackageReference Include=\"X\" Version=\"9.0.1\" Condition=\"b\" />",
                    []

                    "a version property is lowered",
                    properties "<XVersion>2.0.0</XVersion>",
                    properties "<XVersion>1.0.0</XVersion>",
                    [ "CG041" ]

                    "the version of the project itself is lowered",
                    properties "<Version>2.0.0</Version>",
                    properties "<Version>1.0.0</Version>",
                    []

                    "an SDK from a package",
                    "<Project Sdk=\"Microsoft.NET.Sdk\" />",
                    "<Project Sdk=\"Microsoft.NET.Sdk;My.Sdk/1.0.0\" />",
                    [ "CG040" ]

                    "NoWarn on a package", x, x.Replace("/>", "NoWarn=\"NU1701\" />"), [ "CG005" ]

                    "NoWarn on a project as an element",
                    items "<ProjectReference Include=\"B.csproj\" />",
                    items "<ProjectReference Include=\"B.csproj\"><NoWarn>NU1701</NoWarn></ProjectReference>",
                    [ "CG005" ]

                    "NoWarn on a package shortened",
                    x.Replace("/>", "NoWarn=\"NU1701;NU1702\" />"),
                    x.Replace("/>", "NoWarn=\"NU1702\" />"),
                    []
                ]

            testCase "moving to central versions gives no new packages"
            <| fun () ->
                let found =
                    evaluate
                        [
                            "src/A.csproj",
                            Some(reference "Include=\"X\" Version=\"1.0.0\""),
                            Some(reference "Include=\"X\"")
                            "Directory.Packages.props", None, Some(package "1.0.0")
                        ]

                Expect.equal (ids found) [] (messages found)

            testCase "a version that is lowered on the way to another file is CG041"
            <| fun () ->
                let found =
                    evaluate
                        [
                            "src/A.csproj",
                            Some(reference "Include=\"X\" Version=\"2.0.0\""),
                            Some(reference "Include=\"X\"")
                            "Directory.Packages.props", None, Some(package "1.0.0")
                        ]

                Expect.equal (ids found) [ "CG041" ] (messages found)
        ]

[<Tests>]
let projectReferenceTests =
    let reference path =
        items $"<ProjectReference Include=\"{path}\" />"

    testList
        "CG042"
        [
            cases
                "changes"
                "src/A/A.csproj"
                [
                    "added", project "", reference "..\\B\\B.csproj", [ "CG042" ]
                    "untouched", reference "..\\B\\B.csproj", reference "../B/B.csproj", []
                    "removed", reference "..\\B\\B.csproj", project "", []
                    "under a condition",
                    project "",
                    (reference "../B/B.csproj").Replace("/>", "Condition=\"false\" />"),
                    [ "CG042" ]
                    "another one", reference "../B/B.csproj", reference "../C/C.csproj", [ "CG042" ]
                ]

            testCase "a reference that moves to another project is a new one"
            <| fun () ->
                let found =
                    evaluate
                        [
                            "src/A/A.csproj", Some(reference "../C/C.csproj"), Some(project "")
                            "src/B/B.csproj", Some(project ""), Some(reference "../C/C.csproj")
                        ]

                Expect.equal
                    (found |> List.map (fun f -> f.RuleId, (Option.get f.Location).Path))
                    [ "CG042", "src/B/B.csproj" ]
                    "B now depends on C"

            testCase "references keep when the projects move"
            <| fun () ->
                use repo = FixtureRepo.Create()
                let filler = "<!-- " + String('x', 400) + " -->"
                repo.Write("src/A/A.csproj", reference "../B/B.csproj" + filler)
                repo.Write("src/B/B.csproj", project "" + filler)
                repo.Commit "base" |> ignore
                repo.Git [ "mv"; "src/B"; "src/New" ] |> ignore
                repo.Write("src/A/A.csproj", reference "../New/B.csproj" + filler)
                Expect.isEmpty (analyze repo None) "renamed in git"
                repo.Git [ "reset"; "-q" ] |> ignore
                Expect.isEmpty (analyze repo None) "deleted and untracked"
        ]

[<Tests>]
let xmlTests =
    let scan (text: string) = MsBuildScan.scan "a.csproj" text

    testList
        "Hostile project files"
        [
            for name, text in
                [
                    "malformed", "<Project><PropertyGroup></Project>"
                    "empty", ""
                    "not MSBuild", "<html />"
                    "a DTD that is not used", "<!DOCTYPE Project><Project />"
                    "a DTD", "<!DOCTYPE Project [<!ENTITY x \"CS1\">]><Project>&x;</Project>"
                    "an external entity",
                    "<!DOCTYPE Project [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><Project>&x;</Project>"
                    "deep nesting", String.replicate 200 "<Project>" + String.replicate 200 "</Project>"
                    "another encoding", "<?xml version=\"1.0\" encoding=\"utf-7\"?><Project />"
                ] do
                testCase $"{name} is CG000, an error"
                <| fun () ->
                    let f = evaluate [ "src/A.csproj", Some(project ""), Some text ] |> List.exactlyOne

                    Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Error) "error"

            testCase "a declaration with UTF-8 in any case is fine"
            <| fun () -> Expect.isNone (scan "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Project />").Skipped "read"

            testCase "large files with many codes, packages and conditions take linear time"
            <| fun () ->
                let many (count: int) (text: int -> string) = String.Join("", Seq.init count text)
                let codes = many 300_000 (fun i -> $"{i};")

                let packages =
                    many 25_000 (fun i -> $"<PackageReference Include=\"P{i}\" Version=\"2.{i}\" />")

                let same =
                    many 25_000 (fun i -> $"<PackageReference Include=\"P\" Version=\"2.{i}\" />")

                let references =
                    many 30_000 (fun i -> $"<ProjectReference Include=\"P{i}.csproj\" />")

                let modes = many 25_000 (fun i -> $"<AnalysisMode{i}>All</AnalysisMode{i}>")
                let levels = many 40_000 (fun i -> $"<WarningLevel>{i + 1}</WarningLevel>")
                let condition = String('x', 1_000_000)
                let conditions = many 20_000 (fun i -> $"<NoWarn Condition=\"{i}\">1</NoWarn>")

                let watch = Diagnostics.Stopwatch.StartNew()

                for before, after in
                    [
                        project "", properties $"<NoWarn>{codes}</NoWarn>"
                        properties $"<WarnOn>{codes}</WarnOn>", project ""
                        items packages, items (packages.Replace("\"2.", "\"1."))
                        items same, items (same.Replace("\"2.", "\"1."))
                        items references, items (references.Replace("P", "Q"))
                        properties modes, properties (modes.Replace(">All<", ">Minimum<"))
                        properties levels, properties (levels.Replace(">", ">1"))
                        project "",
                        project
                            $"<Choose><When Condition=\"{condition}\"><PropertyGroup>{conditions}</PropertyGroup></When></Choose>"
                    ] do
                    evaluate [ "src/A.csproj", Some before, Some after ] |> ignore

                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 60.0) "time"

            testCase "one key in very many sections takes linear time"
            <| fun () ->
                let config (name: string) =
                    String.Join("", Seq.init 60_000 (fun i -> $"[{name}{i}]\ndotnet_diagnostic.C.severity = none\n"))

                let watch = Diagnostics.Stopwatch.StartNew()
                let found = evaluate [ ".editorconfig", Some(config "a"), Some(config "b") ]
                Expect.hasLength (found |> List.filter (fun f -> f.RuleId = "CG004")) 60_000 "all are new"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 15.0) "time"
        ]

[<Tests>]
let editorConfigTests =
    let path = ".editorconfig"
    let ca2007 = "dotnet_diagnostic.CA2007.severity = "
    let inCs line = "root = true\n[*.cs]\n" + line + "\n"

    testList
        "CG004"
        [
            testCase "dotnet_diagnostic.CA2007.severity = none added is CG004"
            <| fun () ->
                let f =
                    evaluate [ path, Some(inCs ""), Some(inCs (ca2007 + "none")) ]
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG004", Severity.Error) "rule"
                Expect.stringContains (f.Message.ToUpperInvariant()) "CA2007" "names it"
                Expect.stringContains f.Message "[*.cs]" "and the section"
                Expect.equal (startLine f) 3 "line"

            cases
                "changes"
                path
                [
                    let from before after expected =
                        $"{before} -> {after}", inCs (ca2007 + before), inCs (ca2007 + after), expected

                    from "error" "warning" []
                    from "error" "none" [ "CG004" ]
                    from "warning" "silent" [ "CG004" ]
                    from "warning" "Suggestion" [ "CG004" ]
                    from "suggestion" "none" [ "CG004" ]
                    from "none" "suggestion" []
                    from "none" "error" []
                    "another case", inCs "", inCs "DOTNET_diagnostic.ca2007.SEVERITY=NONE", [ "CG004" ]
                    "a colon and a comment", inCs "", inCs "dotnet_diagnostic.CA2007.severity: none # why", [ "CG004" ]
                    "in a comment", inCs "", inCs ("# " + ca2007 + "none"), []

                    "after a line end that git does not know",
                    inCs "",
                    inCs ("# comment\u2028" + ca2007 + "none"),
                    [ "CG004" ]

                    "a category",
                    inCs "",
                    inCs "dotnet_analyzer_diagnostic.category-Security.severity = none",
                    [ "CG004" ]

                    "everything", inCs "", inCs "dotnet_analyzer_diagnostic.severity = silent", [ "CG004" ]

                    "a category is lowered",
                    inCs "dotnet_analyzer_diagnostic.category-Style.severity = error",
                    inCs "dotnet_analyzer_diagnostic.category-Style.severity = warning",
                    [ "CG004" ]

                    "a category is raised",
                    inCs "dotnet_analyzer_diagnostic.category-Style.severity = warning",
                    inCs "dotnet_analyzer_diagnostic.category-Style.severity = error",
                    []

                    "to a section for more files",
                    "[tests/**.cs]\n" + ca2007 + "none\n",
                    "[*.cs]\n" + ca2007 + "none\n",
                    [ "CG004" ]

                    "to a section for fewer files",
                    "[*.cs]\n" + ca2007 + "none\n",
                    "[tests/**.cs]\n" + ca2007 + "none\n",
                    []

                    "the last one counts",
                    inCs (ca2007 + "none\n" + ca2007 + "error"),
                    inCs (ca2007 + "error\n" + ca2007 + "none"),
                    [ "CG004" ]

                    "a section name with a comment sign",
                    "[a\\#b.cs]\n" + ca2007 + "none\n",
                    "[a\\#b.cs] # x\n" + ca2007 + "none\n",
                    []

                    "unrelated settings", inCs "indent_size = 4", inCs "indent_size = 2", []
                ]

            testCase "a severity that is reset or no longer set is a warning"
            <| fun () ->
                let raised = inCs (ca2007 + "error")

                for name, after in
                    [
                        "default", Some(inCs (ca2007 + "default"))
                        "a value that the compiler does not know", Some(inCs (ca2007 + "eror"))
                        "removed", Some(inCs "")
                        "the file is deleted", None
                    ] do
                    let found = evaluate [ path, Some raised, after ]

                    Expect.equal
                        (found |> List.map (fun f -> f.RuleId, f.Severity))
                        [ "CG004", Severity.Warning ]
                        $"{name}: {messages found}"

                Expect.isEmpty (evaluate [ path, Some(inCs (ca2007 + "none")), Some(inCs "") ]) "it was not raised"

                Expect.isEmpty
                    (evaluate [ "src/.editorconfig", Some raised, None; path, Some(inCs ""), Some raised ])
                    "moved to where it applies to more"

            testCase "generated_code = true is a warning"
            <| fun () ->
                let f =
                    evaluate [ path, Some(inCs ""), Some(inCs "generated_code = true") ]
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG004", Severity.Warning) "warning"

            testCase "moving to a file in a directory above is new, and below is not"
            <| fun () ->
                let full = "[*.cs]\n" + ca2007 + "none\n"

                let move from into =
                    ids (evaluate [ from, Some full, Some ""; into, Some "", Some full ])

                Expect.equal (move "src/.editorconfig" path) [ "CG004" ] "above"
                Expect.equal (move path "src/.editorconfig") [] "below"

            testCase "root = true below another .editorconfig is a warning"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write(path, inCs (ca2007 + "error"))
                repo.Commit "base" |> ignore
                repo.Write("src/.editorconfig", "root = true\n")
                let f = analyze repo None |> List.exactlyOne
                Expect.equal (f.RuleId, f.Severity) ("CG004", Severity.Warning) "warning"
                repo.Write("src/.editorconfig", "[*.cs]\nindent_size = 2\n")
                Expect.isEmpty (analyze repo None) "without root"
        ]

[<Tests>]
let gateFileTests =
    testList
        "CG090–CG092"
        [
            testCase "a changed .changeguard.json is CG090 even if it sets CG090 to off"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write(".changeguard.json", "{ }\n")
                repo.Commit "base" |> ignore
                repo.Write(".changeguard.json", "{ \"rules\": { \"CG090\": \"off\" } }\n")

                let run args =
                    use out = new IO.StringWriter()
                    use err = new IO.StringWriter()
                    let code = Cli.run out err (Array.ofList ([ "--repo"; repo.Root ] @ args))
                    code, out.ToString()

                let code, out = run []
                Expect.equal code 1 "fails"
                Expect.stringContains out "E CG090 .changeguard.json" "reported"

                let code, out = run [ "--accept-config-change" ]
                Expect.equal code 0 "a person accepted it"
                Expect.isFalse (out.Contains "CG090") "not reported"

            testCase "every kind of change counts, and only these paths"
            <| fun () ->
                let rulesFor path before after = ids (evaluate [ path, before, after ])

                for path, rule in
                    [
                        ".changeguard.json", "CG090"
                        ".ChangeGuard.json", "CG090"
                        "gate.json", "CG091"
                        ".github/workflows/ci.yml", "CG092"
                        ".github/workflows/sub/x.yml", "CG092"
                    ] do
                    Expect.equal (rulesFor path None (Some "{}")) [ rule ] $"{path} added"
                    Expect.equal (rulesFor path (Some "{}") (Some "{ }")) [ rule ] $"{path} changed"
                    Expect.equal (rulesFor path (Some "{}") None) [ rule ] $"{path} deleted"

                for path in [ "src/gate.json"; "docs/.changeguard.json"; ".github/CODEOWNERS" ] do
                    Expect.equal (rulesFor path None (Some "{}")) [] path

            testCase "renaming the configuration away is reported, and --accept-config-change is only for CG090"
            <| fun () ->
                let settings =
                    { Settings.defaults with
                        AcceptConfigChange = true
                    }

                let renamed old now =
                    let changes = changeSet settings [ now, Some "{}", Some "{}" ]

                    { changes with
                        Files =
                            changes.Files
                            |> List.map (fun f ->
                                { f with
                                    Change =
                                        { f.Change with
                                            Status = Diff.Renamed old
                                        }
                                })
                    }

                Expect.equal (ids (Rules.evaluate (renamed "gate.json" "old.json"))) [ "CG091" ] "gate.json"

                Expect.equal
                    (ids (
                        Rules.evaluate
                            { renamed ".changeguard.json" "old.json" with
                                Settings = Settings.defaults
                            }
                    ))
                    [ "CG090" ]
                    ".changeguard.json"
        ]
