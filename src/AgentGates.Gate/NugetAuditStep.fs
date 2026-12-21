/// Finds packages with known vulnerabilities.
module AgentGates.Gate.NugetAuditStep

open System
open System.Text.Json
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 50 * 1024 * 1024

/// A package of a project with an advisory.
type Vulnerable =
    {
        /// As `dotnet` names it: a full path.
        Project: string
        Id: string
        Version: string
        /// It comes with another package.
        IsTransitive: bool
        Severity: string
        Url: string
    }

/// What `dotnet list package --vulnerable --format json` says.
type Report =
    {
        Packages: Vulnerable list
        Errors: string list
        Warnings: string list
        /// How many projects it looked at.
        Projects: int
    }

/// Reads the output. Several frameworks of a project can have the same package: it counts once.
let readReport (json: string) : Result<Report, string> =
    let text (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
        | _ -> ""

    let items (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value -> value.EnumerateArray() |> List.ofSeq
        | _ -> []

    try
        use document = JsonDocument.Parse json
        let root = document.RootElement
        let projects = items "projects" root

        let problems isError =
            items "problems" root
            |> List.filter (fun p -> (text "level" p = "warning") <> isError)
            |> List.map (text "text")

        Ok
            {
                Packages =
                    [
                        for project in projects do
                            for framework in items "frameworks" project do
                                for kind, isTransitive in [ "topLevelPackages", false; "transitivePackages", true ] do
                                    for package in items kind framework do
                                        for advisory in items "vulnerabilities" package do
                                            {
                                                Project = text "path" project
                                                Id = text "id" package
                                                Version = text "resolvedVersion" package
                                                IsTransitive = isTransitive
                                                Severity = text "severity" advisory
                                                Url = text "advisoryurl" advisory
                                            }
                    ]
                    |> List.distinct
                Errors = problems true
                Warnings = problems false
                Projects = projects.Length
            }
    with
    | :? JsonException
    | :? InvalidOperationException as ex -> Error $"could not read the output of dotnet list package: {ex.Message}"

let private toFindings (root: string) (report: Report) : Finding list =
    let places = SarifInput.Places root

    let packages =
        report.Packages
        |> List.map (fun package ->
            let severity =
                match package.Severity.ToLowerInvariant() with
                | "low"
                | "moderate" -> Severity.Warning
                // Also one that this version does not know.
                | _ -> Severity.Error

            let how =
                if package.IsTransitive then
                    ", which comes with another package,"
                else
                    ""

            {
                Tool = "gate"
                RuleId = "GATE040"
                Severity = severity
                Message =
                    $"package {package.Id} {package.Version}{how} has a known vulnerability ({package.Severity.ToLowerInvariant()}): {package.Url}"
                Location = places.Find package.Project |> Option.map fileLocation
                // Without the project, so that it can get another name. How many have the package is counted.
                Fingerprint =
                    fingerprint
                        "gate"
                        "GATE040"
                        ""
                        ""
                        $"{package.Id.ToLowerInvariant()} {package.Version} {package.Url}"
                Properties = Map.empty
            })

    let warnings =
        report.Warnings
        |> List.distinct
        |> List.map (fun warning ->
            let finding: Finding =
                {
                    Tool = "gate"
                    RuleId = "GATE041"
                    Severity = Severity.Warning
                    Message = warning
                    Location = None
                    Fingerprint = ""
                    Properties = Map.empty
                }

            { finding with
                Fingerprint = SarifInput.ownFingerprint root finding
            })

    packages @ warnings

/// The program and first arguments.
let installed: string * string list = "dotnet", []

/// Looks for vulnerable packages of the solution. It asks the package sources, so it needs the network. It also runs
/// on the base: only a comparison of both results tells which packages the change brought, whatever way they came.
let run
    (executable: string, firstArgs: string list)
    (root: string)
    (solution: string option)
    (step: Step)
    : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let args =
            firstArgs
            @ [ "list" ]
            @ Option.toList solution
            @ [ "package"; "--vulnerable"; "--include-transitive"; "--format"; "json" ]

        let! outcome =
            Process.run
                { Process.spec executable args root with
                    Timeout = step.Timeout
                    MaxOutputBytes = maxOutput
                }

        match outcome with
        | Error e -> return failed (Process.describe e) []
        | Ok result ->
            match readReport result.StdOut with
            | Ok report when not report.Errors.IsEmpty ->
                return
                    failed
                        "dotnet list package could not look at every project"
                        (report.Errors |> List.truncate 20 |> List.map (redact >> Text.shorten 300))
            | _ when result.ExitCode <> 0 ->
                return failed $"dotnet list package ended with exit code {result.ExitCode}" (lastLines redact result)
            | Ok report when report.Projects = 0 -> return failed "dotnet list package found no project" []
            | Ok report ->
                return
                    { failed "" [] with
                        Outcome = Finished
                        Findings = toFindings root report
                        Rules = [ Hints.rule "GATE040"; Hints.rule "GATE041" ]
                        Duration = result.Duration
                    }
                    |> redactResult redact
            | Error reason -> return failed reason (lastLines redact result)
    }
