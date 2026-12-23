module AgentGates.Gate.Tests.ConfigTests

open System
open System.IO
open System.Text.Json
open Expecto
open Json.Schema
open AgentGates.Core.Findings
open AgentGates.Gate.Config

/// The example of the plan.
let example =
    """{
  "$schema": "https://raw.githubusercontent.com/shazmodan/agent-gates/main/schemas/gate.schema.json",
  "solution": "MySolution.sln",
  "since": "main",
  "steps": [
    { "id": "build", "builtin": "build", "modes": ["fast", "full"] },
    { "id": "format", "builtin": "format", "modes": ["fast", "full"] },
    { "id": "change-guard", "builtin": "change-guard", "args": ["--scope", "src/Auth/**"] },
    { "id": "test", "builtin": "test", "modes": ["full"], "dependsOn": ["build"] },
    { "id": "diff-coverage", "builtin": "diff-coverage", "modes": ["full"], "dependsOn": ["test"], "threshold": 85 },
    { "id": "nuget-audit", "builtin": "nuget-audit", "modes": ["full"] },
    { "id": "arch", "command": "dotnet", "args": ["run", "--", "--sarif", "{out}/arch.sarif"],
      "produces": { "sarif": "{out}/arch.sarif" }, "modes": ["full"], "baseline": true, "timeoutSeconds": 300 }
  ],
  "policy": { "failOn": "warning", "newCode": { "diffCoverage": 90, "mutationScore": 60 }, "legacy": "count-only" }
}"""

let private steps (text: string) = $"{{ \"steps\": [ {text} ] }}"
let private build = "{ \"id\": \"build\", \"builtin\": \"build\" }"
let private withTop (text: string) = $"{{ {text}, \"steps\": [ {build} ] }}"

let private command (more: string) =
    steps $"{{ \"id\": \"a\", \"command\": \"x\"{more} }}"

let private stryker (more: string) =
    steps $"{{ \"id\": \"a\", \"builtin\": \"stryker\", {more} }}"

let private mutation (more: string) =
    steps $"{{ \"id\": \"a\", \"builtin\": \"fsmutate\", {more} }}"

