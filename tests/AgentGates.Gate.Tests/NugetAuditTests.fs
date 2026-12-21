/// Packages with known vulnerabilities. What `dotnet` says is given, so that no test needs the network.
module AgentGates.Gate.Tests.NugetAuditTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Classify
open AgentGates.Gate.Config
open AgentGates.Gate.NugetAuditStep
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private advisory = "https://github.com/advisories/GHSA-5crp-9r3c-p9vr"

let private packageJson id version severity =
    $"{{ \"id\": \"{id}\", \"resolvedVersion\": \"{version}\", \"vulnerabilities\": [ {{ \"severity\": \"{severity}\", \"advisoryurl\": \"{advisory}\" }} ] }}"

/// As `dotnet list package --vulnerable --include-transitive --format json` writes it.
let private reportJson (project: string) (direct: string list) (transitive: string list) =
    let list items = String.concat ", " items
    let project = project.Replace('\\', '/')

    let framework name =
        $"{{ \"framework\": \"{name}\", \"topLevelPackages\": [ {list direct} ], \"transitivePackages\": [ {list transitive} ] }}"

    let frameworks = list [ framework "net8.0"; framework "net10.0" ]

    "{ \"version\": 1, \"parameters\": \"--vulnerable --include-transitive\", \"sources\": [], "
    + $"\"projects\": [ {{ \"path\": \"{project}\", \"frameworks\": [ {frameworks} ] }} ] }}"

let private problemJson level =
    $"{{ \"version\": 1, \"problems\": [ {{ \"text\": \"something\", \"level\": \"{level}\" }} ], \"projects\": [ {{ \"path\": \"/r/a.csproj\" }} ] }}"

let private project (items: string) =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{items}</ItemGroup></Project>"

let private reference id version =
    $"<PackageReference Include=\"{id}\" Version=\"{version}\" />"

let private read xml =
    Expect.wantOk (readProject xml) "a project file"

let private changed path before after : ProjectChange =
    {
        Path = path
        Before = before |> Option.map (project >> readProject)
        After = after |> Option.map (project >> readProject)
    }

let private package id : Vulnerable =
    {
        Project = ""
        Id = id
        Version = "1.0.0"
        IsTransitive = false
        Severity = "High"
        Url = advisory
    }

let private isNewIn changes project id =
    isNew (introduced changes []) (Some project) (package id)

