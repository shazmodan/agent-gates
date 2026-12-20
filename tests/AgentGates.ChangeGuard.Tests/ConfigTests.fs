/// The configuration file and the options of the command line that go with it, from end to end.
module AgentGates.ChangeGuard.Tests.ConfigTests

open System
open System.IO
open System.Text.Json
open Expecto
open AgentGates.Core
open AgentGates.ChangeGuard
open AgentGates.TestSupport.FixtureRepo

let runCli (args: string list) : int * string * string =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.run out err (Array.ofList args)
    code, out.ToString(), err.ToString()

let private configPath = ".changeguard.json"
let private code = "class A { }\n"
let private suppressed = code + "#pragma warning disable CS8602\n"

/// A repository with this configuration, in which `src/A.cs` gets a suppression (CG001).
let private withConfig (config: string) (use': FixtureRepo -> 'a) : 'a =
    use repo =
        FixtureRepo.CreateFrom [ configPath, config; "src/A.cs", code; "src/B.cs", "class B { }\n" ]

    repo.Write("src/A.cs", suppressed)
    use' repo

let private check (repo: FixtureRepo) (args: string list) = runCli ([ "--repo"; repo.Root ] @ args)

/// The exit code and the report for a configuration.
let private reportFor (config: string) (args: string list) =
    withConfig config (fun repo -> check repo args)

let private refused name (config: string) (expected: string list) =
    testCase name
    <| fun () ->
        let exitCode, out, err = reportFor config []
        Expect.equal exitCode 2 "exit code"
        Expect.isEmpty out "nothing is reported"
        Expect.stringContains err configPath "names the file"

        for text in expected do
            Expect.stringContains err text "says what is wrong"

[<Tests>]
let schemaTests =
    testList
        "Configuration: strict"
        [
            refused "an unknown property" "{ \"rule\": {} }" [ "'rule'" ]
            refused
                "an unknown property of a rule"
                "{ \"rules\": { \"CG001\": { \"severity\": \"off\", \"path\": [] } } }"
                [ "'path'"; "rules.CG001" ]
            refused
                "an unknown property of an exception"
                "{ \"allow\": [ { \"rule\": \"CG001\", \"path\": \"a\", \"reason\": \"r\", \"until\": 1 } ] }"
                [ "'until'"; "allow[0]" ]
            refused "an unknown property of diff" "{ \"diff\": { \"maxfiles\": 1 } }" [ "'maxfiles'" ]
            refused "an unknown property of assertionPatterns" "{ \"assertionPatterns\": { \"set\": [] } }" [ "'set'" ]
            refused
                "an exception without a reason"
                "{ \"allow\": [ { \"rule\": \"CG001\", \"path\": \"src/A.cs\" } ] }"
                [ "reason" ]
            refused
                "an exception with a blank reason"
                "{ \"allow\": [ { \"rule\": \"CG001\", \"path\": \"src/A.cs\", \"reason\": \"  \" } ] }"
                [ "reason" ]
            refused
                "an exception without a path"
                "{ \"allow\": [ { \"rule\": \"CG001\", \"reason\": \"r\" } ] }"
                [ "path" ]
            refused "a rule that does not exist" "{ \"rules\": { \"CG999\": \"off\" } }" [ "CG999" ]
            refused
                "an exception for a rule that does not exist"
                "{ \"allow\": [ { \"rule\": \"CG1\", \"path\": \"a\", \"reason\": \"r\" } ] }"
                [ "CG1" ]
            refused "CG090 cannot be switched off" "{ \"rules\": { \"CG090\": \"off\" } }" [ "CG090" ]
            refused
                "CG090 cannot get a lower severity"
                "{ \"rules\": { \"CG090\": { \"severity\": \"note\" } } }"
                [ "CG090" ]
            refused
                "CG090 cannot be excepted"
                "{ \"allow\": [ { \"rule\": \"CG090\", \"path\": \"**\", \"reason\": \"r\" } ] }"
                [ "CG090" ]
            refused "CG000 cannot be switched off" "{ \"rules\": { \"CG000\": \"off\" } }" [ "CG000" ]
            refused "an unknown severity" "{ \"rules\": { \"CG001\": \"info\" } }" [ "info"; "rules.CG001" ]
            refused "a rule without a severity" "{ \"rules\": { \"CG001\": { \"paths\": [ \"a\" ] } } }" [ "severity" ]
            refused "a value of another type" "{ \"testProjects\": \"tests/**\" }" [ "testProjects" ]
            refused "a limit that is not a whole number" "{ \"diff\": { \"maxFiles\": 1.5 } }" [ "diff.maxFiles" ]
            refused "a limit below zero" "{ \"diff\": { \"maxFiles\": -1 } }" [ "diff.maxFiles" ]
            refused "the same property twice" "{ \"diff\": {}, \"diff\": {} }" [ "'diff'" ]
            refused "no object" "[]" [ "object" ]
            refused "no JSON" "{ \"rules\": " []
            refused "an empty file" "" []
            refused "a glob that leaves the repository" "{ \"testProjects\": [ \"../x/**\" ] }" [ "../x/**" ]
            refused "a glob from the root of the disk" "{ \"testProjects\": [ \"/x/**\" ] }" [ "/x/**" ]
            refused "a glob with the other separator" "{ \"testProjects\": [ \"tests\\\\**\" ] }" [ "tests" ]
            refused "an empty glob" "{ \"testProjects\": [ \"\" ] }" [ "testProjects[0]" ]
            refused "no test projects at all" "{ \"testProjects\": [] }" [ "testProjects" ]

            testCase "a message shows no control characters"
            <| fun () ->
                let _, _, err = reportFor "{ \"a\\u001b[31m\": 1 }" []
                Expect.isFalse (err.Contains '\u001b') err

            testCase "everything at once"
            <| fun () ->
                let config =
                    """{
  "$schema": "https://example.org/changeguard.schema.json",
  "testProjects": ["tests/**"],
  "rules": { "CG022": "off", "CG023": { "severity": "warning", "paths": ["src/Domain/**"] } },
  "allow": [ { "rule": "CG010", "path": "src/Native.cs", "reason": "P/Invoke" } ],
  "assertionPatterns": { "add": ["Snapshot.Match*"], "remove": ["should"] },
  "diff": { "maxFiles": 25, "maxChangedLines": 800 }
}"""

                let exitCode, out, err = reportFor config []
                Expect.equal exitCode 1 err
                Expect.stringContains out "CG001" "still reported"
        ]

