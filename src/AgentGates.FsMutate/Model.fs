/// What fsmutate works with.
module AgentGates.FsMutate.Model

/// A part of a source file. Lines are counted from 1 and columns from 0, as the compiler does.
type Span =
    {
        Line: int
        Column: int
        EndLine: int
        EndColumn: int
    }

/// What is known about a mutant.
type Status =
    /// Not looked at yet.
    | Pending
    | Killed
    | Survived
    | Timeout
    /// No test reaches it.
    | NoCoverage
    | CompileError
    /// It cannot be made, with the reason.
    | Ignored of reason: string

/// A small change of the code.
type Mutant =
    {
        /// The number that switches it on, from 0.
        Id: int
        /// From the top of the repository, with '/'.
        File: string
        /// The expression that is replaced.
        Span: Span
        /// The id of the mutator, such as `compare`.
        Mutator: string
        /// The names around it, such as `Calc.Rules.isAdult`. Empty for one that is ignored.
        Symbol: string
        Original: string
        Replacement: string
        Status: Status
    }

/// The number of the first character of each line, the way the compiler counts lines.
let lineStarts (text: string) : int array =
    [|
        0

        for i in 0 .. text.Length - 1 do
            if
                text[i] = '\n'
                || (text[i] = '\r' && not (i + 1 < text.Length && text[i + 1] = '\n'))
            then
                i + 1
    |]

/// The text of a part of a file.
let textOf (text: string) (starts: int array) (span: Span) : string =
    let from = starts[span.Line - 1] + span.Column
    text.Substring(from, starts[span.EndLine - 1] + span.EndColumn - from)