let private pureTests =
    testList
        "What the change brought"
        [
            testCase "the output of dotnet"
            <| fun () ->
                let report =
                    reportJson "/r/a.csproj" [ packageJson "X" "1.0" "High" ] [ packageJson "Y" "2.0" "Low" ]
                    |> readReport
                    |> fun r -> Expect.wantOk r "read"

                Expect.equal
                    (report.Packages
                     |> List.map (fun p -> p.Project, p.Id, p.Version, p.IsTransitive, p.Severity))
                    [
                        "/r/a.csproj", "X", "1.0", false, "High"
                        "/r/a.csproj", "Y", "2.0", true, "Low"
                    ]
                    "once for two frameworks"

                Expect.equal report.Projects 1 "one project"

                let ofProblem level =
                    Expect.wantOk (readReport (problemJson level)) "read"

                Expect.equal ((ofProblem "error").Errors, (ofProblem "error").Warnings) ([ "something" ], []) "an error"

                Expect.equal
                    ((ofProblem "warning").Errors, (ofProblem "warning").Warnings)
                    ([], [ "something" ])
                    "a warning"

                for text in [ ""; "Restore failed"; "[]"; "{ \"projects\": 1 }" ] do
                    Expect.isError (readReport text) text

            testCase "packages in a project file"
            <| fun () ->
                let xml =
                    project
                        "<PackageReference Include=\"A; B\"><Version> 1.0 </Version><PrivateAssets>all</PrivateAssets></PackageReference>
                         <PackageVersion Update=\"C\" Version=\"$(CVersion)\" /><PackageReference Include=\"D\" VersionOverride=\"2\" />"

                Expect.equal
                    (read xml).Packages
                    [
                        "a", None
                        "a", Some "1.0"
                        "b", None
                        "b", Some "1.0"
                        "c", Some "$(CVersion)"
                        "d", None
                        "d", Some "2"
                    ]
                    "all of them"

                let old =
                    "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><PropertyGroup><CVersion>1</CVersion></PropertyGroup></Project>"

                Expect.equal (read old).Values [ "cversion", "1" ] "with a namespace"
                Expect.isError (readProject "<Project>") "not valid"

            testCase "a new reference and a new version are new"
            <| fun () ->
                let x, x2 = reference "X" "1.0", reference "X" "2.0"
                Expect.isTrue (isNewIn [ changed "a.csproj" (Some "") (Some x) ] "a.csproj" "X") "added"
                Expect.isTrue (isNewIn [ changed "a.csproj" None (Some x) ] "a.csproj" "x") "a new project"
                Expect.isTrue (isNewIn [ changed "a.csproj" (Some x2) (Some x) ] "a.csproj" "X") "another version"

                Expect.isFalse
                    (isNewIn [ changed "a.csproj" (Some x) (Some(x + reference "Y" "1")) ] "a.csproj" "X")
                    "old"

                Expect.isFalse (isNewIn [ changed "a.csproj" (Some "") (Some x) ] "b.csproj" "X") "of another project"
                Expect.isFalse (isNewIn [] "a.csproj" "X") "no change"

            testCase "a version that moves to a central file is not new"
            <| fun () ->
                let central version =
                    $"<PackageVersion Include=\"X\" Version=\"{version}\" />"

                let move version =
                    [
                        changed "a.csproj" (Some(reference "X" "1.0")) (Some "<PackageReference Include=\"X\" />")
                        changed "Directory.Packages.props" None (Some(central version))
                    ]

                Expect.isFalse (isNewIn (move "1.0") "a.csproj" "X") "moved"
                Expect.isTrue (isNewIn (move "0.9") "a.csproj" "X") "and changed"

                let changedCentral =
                    [
                        changed "Directory.Packages.props" (Some(central "2.0")) (Some(central "1.0"))
                    ]

                Expect.isTrue (isNewIn changedCentral "a.csproj" "X") "for every project"

                let used =
                    [
                        changed "Directory.Packages.props" (Some(central "1.0")) (Some(central "1.0" + "<!-- -->"))
                        changed "a.csproj" (Some "") (Some "<PackageReference Include=\"X\" />")
                    ]

                Expect.isTrue (isNewIn used "a.csproj" "X") "a new use of a known version"

            testCase "a version that is taken away is a change of the version"
            <| fun () ->
                let before = "<PackageReference Include=\"X\" VersionOverride=\"2.0\" />"
                let after = "<PackageReference Include=\"X\" />"
                Expect.isTrue (isNewIn [ changed "a.csproj" (Some before) (Some after) ] "a.csproj" "X") "removed"

            testCase "a version in a property"
            <| fun () ->
                let values version =
                    $"<Project><PropertyGroup><XVersion>{version}</XVersion></PropertyGroup></Project>"

                let change =
                    {
                        Path = "Directory.Build.props"
                        Before = Some(readProject (values "2"))
                        After = Some(readProject (values "1"))
                    }

                let now =
                    [ "a.csproj", read (project (reference "X" "$(xversion)" + reference "Y" "1")) ]

                let found = introduced [ change ] now
                Expect.isTrue (isNew found (Some "a.csproj") (package "X")) "through the property"
                Expect.isFalse (isNew found (Some "a.csproj") (package "Y")) "another one"

            testCase "a transitive package is new when the project got any package"
            <| fun () ->
                let changes = [ changed "a.csproj" (Some "") (Some(reference "X" "1")) ]
                let transitive = { package "Z" with IsTransitive = true }

                let isNew project =
                    isNew (introduced changes []) (Some project) transitive

                Expect.isTrue (isNew "a.csproj") "it can come with X"
                Expect.isFalse (isNew "b.csproj") "another project"

            testCase "a project file that cannot be read makes everything new"
            <| fun () ->
                let change =
                    { changed "a.props" None None with
                        After = Some(Error "broken")
                    }

                Expect.isTrue (isNewIn [ change ] "b.csproj" "X") "nobody knows"
        ]

