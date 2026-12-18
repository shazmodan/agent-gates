/// SARIF 2.1.0 writing and tolerant reading.
module AgentGates.Core.Sarif

open System
open System.Text.Json
open System.Text.Json.Nodes
open AgentGates.Core.Findings

/// The partial fingerprint key written by agent-gates tools.
[<Literal>]
let FingerprintKey = "agentGates/v1"

/// Metadata for one rule in a run.
type RuleDescriptor =
    {
        Id: string
        ShortDescription: string
        HelpUri: string option
        HelpText: string option
        DefaultLevel: Severity
    }

/// One SARIF run: a tool, its rules and its findings.
type Run =
    {
        ToolName: string
        ToolVersion: string
        InformationUri: string option
        Rules: RuleDescriptor list
        Findings: Finding list
    }

let private level (s: Severity) =
    match s with
    | Severity.Error -> "error"
    | Severity.Warning -> "warning"
    | Severity.Note -> "note"

let private str (s: string) : JsonNode = JsonValue.Create s
let private num (n: int) : JsonNode = JsonValue.Create n

let private obj (props: (string * JsonNode) list) : JsonNode =
    let o = JsonObject()

    for (k, v) in props do
        o[k] <- v

    o

let private arr (items: JsonNode seq) : JsonNode =
    let a = JsonArray()

    for i in items do
        a.Add i

    a

/// A repository-relative path as a relative URI reference: each segment percent-encoded.
let private toUri (path: string) =
    path.Split '/' |> Array.map Uri.EscapeDataString |> String.concat "/"

let private location (l: Location) : JsonNode =
    let artifact = obj [ "uri", str (toUri l.Path); "uriBaseId", str "%SRCROOT%" ]

    let physical =
        if l.StartLine >= 1 then
            let region =
                [
                    yield "startLine", num l.StartLine
                    if l.StartColumn >= 1 then
                        yield "startColumn", num l.StartColumn
                    if l.EndLine >= l.StartLine then
                        yield "endLine", num l.EndLine
                    if l.EndColumn >= 1 then
                        yield "endColumn", num l.EndColumn
                ]

            obj [ "artifactLocation", artifact; "region", obj region ]
        else
            obj [ "artifactLocation", artifact ]

    obj [ "physicalLocation", physical ]

let private result (ruleIndex: Map<string, int>) (f: Finding) : JsonNode =
    obj
        [
            yield "ruleId", str f.RuleId
            match ruleIndex.TryFind f.RuleId with
            | Some i -> yield "ruleIndex", num i
            | None -> ()
            yield "level", str (level f.Severity)
            yield "message", obj [ "text", str f.Message ]
            match f.Location with
            | Some l -> yield "locations", arr [ location l ]
            | None -> ()
            if not (String.IsNullOrEmpty f.Fingerprint) then
                yield "partialFingerprints", obj [ FingerprintKey, str f.Fingerprint ]
            if not f.Properties.IsEmpty then
                yield "properties", obj [ for KeyValue(k, v) in f.Properties -> k, str v ]
        ]

let private rule (r: RuleDescriptor) : JsonNode =
    obj
        [
            yield "id", str r.Id
            yield "shortDescription", obj [ "text", str r.ShortDescription ]
            match r.HelpUri with
            | Some u -> yield "helpUri", str u
            | None -> ()
            match r.HelpText with
            | Some t -> yield "help", obj [ "text", str t ]
            | None -> ()
            yield "defaultConfiguration", obj [ "level", str (level r.DefaultLevel) ]
        ]

let private run (r: Run) : JsonNode =
    let ruleIndex = r.Rules |> List.mapi (fun i x -> x.Id, i) |> Map.ofList

    let driver =
        obj
            [
                yield "name", str r.ToolName
                yield "version", str r.ToolVersion
                match r.InformationUri with
                | Some u -> yield "informationUri", str u
                | None -> ()
                yield "rules", arr (r.Rules |> List.map rule)
            ]

    obj
        [
            "tool", obj [ "driver", driver ]
            "results", arr (r.Findings |> List.map (result ruleIndex))
        ]

