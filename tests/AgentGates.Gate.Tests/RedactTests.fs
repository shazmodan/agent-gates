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
                "DEPLOY_PRIVATE", "-----BEGIN-----\r\nMIIEvQIBADANBg\nkqhkiG9w0BAQEF\n-----END-----\n"
                "ODD_SECRET", "odd\u200Bsecret\u0007value"
                "DATABASE_URL", "server-one-database"
                "SENTRY_DSN", "dsn-value-1"
                "SESSION_COOKIE", "cookie-value-1"
                "BEARER", "bearer-value-1"
                "URL_SIGNATURE", "signature-value-1"
                "FEED", "https://user:pass-1@example.org/feed"
                "PLAIN_FEED", "https://example.org/feed"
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
                    "a line of a secret with several", "at MIIEvQIBADANBg!", "at ***!"
                    "its last line", "kqhkiG9w0BAQEF", "***"
                    "its lines in one", "x MIIEvQIBADANBg kqhkiG9w0BAQEF", "x *** ***"
                    "a secret that is whole when it is printed", "abcd\u200B1234\u0007efgh", "***"
                    "a secret with characters that are not printed", "oddsecretvalue", "***"
                    "such a secret as it is", "odd\u200Bsecret\u0007value", "***"
                    "a text without a secret stays as it is", "a\u200Bb\nc", "a\u200Bb\nc"
                    "a database", "to server-one-database", "to ***"
                    "a DSN", "dsn-value-1", "***"
                    "a cookie", "cookie-value-1", "***"
                    "a bearer", "bearer-value-1", "***"
                    "a signature", "signature-value-1", "***"
                    "a password in an address", "get https://user:pass-1@example.org/feed", "get ***"
                    "a password in an address of a file",
                    "get https://me:other@example.net/x",
                    "get https://***@example.net/x"
                    "a token in an address of a file",
                    "get https://token@example.net/x",
                    "get https://***@example.net/x"
                    "an address without one", "get https://example.org/feed", "get https://example.org/feed"
                ] do
                testCase name <| fun () -> Expect.equal (redact text) expected name
        ]
