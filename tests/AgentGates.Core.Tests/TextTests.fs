module AgentGates.Core.Tests.TextTests

open Expecto
open AgentGates.Core

[<Tests>]
let tests =
    testList
        "Text"
        [
            testCase "sanitizeForTerminal removes ANSI escapes, C1 controls, DEL and bidi overrides"
            <| fun () ->
                let input = "a\u001b[31mred\u001b[0m\u009b2J\u007f\u202Eevil\u2066x"
                Expect.equal (Text.sanitizeForTerminal input) "a[31mred[0m2Jevilx" "control characters removed"

            testCase "sanitizeForTerminal turns tabs and line breaks into spaces"
            <| fun () -> Expect.equal (Text.sanitizeForTerminal "a\tb\r\nc\nd") "a b  c d" "one line"

            testCase "sanitizeForTerminal keeps ordinary Unicode"
            <| fun () -> Expect.equal (Text.sanitizeForTerminal "café ✓ 日本") "café ✓ 日本" "unchanged"

            testCase "normalizeWhitespace collapses runs and trims"
            <| fun () -> Expect.equal (Text.normalizeWhitespace "  a \t b\r\n  c ") "a b c" "normalized"

            testCase "splitLines handles LF, CRLF and a missing final newline like git"
            <| fun () ->
                Expect.equal (Text.splitLines "a\nb\n") [ "a"; "b" ] "LF with final newline"
                Expect.equal (Text.splitLines "a\r\nb\r\n") [ "a"; "b" ] "CRLF"
                Expect.equal (Text.splitLines "a\nb") [ "a"; "b" ] "no final newline"
                Expect.equal (Text.splitLines "a\n\nb\n") [ "a"; ""; "b" ] "blank line kept"
                Expect.equal (Text.splitLines "") [] "empty"
        ]
