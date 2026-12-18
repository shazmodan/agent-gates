/// Findings shared by all agent-gates tools.
module AgentGates.Core.Findings

open System
open System.Security.Cryptography
open System.Text

/// Finding severity.
[<RequireQualifiedAccess>]
type Severity =
    | Error
    | Warning
    | Note

/// A source range. Lines and columns are 1-based. `StartLine = 0` means the location names a
/// file only, without a region.
type Location =
    {
        /// Repository-relative path with '/' separators.
        Path: string
        StartLine: int
        StartColumn: int
        EndLine: int
        EndColumn: int
    }

/// A file-level location (no region).
let fileLocation (path: string) : Location =
    {
        Path = path
        StartLine = 0
        StartColumn = 0
        EndLine = 0
        EndColumn = 0
    }

/// One finding.
type Finding =
    {
        Tool: string
        RuleId: string
        Severity: Severity
        Message: string
        Location: Location option
        /// Stable across line shifts.
        Fingerprint: string
        Properties: Map<string, string>
    }

/// First 16 hex characters of SHA-256 over `tool|ruleId|path|enclosingSymbol|normalizedSnippet`,
/// each field length-prefixed so that no two different field tuples can produce the same input.
/// Line numbers are deliberately not part of it.
let fingerprint (tool: string) (ruleId: string) (path: string) (enclosingSymbol: string) (snippet: string) : string =
    let fields =
        [| tool; ruleId; path; enclosingSymbol; Text.normalizeWhitespace snippet |]

    let input =
        fields
        |> Array.map (fun f -> let f = (if isNull f then "" else f) in $"{f.Length}:{f}")
        |> String.concat "|"

    let hash = SHA256.HashData(Encoding.UTF8.GetBytes input)
    Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant()
