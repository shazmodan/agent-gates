module AgentGates.Gate.Tests.RedactTests

open Expecto
open AgentGates.Gate

[<Tests>]
let tests =
    let redact =
        Redact.create
            [
                "GITHUB_TOKEN", "abcd1234efgh"
                "LONG_TOKEN", "abcd1234efgh5678"
                "NUGET_API_KEY", "key-87654321"
                "SHORT_TOKEN", "true"
                "EMPTY_SECRET", ""
                "HOME", "/home/someone"
            ]

    testList
        "Values of the environment"
        [
            for name, text, expected in
                [
                    "a secret anywhere", "failed for abcd1234efgh!", "failed for ***!"
                    "the longer of two secrets", "abcd1234efgh5678", "***"
                    "another kind of name", "x key-87654321", "x ***"
                    "a value too short to be a secret", "it is true", "it is true"
                    "an ordinary value", "/home/someone/a.cs", "/home/someone/a.cs"
                    "a printed environment", "HOME=/home/someone", "HOME=***"
                    "a short secret in a printed environment", "SHORT_TOKEN=true", "SHORT_TOKEN=***"
                    "an empty one", "EMPTY_SECRET=", "EMPTY_SECRET="
                ] do
                testCase name <| fun () -> Expect.equal (redact text) expected name
        ]
