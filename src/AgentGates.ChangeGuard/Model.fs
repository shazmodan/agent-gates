/// The data change-guard's rules work on.
module AgentGates.ChangeGuard.Model

open AgentGates.Core
open AgentGates.Core.Findings

/// One construct a rule looks for, found in one version of a file.
type Occurrence =
    {
        RuleId: string
        /// Where the construct is. `EndColumn` is exclusive, as in SARIF.
        Location: Location
        /// Normalized text of the construct. Occurrences with the same rule and snippet are
        /// interchangeable when counting, so formatting and comments are not part of it.
        Snippet: string
        /// For example "MyNs.TokenService.Validate"; empty at the top level.
        EnclosingSymbol: string
        Message: string
    }

/// The result of scanning one version of a file.
type FileScan =
    {
        Occurrences: Occurrence list
        /// Why the file could not be scanned (completely), if so.
        Skipped: string option
        /// The parser was given up on and may still be using a thread.
        TimedOut: bool
    }

/// The scan of a file that does not exist, or that no scanner handles.
let emptyScan: FileScan =
    {
        Occurrences = []
        Skipped = None
        TimedOut = false
    }

/// Scans the text of the file at a repository-relative path.
type Scanner = string -> string -> FileScan

/// A changed file with the scans of both versions.
type ChangedFile =
    {
        Change: Diff.FileChange
        Base: FileScan
        Head: FileScan
    }

/// Everything that changed between the base commit and the head.
type ChangeSet =
    {
        BaseSha: string
        /// None means the working tree.
        HeadSha: string option
        Files: ChangedFile list
    }