/// What is wrong, a text, and what the message must name.
let private refusedByBoth =
    [
        "no steps", "{ }", [ "steps" ]
        "an empty list of steps", "{ \"steps\": [] }", [ "steps" ]
        "an unknown property", withTop "\"solutions\": \"a.sln\"", [ "solutions" ]
        "an unknown property of a step", command ", \"timeout\": 3", [ "timeout"; "steps[0]" ]
        "an unknown builtin", steps "{ \"id\": \"a\", \"builtin\": \"biuld\" }", [ "biuld"; "steps[0].builtin" ]
        "the builtin with the name that it had before",
        steps "{ \"id\": \"a\", \"builtin\": \"floorplan-diff\" }",
        [ "steps[0].builtin"; "is called 'sightlines-diff' now"; "sightlines.json" ]
        "a step without an id", steps "{ \"builtin\": \"build\" }", [ "id"; "steps[0]" ]
        "a step without work", steps "{ \"id\": \"a\" }", [ "builtin"; "command" ]
        "a step with two kinds of work", command ", \"builtin\": \"build\"", [ "builtin"; "command" ]
        "an id that is a path", steps "{ \"id\": \"../a\", \"builtin\": \"build\" }", [ "../a" ]
        "an id in upper case", steps "{ \"id\": \"Build\", \"builtin\": \"build\" }", [ "Build" ]
        "an id like an option", steps "{ \"id\": \"-a\", \"builtin\": \"build\" }", [ "-a" ]
        "an unknown mode", command ", \"modes\": [\"quick\"]", [ "quick"; "steps[0].modes[0]" ]
        "no mode", command ", \"modes\": []", [ "steps[0].modes" ]
        "a timeout of 0", command ", \"timeoutSeconds\": 0", [ "timeoutSeconds" ]
        "a timeout that is too long", command ", \"timeoutSeconds\": 86401", [ "timeoutSeconds" ]
        "a threshold above 100",
        steps "{ \"id\": \"a\", \"builtin\": \"diff-coverage\", \"threshold\": 101 }",
        [ "threshold" ]
        "a threshold for another builtin",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"threshold\": 1 }",
        [ "threshold" ]
        "a threshold for a command", command ", \"threshold\": 1", [ "threshold" ]
        "a builtin that produces",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"produces\": { \"sarif\": \"{out}/a\" } }",
        [ "produces" ]
        "a builtin with a baseline",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"baseline\": true }",
        [ "baseline" ]
        "a result outside of {out}", command ", \"produces\": { \"sarif\": \"a.sarif\" }", [ "a.sarif" ]
        "a result that leaves {out}", command ", \"produces\": { \"sarif\": \"{out}/../a.sarif\" }", [ "../a.sarif" ]
        "a result with a device name", command ", \"produces\": { \"sarif\": \"{out}/NUL.sarif\" }", [ "NUL" ]
        "a result with a device name with a superscript",
        command ", \"produces\": { \"sarif\": \"{out}/COM\u00b9.sarif\" }",
        [ "COM\u00b9" ]
        "a result with the device name of the console",
        command ", \"produces\": { \"sarif\": \"{out}/CONIN$\" }",
        [ "CONIN$" ]
        "a result in a stream", command ", \"produces\": { \"sarif\": \"{out}/a:b\" }", [ "a:b" ]
        "a result with {out} twice", command ", \"produces\": { \"sarif\": \"{out}/a/{out}\" }", [ "produces.sarif" ]
        "a result with a backslash", command ", \"produces\": { \"sarif\": \"{out}/a\\\\b\" }", [ "produces.sarif" ]
        "a result without a name", command ", \"produces\": { \"sarif\": \"{out}/\" }", [ "produces.sarif" ]
        "a result that ends in a dot", command ", \"produces\": { \"sarif\": \"{out}/a.\" }", [ "produces.sarif" ]
        "arguments for build",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"args\": [\"--no-restore\"] }",
        [ "steps[0].args" ]
        "a $schema that is no text", withTop "\"$schema\": 5", [ "$schema" ]
        "produces without a file", command ", \"produces\": { }", [ "sarif" ]
        "an argument that is no text", command ", \"args\": [1]", [ "steps[0].args[0]" ]
        "a solution that is none", withTop "\"solution\": \"README.md\"", [ "README.md" ]
        "an unknown severity", withTop "\"policy\": { \"failOn\": \"note\" }", [ "note"; "policy.failOn" ]
        "an unknown way for old findings", withTop "\"policy\": { \"legacy\": \"fail\" }", [ "policy.legacy" ]
        "a score above 100", withTop "\"policy\": { \"newCode\": { \"mutationScore\": 101 } }", [ "mutationScore" ]
        "analyzers for another builtin",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"analyzers\": [\"a\"] }",
        [ "steps[0].analyzers"; "fsharp-analyzers" ]
        "projects to leave out for a command",
        command ", \"exclude\": [\"a/**\"]",
        [ "steps[0].exclude"; "fsharp-analyzers" ]
        "projects to leave out that are no glob",
        steps "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"exclude\": [\"\"] }",
        [ "steps[0].exclude[0]" ]
        "limits for the analyzers for F#",
        steps "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"limits\": { \"length\": 5 } }",
        [ "steps[0].limits"; "csharp-complexity" ]
        "the tests to include of 0.2.0",
        steps "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"includeTests\": false }",
        [ "steps[0].includeTests: was removed"; "'exclude'" ]
        "limits for another builtin",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"limits\": { \"length\": 5 } }",
        [ "steps[0].limits"; "csharp-complexity" ]
        "analyzers for the complexity of C#",
        steps "{ \"id\": \"a\", \"builtin\": \"csharp-complexity\", \"analyzers\": [\"a\"] }",
        [ "steps[0].analyzers" ]
        "tests to include for the complexity of C#",
        steps "{ \"id\": \"a\", \"builtin\": \"csharp-complexity\", \"includeTests\": true }",
        [ "steps[0].includeTests" ]
        "files to leave out for another builtin",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"exclude\": [\"a/**\"] }",
        [ "steps[0].exclude"; "csharp-complexity" ]
        "files to leave out that are no list",
        steps "{ \"id\": \"a\", \"builtin\": \"csharp-complexity\", \"exclude\": \"a\" }",
        [ "steps[0].exclude" ]
        "a limit that does not exist",
        steps "{ \"id\": \"a\", \"builtin\": \"csharp-complexity\", \"limits\": { \"size\": 5 } }",
        [ "size" ]
        "a limit below 0",
        steps "{ \"id\": \"a\", \"builtin\": \"csharp-complexity\", \"limits\": { \"length\": -1 } }",
        [ "steps[0].limits.length" ]
        "a limit that is no whole number",
        steps "{ \"id\": \"a\", \"builtin\": \"csharp-complexity\", \"limits\": { \"length\": 1.5 } }",
        [ "steps[0].limits.length" ]
        "analyzers that are no list",
        steps "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"analyzers\": \"a\" }",
        [ "steps[0].analyzers" ]
        "analyzers without a name",
        steps "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"analyzers\": [\"\"] }",
        [ "steps[0].analyzers[0]" ]
        "a project for another builtin",
        steps "{ \"id\": \"a\", \"builtin\": \"build\", \"project\": \"a.fsproj\" }",
        [ "steps[0].project"; "fsmutate" ]
        "tests for a command", command ", \"tests\": [\"a.fsproj\"]", [ "tests"; "fsmutate" ]
        "fsmutate without a project", mutation "\"tests\": [\"t.fsproj\"]", [ "'project' is missing" ]
        "fsmutate without tests", mutation "\"project\": \"a.fsproj\"", [ "'tests' is missing" ]
        "fsmutate with no tests", mutation "\"project\": \"a.fsproj\", \"tests\": []", [ "steps[0].tests" ]
        "fsmutate on a solution", mutation "\"project\": \"a.sln\", \"tests\": [\"t.fsproj\"]", [ "a.sln" ]
        "fsmutate with an option as a project",
        mutation "\"project\": \"a.fsproj\", \"tests\": [\"--exclude=a.fsproj\"]",
        [ "steps[0].tests[0]" ]
        "fsmutate in the mode fast",
        mutation "\"project\": \"a.fsproj\", \"tests\": [\"t.fsproj\"], \"modes\": [\"fast\", \"full\"]",
        [ "steps[0].modes" ]
        "arguments for fsmutate",
        mutation "\"project\": \"a.fsproj\", \"tests\": [\"t.fsproj\"], \"args\": [\"--mutators\", \"bool\"]",
        [ "steps[0].args" ]
        "analyzers for fsmutate",
        mutation "\"project\": \"a.fsproj\", \"tests\": [\"t.fsproj\"], \"analyzers\": [\"a\"]",
        [ "steps[0].analyzers" ]
        "stryker without tests", stryker "\"project\": \"a.csproj\"", [ "'tests' is missing" ]
        "stryker on an F# project",
        stryker "\"project\": \"a.fsproj\", \"tests\": [\"t.csproj\"]",
        [ "steps[0].project"; "a.fsproj" ]
        "fsmutate on a C# project",
        mutation "\"project\": \"a.csproj\", \"tests\": [\"t.fsproj\"]",
        [ "steps[0].project"; "a.csproj" ]
        "stryker in the mode fast",
        stryker "\"project\": \"a.csproj\", \"tests\": [\"t.csproj\"], \"modes\": [\"fast\"]",
        [ "steps[0].modes" ]
        "arguments for stryker",
        stryker "\"project\": \"a.csproj\", \"tests\": [\"t.csproj\"], \"args\": [\"--break-at\", \"0\"]",
        [ "steps[0].args" ]
        "arguments for the analyzers",
        steps "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"args\": [\"--exclude-files\"] }",
        [ "steps[0].args" ]
    ]