/// Serializes runs as a SARIF 2.1.0 log (indented JSON).
let write (runs: Run list) : string =
    let log =
        obj
            [
                "$schema", str "https://json.schemastore.org/sarif-2.1.0.json"
                "version", str "2.1.0"
                "runs", arr (runs |> List.map run)
            ]

    log.ToJsonString(JsonSerializerOptions(WriteIndented = true))

/// A rule as read back from SARIF.
type ReadRule =
    {
        Id: string
        ShortDescription: string option
        HelpText: string option
    }

/// A run as read back from SARIF.
type ReadRun =
    {
        ToolName: string
        ToolVersion: string option
        Rules: ReadRule list
        Findings: Finding list
    }

let private prop (name: string) (node: JsonNode) : JsonNode option =
    match node with
    | :? JsonObject as o ->
        match o.TryGetPropertyValue name with
        | true, v when not (isNull v) -> Some v
        | _ -> None
    | _ -> None

let private path (names: string list) (node: JsonNode) =
    names |> List.fold (fun acc n -> acc |> Option.bind (prop n)) (Some node)

let private asString (node: JsonNode option) =
    match node with
    | Some(:? JsonValue as v) ->
        match v.GetValueKind() with
        | JsonValueKind.String -> Some(v.GetValue<string>())
        | JsonValueKind.Number
        | JsonValueKind.True
        | JsonValueKind.False -> Some(v.ToJsonString())
        | _ -> None
    | _ -> None

let private asInt (node: JsonNode option) =
    match node with
    | Some(:? JsonValue as v) when v.GetValueKind() = JsonValueKind.Number ->
        match v.TryGetValue<int>() with
        | true, i -> Some i
        | _ -> None
    | _ -> None

let private items (node: JsonNode option) : JsonNode list =
    match node with
    | Some(:? JsonArray as a) -> a |> Seq.filter (isNull >> not) |> List.ofSeq
    | _ -> []

let private parseLevel (s: string option) =
    match s with
    | Some "error" -> Some Severity.Error
    | Some "warning" -> Some Severity.Warning
    | Some "note"
    | Some "none" -> Some Severity.Note
    | _ -> None

let private readLocation (result: JsonNode) : Location option =
    items (prop "locations" result)
    |> List.tryHead
    |> Option.bind (path [ "physicalLocation" ])
    |> Option.bind (fun physical ->
        asString (path [ "artifactLocation"; "uri" ] physical)
        |> Option.map (fun uri ->
            let region = prop "region" physical

            let get name =
                region |> Option.bind (fun r -> asInt (prop name r))

            let startLine = get "startLine" |> Option.defaultValue 0

            let uri =
                match Uri.TryCreate(uri, UriKind.Absolute) with
                | true, u when u.IsFile -> u.LocalPath
                | _ -> Uri.UnescapeDataString uri

            {
                Path = uri
                StartLine = startLine
                StartColumn = get "startColumn" |> Option.defaultValue (if startLine > 0 then 1 else 0)
                EndLine = get "endLine" |> Option.defaultValue startLine
                EndColumn = get "endColumn" |> Option.defaultValue 0
            }))

let private readFingerprint (result: JsonNode) =
    let fromObject name =
        match prop name result with
        | Some(:? JsonObject as o) ->
            match o.TryGetPropertyValue FingerprintKey with
            | true, v when not (isNull v) -> asString (Some v)
            | _ -> o |> Seq.tryPick (fun kv -> asString (Option.ofObj kv.Value))
        | _ -> None

    fromObject "partialFingerprints"
    |> Option.orElse (fromObject "fingerprints")
    |> Option.defaultValue ""