let private step: Step =
    {
        Id = "audit"
        Work = Builtin NugetAudit
        Args = []
        Modes = set [ Full ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 1.0
        Threshold = None
    }

/// Runs the step with a program that writes the given text.
let private audit (repo: FixtureRepo) (json: string) exitCode : StepResult =
    let directory = tempDirectory "agent-gates-audit"

    try
        let file = Path.Combine(directory, "report.json")
        File.WriteAllText(file, json)
        let sha = (repo.Git [ "rev-parse"; "HEAD" ]).Trim()

        NugetAuditStep.run (Helper.command [ "show"; file; string exitCode ]) (repo.Open()) sha (Some "a.csproj") step
        |> Async.RunSynchronously
    finally
        deleteTree directory

let private stepTests =
    testList
        "Audit step"
        [
            testCase "a vulnerability is a regression only when the change added the reference"
            <| fun () ->
                let x = reference "Newtonsoft.Json" "12.0.1"

                use repo =
                    FixtureRepo.CreateFrom [ "a.csproj", project ""; "src/b.csproj", project x ]

                repo.Write("a.csproj", project x)

                let run path =
                    let json =
                        reportJson (Path.Combine(repo.Root, path)) [ packageJson "Newtonsoft.Json" "12.0.1" "High" ] []

                    let result = audit repo json 0
                    Expect.equal result.Outcome Finished "it ran"
                    let found = List.exactlyOne result.Findings
                    Expect.equal found.Location.Value.Path path "where"
                    Expect.equal (found.RuleId, found.Severity) ("GATE040", Severity.Error) "what"

                    Expect.stringContains
                        found.Message
                        $"Newtonsoft.Json 12.0.1 has a known vulnerability (high): {advisory}"
                        "message"

                    let findingClass = NugetAuditStep.classOf found
                    findingClass, isRegression findingClass found

                Expect.equal (run "a.csproj") (New, true) "added"
                Expect.equal (run "src/b.csproj") (Legacy, false) "it was there"
                repo.Commit "added" |> ignore
                Expect.equal (run "a.csproj") (Legacy, false) "no change"
                // Not known to git yet.
                repo.Write("c.csproj", project x)
                Expect.equal (run "c.csproj") (New, true) "a new file"

            testCase "a renamed project brings nothing"
            <| fun () ->
                let x =
                    reference "X" "1.0"
                    + String.replicate 20 "<PackageReference Include=\"Y\" Version=\"1\" />"

                use repo = FixtureRepo.CreateFrom [ "a.csproj", project x ]
                repo.Git [ "mv"; "a.csproj"; "b.csproj" ] |> ignore

                let result =
                    audit repo (reportJson (Path.Combine(repo.Root, "b.csproj")) [ packageJson "X" "1.0" "Low" ] []) 0

                let found = List.exactlyOne result.Findings
                Expect.equal (NugetAuditStep.classOf found, found.Severity) (Legacy, Severity.Warning) "old"

            testCase "an audit that is not complete is no clean result"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a.csproj", project "" ]

                let outcome json code =
                    match (audit repo json code).Outcome with
                    | Failed(reason, output) -> reason + String.concat "" output
                    | other -> failtest $"{other}"

                Expect.stringContains (outcome (problemJson "error") 0) "something" "an error"
                Expect.stringContains (outcome "{ \"projects\": [] }" 0) "no project" "nothing"
                Expect.stringContains (outcome (reportJson "/x" [] []) 1) "exit code 1" "exit code"
                Expect.stringContains (outcome "Restore failed" 1) "could not read" "no JSON"
                let warned = audit repo (problemJson "warning") 0
                let note = List.exactlyOne warned.Findings
                Expect.equal (note.RuleId, note.Severity) ("GATE041", Severity.Note) "a note"
        ]

[<Tests>]
let tests = testList "Audit of packages" [ pureTests; stepTests ]