let private guard (args: string) =
    steps $"{{ \"id\": \"a\", \"builtin\": \"change-guard\", \"args\": [{args}] }}"

let private analyzers (path: string) =
    steps $"{{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"analyzers\": [\"{path}\"] }}"

/// What the schema accepts, because it cannot say it or would be hard to read.
let private refusedByTool =
    [
        "change-guard that accepts its own configuration",
        guard "\"--accept-config-change\"",
        [ "--accept-config-change" ]
        "change-guard with another base", guard "\"--since\", \"HEAD\"", [ "--since" ]
        "change-guard with an option after a scope",
        guard "\"--scope\", \"src/**\", \"--since=HEAD\"",
        [ "--since=HEAD" ]
        "change-guard with an option as a scope",
        guard "\"--scope\", \"--accept-config-change\"",
        [ "--accept-config-change" ]
        "change-guard with a scope that is missing", guard "\"--scope\"", [ "--scope" ]
        "change-guard with a scope outside of the repository", guard "\"--scope\", \"../x\"", [ "../x" ]
        "a command with a control character",
        steps "{ \"id\": \"a\", \"command\": \"x\\u0000\" }",
        [ "steps[0].command" ]
        "the same id twice", steps $"{build}, {build}", [ "'build'" ]
        "a dependency that does not exist", command ", \"dependsOn\": [\"b\"]", [ "'b'"; "'a'" ]
        "a step that depends on itself", command ", \"dependsOn\": [\"a\"]", [ "circle"; "a -> a" ]
        "a circle of dependencies",
        steps
            "{ \"id\": \"a\", \"command\": \"x\", \"dependsOn\": [\"b\"] },
             { \"id\": \"b\", \"command\": \"x\", \"dependsOn\": [\"c\"] },
             { \"id\": \"c\", \"command\": \"x\", \"dependsOn\": [\"b\"] }",
        [ "circle"; "b -> c -> b" ]
        "a dependency that does not run in the same mode",
        steps
            "{ \"id\": \"a\", \"command\": \"x\", \"modes\": [\"full\"] },
             { \"id\": \"b\", \"command\": \"x\", \"dependsOn\": [\"a\"] }",
        [ "'a'"; "'b'"; "fast" ]
        "an id that is a device", steps "{ \"id\": \"com1\", \"builtin\": \"build\" }", [ "com1" ]
        "a solution outside of the repository", withTop "\"solution\": \"../a.sln\"", [ "solution" ]
        "a solution like an option", withTop "\"solution\": \"-a.sln\"", [ "solution" ]
        "a solution like a response file", withTop "\"solution\": \"@a.sln\"", [ "solution" ]
        "a base like an option", withTop "\"since\": \"--output=x\"", [ "since" ]
        "a property that is there twice", withTop "\"since\": \"a\", \"since\": \"b\"", [ "'since'" ]
        "analyzers outside of the repository", analyzers "../x", [ "../x"; "steps[0].analyzers[0]" ]
        "analyzers with a full path", analyzers "C:/x", [ "C:/x" ]
        "analyzers from the top of the disk", analyzers "/x", [ "/x" ]
        "analyzers that leave the packages", analyzers "{nuget}/../x", [ "../x" ]
        "analyzers in another placeholder", analyzers "{out}/x", [ "{out}/x" ]
        "a NUL in an argument", command ", \"args\": [\"a\\u0000\"]", [ "NUL" ]
    ]

let private schema =
    lazy
        (use stream =
            Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream "gate.schema.json"

         use reader = new StreamReader(stream)
         JsonSchema.FromText(reader.ReadToEnd()))

let private isValid (text: string) =
    use document = JsonDocument.Parse text
    schema.Value.Evaluate(document.RootElement).IsValid

let private accepted what text =
    match parse text with
    | Ok config -> config
    | Error message -> failtest $"{what}: {message}"

[<Tests>]
let tests =
    testList
        "Configuration"
        [
            testCase "the example of the plan"
            <| fun () ->
                Expect.isTrue (isValid example) "the schema"
                let config = accepted "example" example
                Expect.equal config.Solution (Some "MySolution.sln") "solution"
                Expect.equal config.Policy.FailOn Severity.Warning "failOn"
                Expect.equal (config.Policy.DiffCoverage, config.Policy.MutationScore) (90, 60) "policy"

                Expect.equal
                    (config.Steps |> List.map _.Id)
                    [
                        "build"
                        "format"
                        "change-guard"
                        "test"
                        "diff-coverage"
                        "nuget-audit"
                        "arch"
                    ]
                    "the order of the file"

                let step id =
                    config.Steps |> List.find (fun s -> s.Id = id)

                Expect.equal (step "change-guard").Args [ "--scope"; "src/Auth/**" ] "arguments"
                Expect.equal (step "change-guard").Modes (set [ Fast; Full ]) "both modes by default"
                Expect.equal (step "test").Modes (set [ Full ]) "one mode"
                Expect.equal (step "test").DependsOn [ "build" ] "dependencies"
                Expect.equal (step "diff-coverage").Threshold (Some 85) "threshold"
                Expect.equal (step "build").Timeout (TimeSpan.FromMinutes 10.0) "the usual time"
                Expect.equal (step "arch").Timeout (TimeSpan.FromMinutes 5.0) "another time"

                Expect.equal
                    (step "arch").Work
                    (Command
                        {
                            Executable = "dotnet"
                            Sarif = Some "{out}/arch.sarif"
                            Baseline = true
                        })
                    "a command"

            testCase "the analyzers for F#"
            <| fun () ->
                let text =
                    steps
                        "{ \"id\": \"a\", \"builtin\": \"fsharp-analyzers\", \"analyzers\": [\"{nuget}/a.b/1.0.0-x.1/fs\", \"tools/x\"], \"exclude\": [\"tests/**\"] }"

                Expect.isTrue (isValid text) "the schema"

                Expect.equal
                    (accepted "analyzers" text).Steps[0].Work
                    (Builtin(
                        FSharpAnalyzers
                            {
                                Paths = [ "{nuget}/a.b/1.0.0-x.1/fs"; "tools/x" ]
                                Exclude = [ "tests/**" ]
                            }
                    ))
                    "read"

            testCase "the limits for C#"
            <| fun () ->
                let read more =
                    let text = steps $"{{ \"id\": \"a\", \"builtin\": \"csharp-complexity\"{more} }}"

                    Expect.isTrue (isValid text) "the schema"
                    (accepted "limits" text).Steps[0].Work

                let standard: Limits =
                    {
                        Complexity = 15
                        Nesting = 3
                        Parameters = 7
                        Length = 60
                    }

                Expect.equal (read "") (Builtin(CSharpComplexity { Limits = standard; Exclude = [] })) "without any"

                Expect.equal
                    (read ", \"limits\": { \"nesting\": 0, \"length\": 100000 }, \"exclude\": [ \"tests/**\" ]")
                    (Builtin(
                        CSharpComplexity
                            {
                                Limits =
                                    { standard with
                                        Nesting = 0
                                        Length = 100000
                                    }
                                Exclude = [ "tests/**" ]
                            }
                    ))
                    "with some"

            testCase "a comment is not JSON"
            <| fun () -> Expect.isError (parse (steps build + " // x")) "accepted"

            testCase "the solution is read in one form"
            <| fun () ->
                let config = accepted "solution" (withTop "\"solution\": \"./src\\\\A.slnx\"")
                Expect.equal config.Solution (Some "src/A.slnx") "solution"

            testCase "a result in a directory, with dots in its name"
            <| fun () ->
                let text = command ", \"produces\": { \"sarif\": \"{out}/a b/.x/con1.v1.sarif\" }"
                Expect.isTrue (isValid text) "the schema"
                accepted "result" text |> ignore

            testCase "what is not set"
            <| fun () ->
                Expect.isTrue (isValid (steps build)) "the schema"
                let config = accepted "shortest" (steps build)
                Expect.equal (config.Solution, config.Since, config.Policy) (None, "main", defaultPolicy) "defaults"

            testCase "the schema has the builtins of the tool"
            <| fun () ->
                for name, builtin in builtins do
                    // This one does not work without them.
                    let more, builtin =
                        match builtin with
                        | Fsmutate _ ->
                            ", \"project\": \"src/a.fsproj\", \"tests\": [\"t.fsproj\", \"u.FSPROJ\"]",
                            Fsmutate
                                {
                                    Project = "src/a.fsproj"
                                    Tests = [ "t.fsproj"; "u.FSPROJ" ]
                                }
                        | Stryker _ ->
                            ", \"project\": \"src/a.csproj\", \"tests\": [\"t.csproj\", \"u.CSPROJ\"]",
                            Stryker
                                {
                                    Project = "src/a.csproj"
                                    Tests = [ "t.csproj"; "u.CSPROJ" ]
                                }
                        | builtin -> "", builtin

                    let text = steps $"{{ \"id\": \"a\", \"builtin\": \"{name}\"{more} }}"
                    Expect.isTrue (isValid text) name
                    Expect.equal (accepted name text).Steps[0].Work (Builtin builtin) name

            testCase "fsmutate runs in the mode full when nothing else is said"
            <| fun () ->
                let text =
                    mutation "\"project\": \"a.fsproj\", \"tests\": [\"t.fsproj\"], \"threshold\": 60"

                Expect.isTrue (isValid text) "the schema"
                let step = (accepted "mutation" text).Steps[0]
                Expect.equal (step.Modes, step.Threshold) (set [ Full ], Some 60) "the step"

            testCase "a step can depend on a later one"
            <| fun () ->
                let text =
                    steps $"{{ \"id\": \"a\", \"command\": \"x\", \"dependsOn\": [\"build\"] }}, {build}"

                Expect.equal (accepted "later" text).Steps.Length 2 "steps"

            testCase "many steps that depend on many others are checked in time"
            <| fun () ->
                let all =
                    [
                        for i in 0..199 ->
                            let before = String.Join(",", [ for j in 0 .. i - 1 -> $"\"s{j}\"" ])
                            $"{{ \"id\": \"s{i}\", \"command\": \"x\", \"dependsOn\": [{before}] }}"
                    ]

                let watch = Diagnostics.Stopwatch.StartNew()
                let config = accepted "many" (steps (String.Join(",", all)))
                Expect.equal config.Steps.Length 200 "steps"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 10.0) "time"

            testCase "only {out} is replaced in arguments"
            <| fun () ->
                let text =
                    steps
                        "{ \"id\": \"a\", \"command\": \"x\", \"args\": [\"$HOME\", \"%PATH%\", \"{other}\", \"\", \"--o={out}/a\", \"{OUT}\"] }"

                let args = (accepted "arguments" text).Steps[0].Args

                Expect.equal
                    (args |> List.map (expand "C:/repo/.gate/run/a"))
                    [ "$HOME"; "%PATH%"; "{other}"; ""; "--o=C:/repo/.gate/run/a/a"; "{OUT}" ]
                    "arguments"

            for name, text, expected in refusedByBoth @ refusedByTool do
                testCase $"refused: {name}"
                <| fun () ->
                    let message = Expect.wantError (parse text) "accepted"

                    for part in expected do
                        Expect.stringContains message part "names it"

            for name, text, _ in refusedByTool do
                testCase $"not refused by the schema: {name}"
                <| fun () -> Expect.isTrue (isValid text) text

            for name, text, _ in refusedByBoth do
                testCase $"refused by the schema too: {name}"
                <| fun () -> Expect.isFalse (isValid text) text
        ]