let private readRun (runNode: JsonNode) : ReadRun =
    let driver = path [ "tool"; "driver" ] runNode

    let toolName =
        driver
        |> Option.bind (fun d -> asString (prop "name" d))
        |> Option.defaultValue "unknown"

    let ruleNodes =
        driver |> Option.map (fun d -> items (prop "rules" d)) |> Option.defaultValue []

    let rules =
        ruleNodes
        |> List.map (fun r ->
            {
                Id = asString (prop "id" r) |> Option.defaultValue ""
                ShortDescription = asString (path [ "shortDescription"; "text" ] r)
                HelpText =
                    asString (path [ "help"; "text" ] r)
                    |> Option.orElse (asString (path [ "fullDescription"; "text" ] r))
            })

    let ruleDefaultLevel (index: int option) (id: string) =
        let byIndex = index |> Option.bind (fun i -> List.tryItem i ruleNodes)

        let byId = ruleNodes |> List.tryFind (fun r -> asString (prop "id" r) = Some id)

        byIndex
        |> Option.orElse byId
        |> Option.bind (fun r -> parseLevel (asString (path [ "defaultConfiguration"; "level" ] r)))

    let findings =
        items (prop "results" runNode)
        |> List.map (fun r ->
            let index = asInt (prop "ruleIndex" r)

            let ruleId =
                asString (prop "ruleId" r)
                |> Option.orElse (
                    index
                    |> Option.bind (fun i -> List.tryItem i rules)
                    |> Option.map (fun x -> x.Id)
                )
                |> Option.defaultValue "unknown"

            let severity =
                parseLevel (asString (prop "level" r))
                |> Option.orElse (ruleDefaultLevel index ruleId)
                |> Option.defaultValue Severity.Warning

            let message =
                asString (path [ "message"; "text" ] r)
                |> Option.orElse (asString (path [ "message"; "markdown" ] r))
                |> Option.defaultValue ""

            let properties =
                match prop "properties" r with
                | Some(:? JsonObject as o) ->
                    o
                    |> Seq.choose (fun kv -> asString (Option.ofObj kv.Value) |> Option.map (fun v -> kv.Key, v))
                    |> Map.ofSeq
                | _ -> Map.empty

            {
                Tool = toolName
                RuleId = ruleId
                Severity = severity
                Message = message
                Location = readLocation r
                Fingerprint = readFingerprint r
                Properties = properties
            })

    {
        ToolName = toolName
        ToolVersion = driver |> Option.bind (fun d -> asString (prop "version" d))
        Rules = rules
        Findings = findings
    }

/// Largest SARIF text `read` accepts (characters).
[<Literal>]
let MaxSarifLength = 100_000_000

/// Reads a SARIF log tolerantly: missing optional parts get defaults (level → rule default →
/// warning; message → markdown → empty). Fails only when the text is not JSON or has no runs array.
/// Relative URIs are percent-decoded; `file:` URIs become local paths. Paths are NOT checked
/// for containment here: callers map them against the repository root (`Paths.toRepoPath` /
/// `Paths.repoPath`) and must reject what fails.
let read (json: string) : Result<ReadRun list, string> =
    if isNull json || json.Length > MaxSarifLength then
        Error $"could not read SARIF: input missing or larger than {MaxSarifLength} characters"
    else
        try
            let options = JsonNodeOptions(PropertyNameCaseInsensitive = false)

            let doc =
                JsonNode.Parse(json, Nullable options, JsonDocumentOptions(MaxDepth = 128))

            match doc |> Option.ofObj |> Option.bind (prop "runs") with
            | Some(:? JsonArray as runs) -> Ok(runs |> Seq.filter (isNull >> not) |> Seq.map readRun |> List.ofSeq)
            | _ -> Error "could not read SARIF: no 'runs' array"
        with
        | :? JsonException as ex -> Error $"could not read SARIF: {Text.sanitizeForTerminal ex.Message}"
        | :? InvalidOperationException as ex -> Error $"could not read SARIF: {Text.sanitizeForTerminal ex.Message}"
        | :? FormatException as ex -> Error $"could not read SARIF: {Text.sanitizeForTerminal ex.Message}"
        | :? ArgumentException as ex -> Error $"could not read SARIF: {Text.sanitizeForTerminal ex.Message}"
