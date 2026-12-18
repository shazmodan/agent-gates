/// Text helpers: terminal sanitizing, whitespace normalization and line splitting.
module AgentGates.Core.Text

open System
open System.Text

let private isBidiControl (c: char) =
    (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')

let private isStripped (c: char) =
    (c < ' ' && c <> '\t' && c <> '\n' && c <> '\r')
    || c = '\u007F'
    || (c >= '\u0080' && c <= '\u009F')
    || isBidiControl c

/// Makes text from analyzed files safe to print on one terminal line: tabs and line breaks
/// become spaces; other C0/C1 control characters (including ESC, so no ANSI sequences survive),
/// DEL and Unicode bidirectional overrides are removed.
let sanitizeForTerminal (text: string) : string =
    if isNull text then
        ""
    else
        let sb = StringBuilder(text.Length)

        for c in text do
            if c = '\t' || c = '\n' || c = '\r' then
                sb.Append ' ' |> ignore
            elif not (isStripped c) then
                sb.Append c |> ignore

        sb.ToString()

/// Collapses every run of whitespace to a single space and trims the ends.
let normalizeWhitespace (text: string) : string =
    if isNull text then
        ""
    else
        String.Join(" ", text.Split((null: char array), StringSplitOptions.RemoveEmptyEntries))

/// Splits text into lines the way git numbers them: '\n' ends a line, a '\r' before it is
/// dropped, and a final line terminator does not start an empty extra line.
let splitLines (text: string) : string list =
    if String.IsNullOrEmpty text then
        []
    else
        let parts = text.Split '\n'

        let parts =
            if text.EndsWith "\n" then
                Array.take (parts.Length - 1) parts
            else
                parts

        parts
        |> Array.map (fun l -> if l.EndsWith "\r" then l.Substring(0, l.Length - 1) else l)
        |> List.ofArray
