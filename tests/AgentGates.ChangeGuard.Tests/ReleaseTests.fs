/// What users rely on: the exact output, the published schema, and the time of a run.
module AgentGates.ChangeGuard.Tests.ReleaseTests

open System
open System.IO
open System.Text.Json
open Expecto
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.ConfigTests
open AgentGates.TestSupport.FixtureRepo

/// A file of this repository, above the directory of the tests.
let private findFile (path: string) =
    let rec find (directory: string) =
        let file = Path.Combine(directory, path)

        if File.Exists file then
            file
        else
            find (Path.GetDirectoryName directory)

    find AppContext.BaseDirectory

let private golden (extension: string) (format: string) =
    testCase $"the {format} report"
    <| fun () ->
        use repo =
            FixtureRepo.CreateFrom
                [
                    "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n"
                    "src/App/Token.cs", "namespace App;\n\nclass Token\n{\n}\n"
                    "tests/App.Tests/TokenTests.cs",
                    "class TokenTests\n{\n    [Fact] public void Expires() { Assert.True(true); }\n}\n"
                ]

        let sha = repo.Git([ "rev-parse"; "HEAD" ]).Trim()

        repo.Write(
            "src/App/App.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />\n  </ItemGroup>\n</Project>\n"
        )

        repo.Write(
            "src/App/Token.cs",
            "namespace App;\n\n#pragma warning disable CS8602\nclass Token\n{\n    // TODO: å \"quoted\" <text>\n    string Name => name!;\n}\n"
        )

        repo.Write(
            "tests/App.Tests/TokenTests.cs",
            "class TokenTests\n{\n    [Fact(Skip = \"later\")] public void Expires() { Assert.True(true); }\n}\n"
        )

        let exitCode, out, err = runCli [ "--repo"; repo.Root; "--format"; format ]
        Expect.equal exitCode 1 err

        let version =
            AgentGates.Core.Version.informationalVersion typeof<Cli.Arguments>.Assembly

        let actual =
            out.Replace(sha, "<base>").Replace(sha.Substring(0, 7), "<base>").Replace($"\"{version}\"", "\"<version>\"")

        let name = $"report.{extension}"
        // Next to the tests, for comparing or replacing the expected file by hand.
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, name + ".actual"), actual)

        let expected =
            File.ReadAllText(findFile $"tests/AgentGates.ChangeGuard.Tests/golden/{name}").ReplaceLineEndings "\n"

        Expect.equal (actual.ReplaceLineEndings "\n") expected name

[<Tests>]
let goldenTests =
    testList "Golden files" [ golden "txt" "text"; golden "json" "json"; golden "sarif" "sarif" ]

[<Tests>]
let schemaTests =
    let schema =
        lazy (JsonDocument.Parse(File.ReadAllText(findFile "schemas/changeguard.schema.json")).RootElement)

    let names (element: JsonElement) =
        element.EnumerateObject() |> Seq.map _.Name |> Seq.sort |> List.ofSeq

    let get (path: string list) =
        path |> List.fold (fun (e: JsonElement) name -> e.GetProperty name) schema.Value

    let ids = Rules.all |> List.map _.Id |> List.sort

    testList
        "Schema"
        [
            testCase "has the properties that the tool reads"
            <| fun () -> Expect.equal (names (get [ "properties" ])) (List.sort ConfigFile.topProperties) "top"

            testCase "has the rules that can be changed and excepted"
            <| fun () ->
                Expect.equal
                    (names (get [ "properties"; "rules"; "properties" ]))
                    (List.except [ "CG000"; "CG090" ] ids)
                    "changed"

                let excepted =
                    (get [ "properties"; "allow"; "items"; "properties"; "rule"; "enum" ]).EnumerateArray()
                    |> Seq.map _.GetString()
                    |> List.ofSeq

                Expect.equal (List.sort excepted) (List.except [ "CG090" ] ids) "excepted"

            testCase "has the limits of the tool as defaults"
            <| fun () ->
                let standard name =
                    (get [ "properties"; "diff"; "properties"; name; "default" ]).GetInt32()

                Expect.equal (standard "maxFiles") Settings.defaults.MaxFiles "files"
                Expect.equal (standard "maxChangedLines") Settings.defaults.MaxChangedLines "lines"
        ]

// Alone, so that other tests do not count.
[<Tests>]
let speedTests =
    testSequenced
    <| testList
        "Speed"
        [
            testCase "50 changed files with 5 000 changed lines"
            <| fun () ->
                let csharp (file: int) (lines: int) =
                    let methods =
                        [
                            for i in 1..lines ->
                                $"    public int M{i}(int x) {{ var y = x + {i}; return y * {file}; }}\n"
                        ]

                    $"namespace App;\n\npublic class C{file}\n{{\n{String.Concat methods}}}\n"

                let fsharp (file: int) (lines: int) =
                    let functions =
                        [ for i in 1..lines -> $"let f{i} x = List.map (fun y -> y + {i}) x\n" ]

                    $"module App.F{file}\n\n{String.Concat functions}"

                let files lines =
                    [
                        for i in 1..25 do
                            $"src/App/C{i}.cs", csharp i lines
                            $"src/Lib/F{i}.fs", fsharp i lines
                    ]

                use repo =
                    FixtureRepo.CreateFrom(
                        [
                            "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n"
                            "src/Lib/Lib.fsproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n"
                        ]
                        @ files 100
                    )

                for path, text in files 200 do
                    repo.Write(path, text)

                let watch = Diagnostics.Stopwatch.StartNew()
                let exitCode, out, err = runCli [ "--repo"; repo.Root ]
                watch.Stop()
                Expect.equal exitCode 0 (out + err)
                Expect.stringContains out "5000 changed lines" "the whole change was read"
                printfn "Speed: 50 files with 5 000 changed lines in %.1f s" watch.Elapsed.TotalSeconds
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 10.0) "time"
        ]