[<Tests>]
let effectTests =
    let one = "\"reason\": \"generated\""

    testList
        "Configuration: effect"
        [
            testCase "a rule is off"
            <| fun () ->
                let exitCode, out, err = reportFor "{ \"rules\": { \"CG001\": \"off\" } }" []
                Expect.equal exitCode 0 err
                Expect.isFalse (out.Contains "CG001") out

            testCase "a rule has another severity"
            <| fun () ->
                let exitCode, out, _ = reportFor "{ \"rules\": { \"CG001\": \"warning\" } }" []
                Expect.equal exitCode 0 "exit code"
                Expect.stringContains out "W CG001 src/A.cs" "a warning"

            testCase "a severity only for some paths"
            <| fun () ->
                let config path =
                    $"{{ \"rules\": {{ \"CG001\": {{ \"severity\": \"note\", \"paths\": [ \"{path}\" ] }} }} }}"

                let _, inside, _ = reportFor (config "src/**") []
                Expect.stringContains inside "N CG001" "inside"
                let _, outside, _ = reportFor (config "other/**") []
                Expect.stringContains outside "E CG001" "outside"

            testCase "an exception for one file, which the summary counts"
            <| fun () ->
                let config =
                    $"{{ \"allow\": [ {{ \"rule\": \"CG001\", \"path\": \"src/A.cs\", {one} }} ] }}"

                withConfig config (fun repo ->
                    let exitCode, out, _ = check repo []
                    Expect.equal exitCode 0 out
                    Expect.stringContains out "1 allowed" "counted"
                    let _, json, _ = check repo [ "--format"; "json" ]
                    use document = JsonDocument.Parse json

                    Expect.equal
                        (document.RootElement.GetProperty("summary").GetProperty("allowed").GetInt32())
                        1
                        "in JSON"

                    repo.Write("src/B.cs", "class B { }\n#pragma warning disable CS1\n")
                    let exitCode, out, _ = check repo []
                    Expect.equal exitCode 1 "another file"
                    Expect.stringContains out "CG001 src/B.cs" "another file"
                    Expect.isFalse (out.Contains "src/A.cs") out)

            testCase "an exception with a glob, for its rule only"
            <| fun () ->
                let config =
                    $"{{ \"allow\": [ {{ \"rule\": \"CG001\", \"path\": \"src/**\", {one} }} ] }}"

                withConfig config (fun repo ->
                    repo.Write("src/A.cs", suppressed + "#nullable disable\n")
                    let exitCode, out, _ = check repo [ "--fail-on"; "warning" ]
                    Expect.equal exitCode 1 out
                    Expect.stringContains out "CG015" "another rule"
                    Expect.isFalse (out.Contains "CG001") out)

            testCase "an exception for a file that cannot be scanned"
            <| fun () ->
                let config =
                    $"{{ \"allow\": [ {{ \"rule\": \"CG000\", \"path\": \"src/Data.cs\", {one} }} ] }}"

                withConfig config (fun repo ->
                    repo.Write("src/A.cs", code)
                    repo.Write("src/Data.cs", "// " + String('x', 2_100_000) + "\n")
                    let exitCode, out, _ = check repo []
                    Expect.equal exitCode 0 out)

            testCase "the test projects"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            configPath, "{ \"testProjects\": [ \"checks/**\" ] }"
                            "checks/T.cs", "class T { [Fact] public void A() { Assert.True(true); } }\n"
                        ]

                repo.Delete "checks/T.cs"
                let exitCode, out, _ = check repo []
                Expect.equal exitCode 1 out
                Expect.stringContains out "CG034" "a deleted test file"

            testCase "the assertion patterns"
            <| fun () ->
                let body (assertion: string) =
                    $"class T {{ [Fact] public void A() {{ {assertion} }} }}\n"

                use repo =
                    FixtureRepo.CreateFrom
                        [
                            configPath,
                            "{ \"assertionPatterns\": { \"add\": [ \"Snapshot.Match*\" ], \"remove\": [ \"Assert.*\" ] } }"
                            "tests/T.cs", body "Snapshot.MatchJson(1);"
                        ]

                repo.Write("tests/T.cs", body "Assert.True(true);")
                let _, out, _ = check repo []
                Expect.stringContains out "CG035" "no assertions are left"

            testCase "the size of a change"
            <| fun () ->
                let _, out, _ = reportFor "{ \"diff\": { \"maxFiles\": 0 } }" []
                Expect.stringContains out "CG051" "more than no files"
        ]

