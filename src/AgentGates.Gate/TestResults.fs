/// Reads the results of tests from TRX files. Pure.
module AgentGates.Gate.TestResults

open System
open System.Xml.Linq
open AgentGates.Core

/// A test that did not pass.
type Failure =
    {
        Name: string
        Message: string
        /// Files and lines of the stack trace, the nearest first.
        Frames: (string * int) list
    }

/// What a TRX file says.
type TestRun =
    {
        /// How many tests ran.
        Executed: int
        Failures: Failure list
    }

/// Most places of a stack trace that are kept.
let private maxFrames = 100

/// Outcomes that are no failure. Any other one, also none at all, is a failure.
let private harmless =
    set
        [
            "Passed"
            "PassedButRunAborted"
            "Completed"
            "Warning"
            "Inconclusive"
            "NotExecuted"
            "Pending"
        ]

let private notRun = set [ "NotExecuted"; "Pending" ]

/// Rows of data and ordered tests are results in a result.
let private isResult (name: string) =
    name = "UnitTestResult" || name = "TestResultAggregation"

/// The text of the first element with a name. Only what is in it directly: `Value` calls itself for each level.
let private textOf (name: string) (element: XElement) =
    element.Descendants()
    |> Seq.tryFind (fun e -> e.Name.LocalName = name)
    |> Option.map (fun e ->
        e.Nodes()
        |> Seq.choose (tryUnbox<XText> >> Option.map _.Value)
        |> String.concat "")
    |> Option.defaultValue ""

let private isFrame (line: string) =
    line.TrimStart().StartsWith("at ", StringComparison.Ordinal)
    && line.Contains '('

/// The place in a line such as `at A.B() in /src/A.cs:line 3`.
let private frameOf (line: string) : (string * int) option =
    let line = line.TrimEnd()
    let start = line.IndexOf(") in ", StringComparison.Ordinal)
    let ending = line.LastIndexOf(":line ", StringComparison.Ordinal)

    if isFrame line && start >= 0 && ending > start + 5 then
        match Int32.TryParse(line.Substring(ending + 6)) with
        | true, number when number > 0 -> Some(line.Substring(start + 5, ending - start - 5), number)
        | _ -> None
    else
        None

let private failureOf (element: XElement) : Failure =
    let name = element.Attribute(XName.Get "testName")
    let message = textOf "Message" element |> Text.splitLines
    let trace = textOf "StackTrace" element |> Text.splitLines

    {
        Name =
            if isNull name then
                "(a test without a name)"
            else
                name.Value
        // Some libraries have the stack trace in the message.
        Message =
            message
            |> List.takeWhile (isFrame >> not)
            |> List.map _.Trim()
            |> List.filter ((<>) "")
            |> String.concat " "
        Frames = trace @ message |> Seq.choose frameOf |> Seq.truncate maxFrames |> List.ofSeq
    }

/// Reads the text of a TRX file.
let parse (text: string) : Result<TestRun, string> =
    let failures = ResizeArray<Failure>()
    let mutable executed = 0
    let mutable isTrx = false

    let add (element: XElement) =
        let outcome = element.Attribute(XName.Get "outcome")
        let outcome = if isNull outcome then "" else outcome.Value

        if not (notRun.Contains outcome) then
            executed <- executed + 1

        if not (harmless.Contains outcome) then
            failures.Add(failureOf element)

    XmlInput.read text (fun reader ->
        if reader.LocalName = "TestRun" then
            isTrx <- true

        if isResult reader.LocalName then
            let element = XNode.ReadFrom reader :?> XElement

            let inner =
                element.Descendants()
                |> Seq.filter (fun e -> isResult e.Name.LocalName)
                |> List.ofSeq

            // The outer one says again what those in it say, unless only it has a failure.
            let before = failures.Count
            inner |> List.iter add

            if inner.IsEmpty || failures.Count = before then
                add element

            true
        else
            false)
    |> Result.bind (fun () ->
        if isTrx then
            Ok
                {
                    Executed = executed
                    Failures = List.ofSeq failures
                }
        else
            Error "it has no test run")
