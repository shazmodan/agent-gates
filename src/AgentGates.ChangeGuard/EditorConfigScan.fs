/// Reads `.editorconfig` and `.globalconfig` files the way the compiler does. Pure.
module AgentGates.ChangeGuard.EditorConfigScan

open System
open System.Collections.Generic
open AgentGates.ChangeGuard.Model

/// The characters that end a line for the compiler. Git only counts '\n'.
let private lineEnds = [| '\r'; '\n'; '\u0085'; '\u2028'; '\u2029' |]

/// Cuts off a comment, which starts at `#` or `;`.
let private withoutComment (text: string) =
    match text.IndexOfAny [| '#'; ';' |] with
    | -1 -> text
    | i -> text.Substring(0, i)

/// Reads every setting with the section that it is in.
let scan: Scanner =
    fun path text ->
        let entries = List<ConfigEntry>()
        let mutable section = ""
        let mutable line = 1
        let mutable lineStart = 0
        let mutable start = 0

        while start < text.Length do
            let next =
                match text.IndexOfAny(lineEnds, start) with
                | -1 -> text.Length
                | i -> i

            let content = text.Substring(start, next - start)
            let trimmed = content.Trim()

            if trimmed.StartsWith '[' then
                // A section name can contain `#` and `;` only with a backslash, and `]` inside brackets.
                let name =
                    trimmed.Replace("\\#", "\u0001").Replace("\\;", "\u0002") |> withoutComment

                match name.LastIndexOf ']' with
                | last when last > 1 -> section <- name.Substring(1, last - 1).Trim().ToLowerInvariant()
                | _ -> ()
            elif trimmed <> "" && trimmed[0] <> '#' && trimmed[0] <> ';' then
                match trimmed.IndexOfAny [| '='; ':' |] with
                | separator when separator > 0 ->
                    let column = start + content.IndexOf trimmed[0] - lineStart + 1

                    entries.Add
                        {
                            Section = section
                            Key = trimmed.Substring(0, separator).TrimEnd().ToLowerInvariant()
                            Value = (withoutComment (trimmed.Substring(separator + 1))).Trim().ToLowerInvariant()
                            Location =
                                {
                                    Path = path
                                    StartLine = line
                                    StartColumn = column
                                    EndLine = line
                                    EndColumn = column + trimmed.Length
                                }
                        }
                | _ -> ()

            if next < text.Length && text[next] = '\n' then
                line <- line + 1
                lineStart <- next + 1

            start <- next + 1

        { emptyScan with
            Contents = EditorConfig(List.ofSeq entries)
        }

/// Whether a path is that of an analyzer configuration.
let isConfig (path: string) : bool =
    let name = path.Substring(path.LastIndexOf '/' + 1)

    name.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".globalconfig", StringComparison.OrdinalIgnoreCase)