[<Tests>]
let sourceTests =
    let off = "{ \"rules\": { \"CG001\": \"off\" } }"

    testList
        "Configuration: where it comes from"
        [
            testCase "a changed configuration is an error, whatever it says"
            <| fun () ->
                withConfig "{}" (fun repo ->
                    repo.Write("src/A.cs", code)
                    repo.Write(configPath, off)
                    let exitCode, out, _ = check repo []
                    Expect.equal exitCode 1 out
                    Expect.stringContains out "E CG090 .changeguard.json" "reported"
                    let exitCode, out, _ = check repo [ "--accept-config-change" ]
                    Expect.equal exitCode 0 out)

            testCase "a new one, not added to git yet, is an error too"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/A.cs", code ]
                repo.Write(configPath, off)
                let exitCode, out, _ = check repo []
                Expect.equal exitCode 1 out
                Expect.stringContains out "CG090" "reported"

            testCase "one that git ignores is refused"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ "src/A.cs", code; ".gitignore", ".changeguard.json\n" ]

                repo.Write(configPath, off)
                let exitCode, _, err = check repo []
                Expect.equal exitCode 2 "exit code"
                Expect.stringContains err "ignore" "why"

            testCase "for a commit, the one in the commit counts"
            <| fun () ->
                withConfig off (fun repo ->
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    let sha = repo.Commit "change"
                    repo.Write(configPath, "{ \"broken\": 1 }")
                    let exitCode, out, err = check repo [ "--head"; sha ]
                    Expect.equal exitCode 0 (out + err))

            testCase "another file, from outside of the repository"
            <| fun () ->
                let directory = tempDirectory "agent-gates-config"

                try
                    let file = Path.Combine(directory, "strict.json")
                    File.WriteAllText(file, off)

                    withConfig "{ \"broken\": 1 }" (fun repo ->
                        let exitCode, out, err = check repo [ "--config"; file ]
                        Expect.equal exitCode 0 (out + err))
                finally
                    deleteTree directory

            testCase "another file of the repository is guarded like the usual one"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/A.cs", code; "eng/guard.json", "{}" ]
                repo.Write("eng/guard.json", off)

                let exitCode, out, _ =
                    check repo [ "--config"; Path.Combine(repo.Root, "eng", "guard.json") ]

                Expect.equal exitCode 1 out
                Expect.stringContains out "CG090 eng/guard.json" "reported"

            testCase "a file that is not there is a tool error"
            <| fun () ->
                withConfig "{}" (fun repo ->
                    let exitCode, _, err = check repo [ "--config"; Path.Combine(repo.Root, "no.json") ]
                    Expect.equal exitCode 2 "exit code"
                    Expect.stringContains err "no.json" "names it")

            testCase "a deleted one leaves the defaults, and is an error"
            <| fun () ->
                withConfig off (fun repo ->
                    repo.Delete configPath
                    let exitCode, out, _ = check repo []
                    Expect.equal exitCode 1 out
                    Expect.stringContains out "CG090" "reported"
                    Expect.stringContains out "CG001" "with the defaults")
        ]

