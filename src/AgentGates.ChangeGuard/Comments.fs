/// Splits the comments of a source file into lines, without their signs. Pure.
module AgentGates.ChangeGuard.Comments

open System
open System.Collections.Generic
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning

/// The lines of the comments at these positions (start, and end exclusive), which are sorted.
/// `openSign` and `closeSign` are those of a block comment. Takes linear time.
let read
    (openSign: string)
    (closeSign: string)
    (text: string)
    (starts: List<int>)
    (comments: struct (int * int) array)
    : CommentLine array =
    let lineEnd line =
        if line < starts.Count then
            starts[line] - 1
        else
            text.Length

    // The first character of a line that is not white space, kept for the next comment on the line.
    let mutable known = 0
    let mutable firstOnLine = 0

    let firstOf line =
        if line <> known then
            let mutable i = starts[line - 1]
            let last = lineEnd line

            while i < last && Char.IsWhiteSpace text[i] do
                i <- i + 1

            known <- line
            firstOnLine <- i

        firstOnLine

    let isBlank first last =
        let mutable i = first

        while i < last && Char.IsWhiteSpace text[i] do
            i <- i + 1

        i >= last

    let startsWith (sign: string) at =
        String.CompareOrdinal(text, at, sign, 0, sign.Length) = 0

    [|
        for struct (first, last) in comments do
            let isBlock = startsWith openSign first

            let isDocumentation =
                if isBlock then
                    startsWith (openSign + "*") first && last - first > 4
                else
                    startsWith "///" first && not (startsWith "////" first)

            // Where the text is, without the signs at both ends.
            let contentStart =
                let mutable i = first + 2

                while i < last && (text[i] = '/' && not isBlock || text[i] = '*' && isBlock) do
                    i <- i + 1

                i

            let contentEnd =
                if isBlock && last - 2 >= contentStart && startsWith closeSign (last - 2) then
                    last - 2
                else
                    last

            let mutable line = firstIndex starts.Count (fun i -> starts[i] <= first)

            while line <= starts.Count && (starts[line - 1] < last || starts[line - 1] <= first) do
                let partStart = max first (firstOf line)
                let partEnd = min last (lineEnd line)

                let mutable from = max contentStart partStart

                // The star at the start of the lines of a block comment.
                if
                    isBlock
                    && partStart > first
                    && from < contentEnd
                    && text[from] = '*'
                    && (from + 1 >= partEnd || Char.IsWhiteSpace text[from + 1])
                then
                    from <- from + 1

                let upTo = min contentEnd partEnd

                {
                    Line = line
                    Column = max first (starts[line - 1]) - starts[line - 1] + 1
                    Text =
                        if upTo > from then
                            text.Substring(from, min maxSnippet (upTo - from)).Trim()
                        else
                            ""
                    IsWholeLine = firstOf line >= first && isBlank partEnd (lineEnd line)
                    IsDocumentation = isDocumentation
                }

                line <- line + 1
    |]
