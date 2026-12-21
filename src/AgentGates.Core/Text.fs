/// Text helpers: terminal sanitizing, whitespace normalization and line splitting.
module AgentGates.Core.Text

open System
open System.Globalization
open System.Text

/// Makes text from analyzed files safe to print on one terminal line: tabs, line breaks and
/// Unicode line/paragraph separators become spaces; C0/C1 control characters (including ESC, so
/// no ANSI sequences survive), DEL, every format character (Unicode category Cf: bidi overrides
/// and marks, zero-width characters, BOM, tag characters) and lone surrogates are removed.
let sanitizeForTerminal (text: string) : string =
    if isNull text then
        ""
    else
        let sb = StringBuilder(text.Length)
        let mutable i = 0

        while i < text.Length do
            let c = text[i]

            if Char.IsHighSurrogate c && i + 1 < text.Length && Char.IsLowSurrogate text[i + 1] then
                // A valid pair: keep it unless it is a format character (e.g. tag characters).
                if CharUnicodeInfo.GetUnicodeCategory(text, i) <> UnicodeCategory.Format then
                    sb.Append(c).Append(text[i + 1]) |> ignore

                i <- i + 2
            else
                match CharUnicodeInfo.GetUnicodeCategory c with
                | _ when c = '\t' || c = '\n' || c = '\r' -> sb.Append ' ' |> ignore
                | UnicodeCategory.LineSeparator
                | UnicodeCategory.ParagraphSeparator -> sb.Append ' ' |> ignore
                | UnicodeCategory.Control
                | UnicodeCategory.Format
                | UnicodeCategory.Surrogate -> ()
                | _ -> sb.Append c |> ignore

                i <- i + 1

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

/// The text under a `## heading` of a document in markdown, up to the next one. "" when there is none.
let section (heading: string) (document: string) : string =
    match document.ReplaceLineEndings("\n").Split($"\n## {heading}\n", 2) with
    | [| _; rest |] -> (rest.Split("\n## ", 2)[0]).Trim()
    | _ -> ""

/// At most so many characters, with a sign that something is missing. Never half of a surrogate pair.
let shorten (length: int) (text: string) : string =
    if text.Length <= length then
        text
    else
        let cut = length - 1

        let cut =
            if cut > 0 && Char.IsHighSurrogate text[cut - 1] then
                cut - 1
            else
                cut

        text.Substring(0, cut) + "…"