[<Tests>]
let outputTests =
    testList
        "Options"
        [
            testCase "--list-rules lists the rules that have a document"
            <| fun () ->
                let exitCode, out, _ = runCli [ "--list-rules" ]
                Expect.equal exitCode 0 "exit code"

                let listed =
                    out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line -> line.Split(' ')[0])

                let rec find (directory: string) =
                    let rules = Path.Combine(directory, "docs", "rules")

                    if Directory.Exists rules then
                        rules
                    else
                        find (Path.GetDirectoryName directory)

                let documents =
                    Directory.GetFiles(find AppContext.BaseDirectory, "*.md")
                    |> Array.map Path.GetFileNameWithoutExtension
                    |> Array.sort

                Expect.equal listed documents "the same"
                Expect.stringContains out "CG010  warning  New null-forgiving operator" "severity and title"

            testCase "--explain shows the document"
            <| fun () ->
                let exitCode, out, _ = runCli [ "--explain"; "cg001" ]
                Expect.equal exitCode 0 "exit code"
                Expect.stringStarts out "# CG001" "the document"

            testCase "--explain with an unknown rule"
            <| fun () ->
                let exitCode, out, err = runCli [ "--explain"; "CG999" ]
                Expect.equal exitCode 2 "exit code"
                Expect.isEmpty out "nothing"
                Expect.stringContains err "CG999" "names it"

            testCase "--format sarif"
            <| fun () ->
                let exitCode, out, _ = reportFor "{}" [ "--format"; "sarif" ]
                Expect.equal exitCode 1 "exit code"

                match Sarif.read out with
                | Ok [ run ] ->
                    Expect.equal run.ToolName "change-guard" "tool"
                    Expect.equal (run.Findings |> List.map _.RuleId) [ "CG001" ] "findings"
                    Expect.equal run.Rules.Length Rules.all.Length "every rule"
                | other -> failtest $"{other}"

                Expect.stringContains out "/docs/rules/CG001.md" "a link to the document"

            testCase "--output writes the report to a file"
            <| fun () ->
                withConfig "{}" (fun repo ->
                    let file = Path.Combine(repo.Root, "artifacts", "report.json")
                    let exitCode, out, err = check repo [ "--format"; "json"; "--output"; file ]
                    Expect.equal exitCode 1 "exit code"
                    Expect.isEmpty out "nothing else"
                    Expect.stringContains err "1 error" "the summary"
                    use document = JsonDocument.Parse(File.ReadAllText file)
                    Expect.equal (document.RootElement.GetProperty("findings").GetArrayLength()) 1 "findings")

            testCase "--output does not write to the directory of git, or over a directory"
            <| fun () ->
                withConfig "{}" (fun repo ->
                    for path in [ ".git/x.json"; "src"; ".GIT/hooks/x" ] do
                        let exitCode, _, err = check repo [ "--output"; repo.FullPath path ]
                        Expect.equal exitCode 2 path
                        Expect.isNotEmpty err path)

            testCase "--output does not follow a link in the repository"
            <| fun () ->
                let outside = tempDirectory "agent-gates-outside"

                try
                    withConfig "{}" (fun repo ->
                        let link = repo.FullPath "reports"

                        createDirectoryLink link outside

                        let exitCode, _, err = check repo [ "--output"; Path.Combine(link, "x.json") ]
                        Expect.equal exitCode 2 "exit code"
                        Expect.stringContains err "link" "why"
                        Expect.isEmpty (Directory.GetFiles outside) "nothing was written"
                        deleteLink link)
                finally
                    deleteTree outside

            testCase "--scope with a bad glob is a tool error"
            <| fun () ->
                let exitCode, _, _ = reportFor "{}" [ "--scope"; "../x/**" ]
                Expect.equal exitCode 2 "exit code"
        ]
