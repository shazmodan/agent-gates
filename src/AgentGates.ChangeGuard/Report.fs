/// Pure text and JSON rendering of findings.
module AgentGates.ChangeGuard.Report

open System.IO
open System.Text
open System.Text.Json
open AgentGates.Core
open AgentGates.Core.Findings

/// What a report says about the run itself.
type ReportInfo =
    {
        Version: string
        /// The ref the base was computed from.
        Since: string
        BaseSha: string
        /// None means the working tree.
        HeadSha: string option
    }

let private count (severity: Severity) (findings: Finding list) =
    findings |> List.filter (fun f -> f.Severity = severity) |> List.length

let private marker (unicode: bool) (severity: Severity) =
    match severity, unicode with
    | Severity.Error, true -> "✗"
    | Severity.Warning, true -> "⚠"
    | Severity.Note, true -> "ℹ"
    | Severity.Error, false -> "E"
    | Severity.Warning, false -> "W"
    | Severity.Note, false -> "N"

/// One line per finding, then a summary line. Text from the repository is sanitized.
let text (unicode: bool) (info: ReportInfo) (findings: Finding list) : string =
    let sb = StringBuilder()

    for f in findings do
        let location =
            match f.Location with
            | None -> ""
            | Some l when l.StartLine = 0 -> $" {Text.sanitizeForTerminal l.Path}"
            | Some l -> $" {Text.sanitizeForTerminal l.Path}:{l.StartLine}:{l.StartColumn}"

        sb
            .Append(marker unicode f.Severity)
            .Append(' ')
            .Append(f.RuleId)
            .Append(location)
            .Append("  ")
            .Append(Text.sanitizeForTerminal f.Message)
            .Append('\n')
        |> ignore

    let counted severity noun =
        match count severity findings with
        | 1 -> $"1 {noun}"
        | n -> $"{n} {noun}s"

    let summary =
        [
            counted Severity.Error "error"
            counted Severity.Warning "warning"
            counted Severity.Note "note"
        ]
        |> String.concat ", "

    let shortSha = info.BaseSha.Substring(0, min 7 info.BaseSha.Length)

    sb.Append(summary).Append($" (base {shortSha} = merge-base of {Text.sanitizeForTerminal info.Since})\n").ToString()

let private severityName (severity: Severity) =
    match severity with
    | Severity.Error -> "error"
    | Severity.Warning -> "warning"
    | Severity.Note -> "note"

/// The JSON report (plan 01 §9). The default encoder escapes control and non-ASCII characters.
let json (info: ReportInfo) (findings: Finding list) : string =
    use stream = new MemoryStream()
    use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))

    writer.WriteStartObject()
    writer.WriteString("tool", "change-guard")
    writer.WriteString("version", info.Version)
    writer.WriteString("base", info.BaseSha)
    writer.WriteString("head", Option.defaultValue "working-tree" info.HeadSha)
    writer.WriteStartArray "findings"

    for f in findings do
        writer.WriteStartObject()
        writer.WriteString("tool", f.Tool)
        writer.WriteString("ruleId", f.RuleId)
        writer.WriteString("severity", severityName f.Severity)
        writer.WriteString("message", f.Message)

        match f.Location with
        | None -> ()
        | Some l ->
            writer.WriteStartObject "location"
            writer.WriteString("path", l.Path)

            // A file-level location has no region.
            if l.StartLine > 0 then
                writer.WriteNumber("startLine", l.StartLine)
                writer.WriteNumber("startColumn", l.StartColumn)
                writer.WriteNumber("endLine", l.EndLine)
                writer.WriteNumber("endColumn", l.EndColumn)

            writer.WriteEndObject()

        writer.WriteString("fingerprint", f.Fingerprint)
        writer.WriteStartObject "properties"

        for KeyValue(name, value) in f.Properties do
            writer.WriteString(name, value)

        writer.WriteEndObject()
        writer.WriteEndObject()

    writer.WriteEndArray()
    writer.WriteStartObject "summary"
    writer.WriteNumber("errors", count Severity.Error findings)
    writer.WriteNumber("warnings", count Severity.Warning findings)
    writer.WriteNumber("notes", count Severity.Note findings)
    writer.WriteEndObject()
    writer.WriteEndObject()
    writer.Flush()
    Encoding.UTF8.GetString(stream.ToArray()) + "\n"
