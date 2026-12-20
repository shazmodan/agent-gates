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
            refused
                "CG090 cannot be excepted"
                "{ \"allow\": [ { \"rule\": \"CG090\", \"path\": \"**\", \"reason\": \"r\" } ] }"
                [ "CG090" ]
            refused "CG000 cannot be switched off" "{ \"rules\": { \"CG000\": \"off\" } }" [ "CG000" ]
            refused "an unknown severity" "{ \"rules\": { \"CG001\": \"info\" } }" [ "info"; "rules.CG001" ]
            refused "a rule without a severity" "{ \"rules\": { \"CG001\": { \"paths\": [ \"a\" ] } } }" [ "severity" ]
            refused "text that is not Unicode" "{ \"rules\": { \"\\ud800\": \"off\" } }" [ "Unicode" ]
            refused
                "too many assertion patterns"
                ("{ \"assertionPatterns\": { \"add\": ["
                 + String.Join(",", [ for i in 1..1000 -> $"\"*A{i}*b*\"" ])
                 + "] } }")
                [ "assertionPatterns" ]
            refused
                "a very long assertion pattern"
                ("{ \"assertionPatterns\": { \"add\": [ \"" + String('a', 1_000) + "\" ] } }")
                [ "assertionPatterns" ]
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

            for config in
                [
                    "{ \"rules\": { \"CG090\": \"off\" } }"
                    "{ \"rules\": { \"CG090\": { \"severity\": \"note\" } } }"
                    "{ \"rules\": { \"CG090\": { \"severity\": \"off\", \"paths\": [ \"**\" ] } } }"
                ] do
                testCase $"one that changes its own guard is an error: {config}"
                <| fun () ->
                    withConfig "{}" (fun repo ->
                        repo.Write("src/A.cs", code)
                        repo.Write(configPath, config)
                        let exitCode, out, err = check repo []
                        Expect.equal exitCode 1 (out + err)
                        Expect.stringContains out "E CG090 .changeguard.json" "reported as an error"
                        Expect.stringContains err "CG090" "says that it has no effect"
                        let exitCode, out, err = check repo [ "--accept-config-change" ]
                        Expect.equal exitCode 0 (out + err)
                        // Later changes are still guarded.
                        repo.Commit "the guard is off" |> ignore
                        repo.Write(configPath, off)
                        let exitCode, out, _ = check repo []
                        Expect.equal exitCode 1 out
                        Expect.stringContains out "E CG090" "still guarded")

            testCase "an exception for its own guard is refused, also in a change"
            <| fun () ->
                withConfig "{}" (fun repo ->
                    repo.Write(
                        configPath,
                        "{ \"allow\": [ { \"rule\": \"CG090\", \"path\": \"**\", \"reason\": \"r\" } ] }"
                    )

                    for args in [ []; [ "--accept-config-change" ] ] do
                        let exitCode, out, err = check repo args
                        Expect.equal exitCode 2 out
                        Expect.stringContains err "CG090" "names it")

            for flag in [ "--skip-worktree"; "--assume-unchanged" ] do
                for file in [ configPath; "src/B.cs" ] do
                    testCase $"a change that git hides with {flag} is a tool error: {file}"
                    <| fun () ->
                        withConfig "{}" (fun repo ->
                            repo.Git [ "update-index"; flag; file ] |> ignore
                            repo.Write(file, (if file = configPath then off else suppressed))
                            let exitCode, out, err = check repo []
                            Expect.equal exitCode 2 out
                            Expect.stringContains err file "names it"
                            let exitCode, _, _ = check repo [ "--head"; "HEAD" ]
                            Expect.equal exitCode 0 "a commit has no hidden changes")

            testCase "one that was put back after it was read is noticed"
            <| fun () ->
                withConfig "{}" (fun repo ->
                    let git = repo.Open()
                    let sha = repo.Git([ "rev-parse"; "HEAD" ]).Trim()

                    let load () =
                        match ConfigFile.load Settings.defaults git None None |> Async.RunSynchronously with
                        | Ok loaded -> Option.get loaded.Source
                        | Error reason -> failtest reason

                    let isUnchanged source =
                        ConfigFile.isUnchanged git sha source |> Async.RunSynchronously

                    Expect.equal (isUnchanged (load ())) (Ok true) "the same"
                    repo.Write(configPath, off)
                    let source = load ()
                    repo.Write(configPath, "{}")
                    Expect.equal (isUnchanged source) (Ok false) "another text was read"
                    repo.Delete configPath
                    Expect.equal (isUnchanged (load ())) (Ok false) "not there")

            testCase "another line ending is not a change"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ ".gitattributes", "*.json text eol=crlf\n"; configPath, "{\n}\n" ]

                repo.Write(configPath, "{\r\n}\r\n")
                let exitCode, out, err = check repo []
                Expect.equal exitCode 0 (out + err)

            testCase "a byte-order mark does not matter, in the working tree and in a commit"
            <| fun () ->
                withConfig ("\uFEFF" + off) (fun repo ->
                    let bytes = File.ReadAllBytes(repo.FullPath configPath)
                    Expect.equal bytes[0..2] [| 0xEFuy; 0xBBuy; 0xBFuy |] "the file has one"
                    let exitCode, out, err = check repo []
                    Expect.equal exitCode 0 (out + err)
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    let sha = repo.Commit "change"
                    let exitCode, out, err = check repo [ "--head"; sha ]
                    Expect.equal exitCode 0 (out + err))

            testCase "one with another case in git is refused, in the working tree and in a commit"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/A.cs", code; ".ChangeGuard.json", "{}" ]

                for args in [ []; [ "--head"; "HEAD" ] ] do
                    let exitCode, out, err = check repo args
                    Expect.equal exitCode 2 out
                    Expect.stringContains err "case" "why"

            testCase "a link in a commit is refused"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/A.cs", code; "target", "{}" ]
                // Written to the index only, because Windows does not let every user make a link.
                let blob = repo.Git([ "hash-object"; "-w"; "target" ]).Trim()

                repo.Git [ "update-index"; "--add"; "--cacheinfo"; $"120000,{blob},{configPath}" ]
                |> ignore

                repo.Git [ "commit"; "-q"; "-m"; "link" ] |> ignore
                let exitCode, out, err = check repo [ "--head"; "HEAD" ]
                Expect.equal exitCode 2 out
                Expect.stringContains err "link" "why"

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

            testCase "a relative path starts at the current directory"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/A.cs", code; "eng/guard.json", "{}" ]
                repo.Write("eng/guard.json", off)
                let file = Path.Combine(repo.Root, "eng", "guard.json")
                let relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), file)
                let exitCode, out, _ = check repo [ "--config"; relative ]
                Expect.equal exitCode 1 out
                Expect.stringContains out "CG090 eng/guard.json" "found"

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

                        try
                            let exitCode, _, err = check repo [ "--output"; Path.Combine(link, "x.json") ]
                            Expect.equal exitCode 2 "exit code"
                            Expect.stringContains err "link" "why"
                            Expect.isEmpty (Directory.GetFiles outside) "nothing was written"
                        finally
                            deleteLink link)
                finally
                    deleteTree outside

            testCase "--scope with a bad glob is a tool error"
            <| fun () ->
                let exitCode, _, _ = reportFor "{}" [ "--scope"; "../x/**" ]
                Expect.equal exitCode 2 "exit code"
        ]
