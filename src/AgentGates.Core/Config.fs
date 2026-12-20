/// Strict reading of JSON configuration files: whatever is not known is an error, so that a misspelled
/// setting is not silently without effect.
module AgentGates.Core.Config

open System
open System.Collections.Generic
open System.Text.Json

/// Longest text of a configuration file, in characters.
let maxLength = 1_000_000

/// Most errors that are kept.
let private maxErrors = 20

/// Longest error, in characters: it can contain text of the document.
let private maxErrorLength = 300

/// Most items in an array, and most properties in an object. Every item can cost work for every finding.
let maxItems = 1_000

/// Collects what is wrong in a document. Every function gives a usable value after an error, so that all
/// errors are found at once; the caller must not use the result when there are any.
type Reader() =
    let errors = List<string>()

    /// What is wrong, with the place of it.
    member _.Errors: string list = List.ofSeq errors

    /// Adds an error about the value at a place such as `allow[0].path`; "" is the whole document.
    member _.Fail (place: string) (message: string) : unit =
        if errors.Count < maxErrors then
            let error = if place = "" then message else $"{place}: {message}"

            errors.Add(
                if error.Length <= maxErrorLength then
                    error
                else
                    error.Substring(0, maxErrorLength) + "…"
            )

    /// The properties of an object, of which only these are allowed, each at most once.
    member this.Object (place: string) (allowed: string list) (element: JsonElement) : Map<string, JsonElement> =
        this.Entries place element
        |> List.filter (fun (name, _) ->
            let isAllowed = List.contains name allowed

            if not isAllowed then
                let known = String.Join(", ", allowed)
                this.Fail place $"unknown property '{name}' (known: {known})"

            isAllowed)
        |> Map.ofList

    /// The properties of an object whose names are data, each at most once.
    member this.Entries (place: string) (element: JsonElement) : (string * JsonElement) list =
        if element.ValueKind <> JsonValueKind.Object then
            this.Fail place "must be an object"
            []
        elif element.EnumerateObject() |> Seq.length > maxItems then
            this.Fail place $"has more than {maxItems} properties"
            []
        else
            let names = HashSet<string>()

            [
                for property in element.EnumerateObject() do
                    if names.Add property.Name then
                        property.Name, property.Value
                    else
                        this.Fail place $"property '{property.Name}' is there twice"
            ]

    /// The items of an array, with their places.
    member this.Items (place: string) (element: JsonElement) : (string * JsonElement) list =
        if element.ValueKind <> JsonValueKind.Array then
            this.Fail place "must be an array"
            []
        elif element.GetArrayLength() > maxItems then
            this.Fail place $"has more than {maxItems} items"
            []
        else
            element.EnumerateArray()
            |> Seq.mapi (fun i item -> $"{place}[{i}]", item)
            |> List.ofSeq

    /// A text that is not blank.
    member this.Text (place: string) (element: JsonElement) : string =
        if element.ValueKind <> JsonValueKind.String then
            this.Fail place "must be a string"
            ""
        else
            let text = element.GetString()

            if String.IsNullOrWhiteSpace text then
                this.Fail place "must not be empty"

            text

    /// A whole number that is not negative.
    member this.Count (place: string) (element: JsonElement) : int =
        match element.ValueKind with
        | JsonValueKind.Number ->
            match element.TryGetInt32() with
            | true, value when value >= 0 -> value
            | _ ->
                this.Fail place "must be a whole number, 0 or more"
                0
        | _ ->
            this.Fail place "must be a number"
            0

    /// A glob for paths in the repository.
    member this.Glob (place: string) (element: JsonElement) : string =
        let glob = this.Text place element

        if glob <> "" then
            match Globs.validate glob with
            | Ok() -> ()
            | Error reason -> this.Fail place $"'{glob}' {reason}"

        glob

/// Reads a document. All errors are in one message, which can contain text of the document: sanitize it
/// before showing it.
let read (text: string) (readRoot: Reader -> JsonElement -> 'a) : Result<'a, string> =
    if text.Length > maxLength then
        Error $"is longer than {maxLength} characters"
    else
        try
            use document = JsonDocument.Parse text
            let reader = Reader()
            let value = readRoot reader document.RootElement

            match reader.Errors with
            | [] -> Ok value
            | errors -> Error(String.Join("; ", errors))
        with
        | :? JsonException as ex -> Error $"is not valid JSON: {ex.Message}"
        // An escape such as \ud800 alone is JSON, but not text.
        | :? InvalidOperationException -> Error "has text that is not valid Unicode"
