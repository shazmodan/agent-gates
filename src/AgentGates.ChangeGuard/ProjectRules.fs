/// The rules about project files: CG003, CG005 and CG040–CG042. Compares what the files say, so that
/// layout, order and the form (attribute or element) do not matter. Pure.
module AgentGates.ChangeGuard.ProjectRules

open System
open System.Collections.Generic
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.MsBuildScan
open AgentGates.ChangeGuard.TestRules

/// Longest list of codes or packages in a message.
let private maxListed = 20

let private listed (names: string list) =
    let shown =
        names
        |> List.truncate maxListed
        |> List.map (Scanning.truncate Scanning.maxExcerpt)
        |> String.concat ", "

    if names.Length > maxListed then
        $"{shown} and {names.Length - maxListed} more"
    else
        shown

let private oldPath (change: Diff.FileChange) =
    match change.Status with
    | Diff.Renamed old -> old
    | _ -> change.Path

/// Whether what a file says also holds for the projects that another one applies to: MSBuild finds it by
/// its directory, and it lies above. Other files only apply to the projects that import them.
let private covers (shared: string) (path: string) =
    TestRunners.isFoundByDirectory shared
    && path.StartsWith(directoryOf shared, StringComparison.Ordinal)

/// The contents of the project files that are known in one version, by path.
let private reader (files: (string * FileContents) list) : string -> FileContents option =
    let known = Dictionary<string, FileContents> StringComparer.OrdinalIgnoreCase

    for path, contents in files do
        known[path] <- contents

    fun path ->
        match known.TryGetValue path with
        | true, contents -> Some contents
        | _ -> None

let private inBase (files: ChangedFile list) (surrounding: (string * ProjectScan) list) =
    (surrounding |> List.map (fun (path, scan) -> path, MsBuild scan))
    @ (files
       |> List.filter (fun f -> f.Change.Status <> Diff.Added)
       |> List.map (fun f -> oldPath f.Change, f.Base.Contents))
    |> reader

let private inHead (files: ChangedFile list) (surrounding: (string * ProjectScan) list) =
    (surrounding |> List.map (fun (path, scan) -> path, MsBuild scan))
    @ (files
       |> List.filter (fun f -> f.Change.Status <> Diff.Deleted)
       |> List.map (fun f -> f.Change.Path, f.Head.Contents))
    |> reader

/// Whether a file says that it imports another one, in a way that can be followed.
let private importsFile (file: ChangedFile) (path: string) =
    match file.Head.Contents with
    | MsBuild scan ->
        scan.Imports
        |> List.exists (fun i ->
            let spec =
                i.Project.Replace("$(MSBuildThisFileDirectory)", "", StringComparison.OrdinalIgnoreCase)

            resolve (directoryOf file.Change.Path) (unescape spec) = Some path)
    | _ -> false

// ---- What is compared ----

/// One thing that a project file says, such as one code in `NoWarn`.
type private Token =
    {
        Rule: string
        /// Tokens with the same key mean the same.
        Key: string
        /// For the message.
        Shown: string
        Title: string
        Severity: Severity option
        Condition: string
        Location: Location
        Order: int
    }

/// One version of a changed project file.
type private Side =
    {
        Path: string
        /// Things that should not be added.
        Bad: Token list
        /// Things that should not be removed.
        Good: Token list
        /// Settings with levels: property, level, and the value for the message.
        Levels: (Token * int) list
    }

/// Properties with codes that switch warnings off.
let private suppressions =
    set
        [
            "nowarn"
            "disabledwarnings"
            "warningsnotaserrors"
            "msbuildwarningsasmessages"
            "msbuildwarningsnotaserrors"
        ]

/// Properties with codes that make the compiler stricter.
let private protections =
    set [ "warnon"; "warningsaserrors"; "msbuildwarningsaserrors" ]

/// Properties that should be true, and whether they only are when they are set.
let private switches =
    dict
        [
            "treatwarningsaserrors", true
            "msbuildtreatwarningsaserrors", true
            "enforcecodestyleinbuild", true
            "codeanalysistreatwarningsaserrors", false
            "enablenetanalyzers", false
            "runanalyzers", false
            "runanalyzersduringbuild", false
            "importdirectorybuildprops", false
            "importdirectorybuildtargets", false
        ]

/// The same warning can be written `CS8602`, `8602` or `cs8602`.
let private codeKey (code: string) =
    let code = code.ToUpperInvariant()

    let digits =
        if code.StartsWith "CS" || code.StartsWith "FS" then
            code.Substring 2
        else
            code

    if digits <> "" && digits |> Seq.forall Char.IsAsciiDigit then
        digits.TrimStart '0'
    else
        code

/// How strict an analysis mode is, also as the second part of `AnalysisLevel`.
let private modeLevel (mode: string) =
    match mode with
    | "none"
    | "alldisabledbydefault" -> Some 0
    | "default" -> Some 1
    | "minimum" -> Some 2
    | "recommended" -> Some 3
    | "all"
    | "allenabledbydefault" -> Some 4
    | _ -> None

/// How strict the value of a property with levels is; 0 is off. None when it is not known.
let private levelOf (name: string) (value: string) : int option =
    match name with
    | "warninglevel" ->
        match Int32.TryParse value with
        | true, level -> Some(max 0 level)
        | _ -> None
    | "analysislevel" ->
        let version, mode =
            match value.IndexOf '-' with
            | -1 -> value, "default"
            | i -> value.Substring(0, i), value.Substring(i + 1)

        let version =
            match version with
            | "none" -> Some 0
            | "preview" -> Some 2_001
            | "latest" -> Some 2_000
            | _ ->
                match Int32.TryParse(version.Split('.')[0]) with
                | true, major when major > 0 -> Some(min major 1_999)
                | _ -> None

        match version, modeLevel mode with
        | Some 0, _
        | _, Some 0 -> Some 0
        | Some version, Some mode -> Some(mode * 10_000 + version)
        | _ -> None
    | name when name.StartsWith("analysismode", StringComparison.Ordinal) -> modeLevel value
    | _ -> None

/// The level from which a property is stricter than without it.
let private strictFrom (name: string) =
    match name with
    | "warninglevel" -> Int32.MaxValue
    | "analysislevel" -> 20_000
    | _ -> 2

let private hasLevels (name: string) =
    name = "warninglevel"
    || name.StartsWith("analysislevel", StringComparison.Ordinal)
    || name.StartsWith("analysismode", StringComparison.Ordinal)

let private tokensOf (p: MsBuildProperty) : Choice<Token, Token, Token * int> list =
    let value = (unescape p.Value).Trim()
    let lower = value.ToLowerInvariant()
    let isOwn (text: string) = text = $"$({p.Name})"

    let token title key shown =
        {
            Rule = "CG003"
            Key = key
            Shown = shown
            Title = title
            Severity = None
            Condition = p.Condition
            Location = p.Location
            Order = p.Order
        }

    let shown = $"{p.Name} = {value}"
    let weakens = token "weaker analysis" (p.Name + " off") shown

    let unknown =
        { token "analysis depends on another property" $"{p.Name} {lower}" shown with
            Severity = Some Severity.Warning
        }

    if suppressions.Contains p.Name then
        [
            for code in splitCodes value do
                if not (isOwn (code.ToLowerInvariant())) then
                    Choice1Of3(token $"new suppression in {p.Name}" $"{p.Name} {codeKey code}" code)
        ]
    elif protections.Contains p.Name then
        [
            for code in splitCodes value ->
                Choice2Of3(token $"fewer warnings in {p.Name}" $"{p.Name} {codeKey code}" code)
        ]
    elif p.Name = "otherflags" then
        [
            for flag in value.Split([| ' '; '\t'; '\r'; '\n'; '"' |], StringSplitOptions.RemoveEmptyEntries) do
                let flag = flag.TrimStart('-', '/')

                let codes (option: string) property =
                    [
                        if flag.StartsWith(option, StringComparison.OrdinalIgnoreCase) then
                            for code in splitCodes (flag.Substring option.Length) ->
                                Choice1Of3(token "new suppression in OtherFlags" $"{property} {codeKey code}" code)
                    ]

                yield! codes "nowarn:" "nowarn"
                yield! codes "warnaserror-:" "warningsnotaserrors"

                if flag.Equals("warnaserror-", StringComparison.OrdinalIgnoreCase) then
                    Choice1Of3(token "weaker analysis" "treatwarningsaserrors off" "OtherFlags --warnaserror-")
                elif flag.Equals("warn:0", StringComparison.OrdinalIgnoreCase) then
                    Choice1Of3(token "weaker analysis" "warninglevel off" "OtherFlags --warn:0")
        ]
    elif p.Name = "nullable" || switches.ContainsKey p.Name then
        let good = if p.Name = "nullable" then "enable" else "true"

        if lower = good then
            [
                if p.Name = "nullable" || switches[p.Name] then
                    Choice2Of3(token "weaker analysis" (p.Name + " on") shown)
            ]
        elif isOwn lower then
            []
        elif lower.Contains "$(" then
            [ Choice1Of3 unknown ]
        else
            [ Choice1Of3 weakens ]
    elif hasLevels p.Name then
        match levelOf p.Name lower with
        | Some 0 -> [ Choice1Of3 weakens ]
        | Some level -> [ Choice3Of3(token "lower analysis level" p.Name value, level) ]
        | None when isOwn lower -> []
        | None when lower.Contains "$(" -> [ Choice1Of3 unknown ]
        | None -> []
    elif p.Name = "codeanalysisruleset" && value <> "" then
        [
            Choice1Of3
                { token "rule set is not checked" $"{p.Name} {lower}" value with
                    Severity = Some Severity.Warning
                }
        ]
    else
        []

/// An import or item that gives the compiler settings from a file that no rule reads.
let private uncheckedFiles (scan: ProjectScan) : Token list =
    let token title location order (path: string) =
        {
            Rule = "CG003"
            Key = $"file {path.Trim().ToLowerInvariant()}"
            Shown = path
            Title = title
            Severity = Some Severity.Warning
            Condition = ""
            Location = location
            Order = order
        }

    [
        for i in scan.Imports do
            let path = i.Project.Trim()

            // The usual way to import the file of the same name above.
            let isAbove =
                path.Contains("GetPathOfFileAbove", StringComparison.OrdinalIgnoreCase)
                && (path.Contains(".props", StringComparison.OrdinalIgnoreCase)
                    || path.Contains(".targets", StringComparison.OrdinalIgnoreCase))

            if path <> "" && not (isMsBuild path || isAbove) then
                token "imports a file that is not checked" i.Location i.Order path

        for i in scan.Items do
            if i.Kind = "globalanalyzerconfigfiles" || i.Kind = "editorconfigfiles" then
                for path in splitList i.Include do
                    if not (EditorConfigScan.isConfig (path.Replace('\\', '/'))) then
                        token "analyzer configuration that is not checked" i.Location i.Order path
    ]

/// CG005, and `NoWarn` for all items of a kind.
let private itemSuppressions (scan: ProjectScan) : Token list =
    [
        for i in scan.Items do
            if i.NoWarn <> "" then
                let spec = unescape (if i.Include <> "" then i.Include else i.Update)

                for code in splitCodes i.NoWarn do
                    if not (code.Contains("%(", StringComparison.Ordinal)) then
                        {
                            Rule = if i.IsDefinition then "CG003" else "CG005"
                            Key = $"{i.Kind} {spec.ToLowerInvariant()} {codeKey code}"
                            Shown = code
                            Title =
                                if i.IsDefinition then
                                    $"new suppression for every {i.Kind}"
                                else
                                    $"new NoWarn on {Scanning.truncate Scanning.maxExcerpt spec}"
                            Severity = None
                            Condition = i.Condition
                            Location = i.Location
                            Order = i.Order
                        }
    ]

let private sideOf (path: string) (contents: FileContents) : Side =
    match contents with
    | MsBuild scan ->
        let tokens = scan.Properties |> List.collect tokensOf

        {
            Path = path
            Bad =
                (tokens
                 |> List.choose (function
                     | Choice1Of3 t -> Some t
                     | _ -> None))
                @ uncheckedFiles scan
                @ itemSuppressions scan
            Good =
                tokens
                |> List.choose (function
                    | Choice2Of3 t -> Some t
                    | _ -> None)
            Levels =
                tokens
                |> List.choose (function
                    | Choice3Of3 t -> Some t
                    | _ -> None)
        }
    | _ ->
        {
            Path = path
            Bad = []
            Good = []
            Levels = []
        }

// ---- CG003 and CG005 ----

let private byKey (tokens: Token list) =
    tokens |> List.groupBy (fun t -> t.Key) |> dict

let private withKey (tokens: IDictionary<string, Token list>) key =
    match tokens.TryGetValue key with
    | true, found -> found
    | _ -> []

/// One finding for the tokens of one element.
let private findingsFor (tokens: Token list) : TestFinding list =
    tokens
    |> List.groupBy (fun t -> struct (t.Rule, t.Location.Path, t.Order, t.Title, t.Severity))
    |> List.map (fun (struct (rule, _, _, title, severity), group) ->
        let names = group |> List.map (fun t -> t.Shown) |> List.distinct

        {
            RuleId = rule
            Severity = severity
            Location = group.Head.Location
            Symbol = Scanning.boundSymbol (group |> List.map (fun t -> t.Key) |> List.distinct |> String.concat " ")
            Message = $"{title}: {listed names}"
        })

/// What changed files add or remove. `surrounding` are unchanged files that apply to them.
let private analysis
    (readHead: string -> FileContents option)
    (sides: (ChangedFile * Side * Side) list)
    (surrounding: Side list)
    : TestFinding list =
    // What files no longer say, for telling moves.
    let lost =
        [
            for _, before, after in sides do
                let now = byKey after.Bad

                for KeyValue(key, tokens) in byKey before.Bad do
                    if (withKey now key).IsEmpty then
                        key, (before.Path, tokens |> List.exists (fun t -> t.Condition = ""))
        ]
        |> List.groupBy fst
        |> List.map (fun (key, found) -> key, List(Seq.map snd found))
        |> dict

    /// Whether something was only moved into a new file that the old ones import, and nobody else. Who else
    /// imports a file that was there before is not known.
    let wasSplit path (token: Token) (from: List<string * bool>) =
        let importers =
            sides
            |> List.map (fun (file, _, _) -> file)
            |> List.filter (fun file -> importsFile file path)

        sides
        |> List.exists (fun (file, _, _) -> file.Change.Path = path && file.Change.Status = Diff.Added)
        && not importers.IsEmpty
        && importers
           |> List.forall (fun file ->
               from.Exists(fun (old, always) -> old = oldPath file.Change && (always || token.Condition <> "")))

    /// Whether something was only moved: from a file that applied here as well, or between projects.
    let wasMoved path (token: Token) =
        match lost.TryGetValue token.Key with
        | true, from ->
            let isAsWide isUnconditional =
                isUnconditional || token.Condition <> ""

            if
                from.Exists(fun (old, always) -> covers old path && isAsWide always)
                || wasSplit path token from
            then
                true
            else
                match from.FindIndex(fun (old, always) -> isLeaf old && isLeaf path && isAsWide always) with
                | -1 -> false
                | i ->
                    from.RemoveAt i
                    true
        | _ -> false

    /// The files that can apply to others, with what they always say.
    let shared =
        surrounding @ (sides |> List.map (fun (_, _, after) -> after))
        |> List.filter (fun side -> not (isLeaf side.Path))
        |> List.map (fun side ->
            let always =
                side.Good |> Seq.filter (fun t -> t.Condition = "") |> Seq.map (fun t -> t.Key)

            side, HashSet always)

    let added =
        [
            for _, before, after in sides do
                let old = byKey before.Bad

                for KeyValue(key, tokens) in byKey after.Bad do
                    let earlier = withKey old key

                    let conditions (tokens: Token list) =
                        tokens |> List.map (fun t -> t.Condition) |> set

                    let was, is = conditions earlier, conditions tokens

                    if was.IsEmpty then
                        let first =
                            tokens
                            |> List.tryFind (fun t -> t.Condition = "")
                            |> Option.defaultValue tokens.Head

                        if not (wasMoved after.Path first) then
                            first
                    elif not (was.Contains "") then
                        match tokens |> List.tryFind (fun t -> not (was.Contains t.Condition)) with
                        | Some _ when is.Contains "" ->
                            let t = tokens |> List.find (fun t -> t.Condition = "")

                            { t with
                                Title = t.Title + ", before only under a condition"
                            }
                        | Some t when is.Count > was.Count -> t
                        | Some t ->
                            { t with
                                Title = t.Title + ", under another condition"
                                Severity = Some Severity.Warning
                            }
                        | None -> ()
        ]

    let removed =
        [
            for file, before, after in sides do
                let now = byKey after.Good

                let isReplaced (key: string) =
                    // Reported as an added one already, or stricter now.
                    (key.EndsWith(" on", StringComparison.Ordinal)
                     && after.Bad
                        |> List.exists (fun t ->
                            t.Key.StartsWith(key.Substring(0, key.Length - 2), StringComparison.Ordinal)))
                    || (key.StartsWith("warningsaserrors ", StringComparison.Ordinal)
                        && not (withKey now "treatwarningsaserrors on").IsEmpty)

                let applying =
                    let governing =
                        [ "Directory.Build.props"; "Directory.Build.targets" ]
                        |> List.collect (fun name -> Compilation.governing readHead name (directoryOf after.Path))

                    shared
                    |> List.filter (fun (other, _) -> other.Path <> after.Path && List.contains other.Path governing)

                let isElsewhere key =
                    applying |> List.exists (fun (_, always) -> always.Contains key)

                // A deleted project has nothing to be strict about.
                if not (file.Change.Status = Diff.Deleted && isLeaf before.Path) then
                    for KeyValue(key, tokens) in byKey before.Good do
                        let first = tokens.Head
                        let current = withKey now key

                        let conditions (tokens: Token list) =
                            tokens |> List.map (fun t -> t.Condition) |> set

                        let was, is = conditions tokens, conditions current

                        if isReplaced key || isElsewhere key then
                            ()
                        elif is.IsEmpty then
                            { first with
                                Title = first.Title + ", no longer set"
                                Location = fileLocation after.Path
                                Order = 0
                            }
                        elif was.Contains "" && not (is.Contains "") then
                            { current.Head with
                                Title = first.Title + ", now only under a condition"
                            }
                        elif not (is.Contains "") && not (Set.isSubset was is) then
                            { current.Head with
                                Title = first.Title + ", under another condition"
                                Severity = Some Severity.Warning
                            }
        ]

    let lowered =
        [
            for file, before, after in sides do
                let isBad =
                    after.Bad
                    |> Seq.map (fun t -> t.Key.Substring(0, max 0 (t.Key.IndexOf ' ')))
                    |> HashSet

                let current = after.Levels |> List.groupBy (fun (t, _) -> t.Key) |> dict

                for name, was in before.Levels |> List.groupBy (fun (t, _) -> t.Key) do
                    let was = was |> List.map (fun (t, level) -> level, t)

                    let is =
                        match current.TryGetValue name with
                        | true, found -> found |> List.map (fun (t, level) -> level, t)
                        | _ -> []

                    let levelsBefore, levelsAfter = HashSet(Seq.map fst was), HashSet(Seq.map fst is)
                    let left = was |> List.filter (fun (level, _) -> not (levelsAfter.Contains level))
                    let came = is |> List.filter (fun (level, _) -> not (levelsBefore.Contains level))

                    if not left.IsEmpty && not (isBad.Contains name) then
                        let highest, old = List.maxBy fst left

                        match came with
                        | [] ->
                            let isElsewhere =
                                shared
                                |> List.exists (fun (other, _) ->
                                    other.Path <> after.Path
                                    && covers other.Path after.Path
                                    && other.Levels |> List.exists (fun (t, level) -> t.Key = name && level >= highest))

                            if
                                is.IsEmpty
                                && highest >= strictFrom name
                                && not isElsewhere
                                && not (file.Change.Status = Diff.Deleted && isLeaf before.Path)
                            then
                                { old with
                                    Key = $"{name} gone"
                                    Title = old.Title
                                    Shown = $"{name} = {old.Shown} no longer set"
                                    Location = fileLocation after.Path
                                    Order = 0
                                }
                        | _ ->
                            let lowest, now = List.minBy fst came

                            if lowest < highest then
                                { now with
                                    Key = $"{name} lower"
                                    Shown = $"{name} {old.Shown} -> {now.Shown}"
                                }
        ]

    findingsFor (added @ removed @ lowered)

/// A `Directory.Build.props` that keeps the one above it from being used: MSBuild only imports the
/// nearest one, and those that it imports.
let private cutOff (files: ChangedFile list) (surrounding: (string * ProjectScan) list) : TestFinding list =
    let before, after = inBase files surrounding, inHead files surrounding

    [
        for file in files do
            let path = file.Change.Path

            if TestRunners.isFoundByDirectory path && file.Head.Contents <> NoContents then
                let name = path.Substring((directoryOf path).Length)

                let governing read =
                    Compilation.governing read name (directoryOf path)

                // Those that are gone are reported by what they said.
                let lost =
                    governing before
                    |> List.except (governing after)
                    |> List.filter (fun other -> other <> path && (after other).IsSome)

                if not lost.IsEmpty then
                    {
                        RuleId = "CG003"
                        Severity = Some Severity.Warning
                        Location = fileLocation path
                        Symbol = "cut off"
                        Message = $"keeps the settings of {List.maxBy String.length lost} from applying here"
                    }
    ]

// ---- CG040 and CG041 ----

type private Package =
    {
        Id: string
        /// Whether it only sets the version (`PackageVersion`, or `Update`).
        IsVersion: bool
        IsUpdate: bool
        Version: string
        Condition: string
        Location: Location
        Order: int
    }

let private packagesOf (contents: FileContents) : Package list =
    match contents with
    | MsBuild scan ->
        [
            for i in scan.Items do
                match i.Kind with
                | "packagereference"
                | "globalpackagereference"
                | "packageversion"
                | "packagedownload" when not i.IsDefinition ->
                    for ids, isUpdate in [ i.Include, false; i.Update, true ] do
                        for id in splitList ids do
                            {
                                Id = (unescape id).Trim()
                                IsVersion = isUpdate || i.Kind = "packageversion"
                                IsUpdate = isUpdate
                                Version = (unescape i.Version).Trim()
                                Condition = i.Condition
                                Location = i.Location
                                Order = i.Order
                            }
                | _ -> ()

            for i in scan.Imports do
                // An SDK from a package runs code during the build. Those of .NET come with the SDK.
                if
                    i.Sdk <> ""
                    && (i.SdkVersion <> ""
                        || not (i.Sdk.StartsWith("Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase)))
                then
                    {
                        Id = i.Sdk
                        IsVersion = false
                        IsUpdate = false
                        Version = i.SdkVersion
                        Condition = ""
                        Location = i.Location
                        Order = i.Order
                    }
        ]
    | _ -> []

let private idOf (p: Package) = p.Id.ToLowerInvariant()

/// A version as parts that can be compared: numbers without leading zeros, then the prerelease part.
/// For a range, its lower end. None for anything else, such as a property.
let private parseVersion (text: string) : (string list * string list) option =
    let text = text.Trim().TrimStart('[', '(')

    let text =
        match text.IndexOfAny [| ','; ']'; ')'; '+' |] with
        | -1 -> text
        | i -> text.Substring(0, i)

    let text = text.Trim().ToLowerInvariant()

    let numbers, prerelease =
        match text.IndexOf '-' with
        | -1 -> text, []
        | i -> text.Substring(0, i), List.ofArray (text.Substring(i + 1).Split '.')

    let parts = List.ofArray (numbers.Split '.')

    let isNumber (part: string) =
        part <> "" && part |> Seq.forall Char.IsAsciiDigit

    if
        text.Length <= 200
        && parts |> List.forall (fun part -> part = "*" || isNumber part)
        && parts.Length <= 4
    then
        Some(parts |> List.map (fun part -> if part = "*" then "*" else part.TrimStart '0'), prerelease)
    else
        None

/// Compares numbers of any length without leading zeros; `*` is the highest.
let private compareNumbers (a: string) (b: string) =
    match a, b with
    | "*", "*" -> 0
    | "*", _ -> 1
    | _, "*" -> -1
    | _ when a.Length <> b.Length -> Operators.compare a.Length b.Length
    | _ -> String.CompareOrdinal(a, b)

let private compareVersions (a: string list * string list) (b: string list * string list) : int =
    let rec compareParts missing compareOne a b =
        match a, b with
        | [], [] -> 0
        | x :: xs, [] ->
            match missing x with
            | 0 -> compareParts missing compareOne xs []
            | order -> order
        | [], _ -> -(compareParts missing compareOne b a)
        | x :: xs, y :: ys ->
            match compareOne x y with
            | 0 -> compareParts missing compareOne xs ys
            | order -> order

    let isNumber (part: string) =
        part <> "" && part |> Seq.forall Char.IsAsciiDigit

    let comparePre (x: string) (y: string) =
        match isNumber x, isNumber y with
        | true, true -> compareNumbers (x.TrimStart '0') (y.TrimStart '0')
        | true, false -> -1
        | false, true -> 1
        | _ -> String.CompareOrdinal(x, y)

    match compareParts (fun x -> compareNumbers x "") compareNumbers (fst a) (fst b) with
    | 0 ->
        match snd a, snd b with
        | [], [] -> 0
        // A release comes after its prereleases.
        | [], _ -> 1
        | _, [] -> -1
        | x, y -> compareParts (fun _ -> 1) comparePre x y
    | order -> order

/// Properties named like the version of a package, which are not.
let private otherVersions =
    set
        [
            "version"
            "packageversion"
            "assemblyversion"
            "fileversion"
            "assemblyfileversion"
            "informationalversion"
            "assemblyinformationalversion"
            "langversion"
            "targetframeworkversion"
            "targetplatformversion"
            "targetplatformminversion"
            "supportedosplatformversion"
            "productversion"
            "schemaversion"
            "fileversionnumber"
            "minimumvisualstudioversion"
            "visualstudioversion"
            "applicationversion"
            "packagevalidationbaselineversion"
            "minclientversion"
        ]

let private versionProperties (contents: FileContents) : MsBuildProperty list =
    match contents with
    | MsBuild scan ->
        scan.Properties
        |> List.filter (fun p ->
            p.Name.EndsWith("version", StringComparison.Ordinal)
            && not (otherVersions.Contains p.Name)
            && (parseVersion p.Value).IsSome)
    | _ -> []

let private packages (files: ChangedFile list) : TestFinding list =
    let sides =
        files
        |> List.map (fun f -> f, packagesOf f.Base.Contents, packagesOf f.Head.Contents)

    let idsBefore =
        sides |> Seq.collect (fun (_, before, _) -> Seq.map idOf before) |> HashSet

    let references (packages: Package list) =
        packages |> List.filter (fun p -> not p.IsVersion)

    // References that a file no longer has, for telling moves.
    let lost = Dictionary<string, int>()

    for _, before, after in sides do
        let now = references after |> Seq.map idOf |> HashSet

        for id in references before |> List.map idOf |> List.distinct do
            if not (now.Contains id) then
                lost[id] <- lost.GetValueOrDefault id + 1

    let versionsAfter =
        let versions = Dictionary<string, string>()

        for _, _, after in sides do
            for p in after do
                if p.Version <> "" then
                    versions.TryAdd(idOf p, p.Version) |> ignore

        versions

    let newReferences =
        [
            for _, before, after in sides do
                let old = references before |> Seq.map idOf |> HashSet

                for p in references after |> List.distinctBy idOf do
                    let id = idOf p

                    if not (old.Contains id) then
                        if lost.GetValueOrDefault id > 0 then
                            lost[id] <- lost[id] - 1
                        else
                            p
        ]

    let reported = newReferences |> Seq.map idOf |> HashSet

    let newVersions =
        [
            for _, _, after in sides do
                for p in after |> List.distinctBy idOf do
                    if
                        p.IsVersion
                        && not p.IsUpdate
                        && not (idsBefore.Contains(idOf p))
                        && reported.Add(idOf p)
                    then
                        p
        ]

    let describe (p: Package) =
        match p.Version, versionsAfter.TryGetValue(idOf p) with
        | "", (true, version) -> $"{p.Id} {Scanning.truncate 40 version}"
        | "", _ -> p.Id
        | version, _ -> $"{p.Id} {Scanning.truncate 40 version}"

    let added =
        newReferences @ newVersions
        |> List.groupBy (fun p -> struct (p.Location.Path, p.Order))
        |> List.map (fun (_, group) ->
            {
                RuleId = "CG040"
                Severity = None
                Location = group.Head.Location
                Symbol = Scanning.boundSymbol (group |> List.map idOf |> String.concat ";")
                Message = $"new dependency: {listed (List.map describe group)}"
            })

    // ---- Downgrades ----

    /// The value of `$(Name)`, when a changed file sets it.
    let propertiesOf contentsOf =
        let values = Dictionary<string, string>()

        for f in files do
            for p in versionProperties (contentsOf f) do
                values[$"$({p.Name})"] <- p.Value

        fun (version: string) ->
            match values.TryGetValue(version.ToLowerInvariant()) with
            | true, value -> value
            | _ -> version

    let valueBefore = propertiesOf (fun f -> f.Base.Contents)
    let valueAfter = propertiesOf (fun f -> f.Head.Contents)

    let versionsOf value (packages: Package list) =
        packages
        |> List.choose (fun p -> parseVersion (value p.Version) |> Option.map (fun v -> p, v, value p.Version))

    let isLower (_, a, _) (_, b, _) = compareVersions a b < 0

    let downgrades
        (idOf: 'T -> string)
        (conditionOf: 'T -> string)
        (before: ('T * _ * string) list)
        (after: ('T * _ * string) list)
        (others: ('T * _ * string) list)
        =
        let byId items =
            items |> List.groupBy (fun (p, _, _) -> idOf p) |> dict

        let before, others = byId before, byId others

        let get (items: IDictionary<string, _>) id =
            match items.TryGetValue id with
            | true, found -> found
            | _ -> []

        [
            for id, now in after |> List.groupBy (fun (p, _, _) -> idOf p) do
                let was =
                    match get before id with
                    // Moved from another file.
                    | [] -> get others id
                    | found -> found

                // Compared pair by pair below, so there is a limit. Nobody changes so many versions of a package.
                let without other items =
                    let known = other |> Seq.map (fun (_, v, _) -> v) |> HashSet

                    items
                    |> List.filter (fun (_, v, _) -> not (known.Contains v))
                    |> List.distinct
                    |> List.truncate 200

                let same (_, a, _) (_, b, _) = compareVersions a b = 0
                let came = without was now
                let left = without now was

                // First those with the same condition, then the others from the highest.
                let order = List.sortWith (fun (_, a, _) (_, b, _) -> compareVersions b a)
                let condition (p, _, _) = conditionOf p

                let direct, rest =
                    came
                    |> List.map (fun v -> v, left |> List.tryFind (fun o -> condition o = condition v))
                    |> List.partition (fun (_, old) -> old.IsSome)

                let used = direct |> List.choose snd
                let unused = left |> List.filter (fun v -> not (List.exists (same v) used)) |> order
                let rest = rest |> List.map fst |> order

                for v, old in direct do
                    if isLower v old.Value then
                        v, old.Value

                for i, v in List.indexed rest do
                    match List.tryItem i unused with
                    | Some old when isLower v old -> v, old
                    | Some _ -> ()
                    // More versions than before: lower than all that there were.
                    | None when not was.IsEmpty && List.forall (isLower v) was -> v, List.last (order was)
                    | None -> ()
        ]

    let lowered name (location: Location) (id: string) (was: string) (is: string) =
        {
            RuleId = "CG041"
            Severity = None
            Location = location
            Symbol = Scanning.boundSymbol id
            Message =
                $"{name} downgraded: {Scanning.truncate Scanning.maxExcerpt id} {Scanning.truncate 40 was} -> {Scanning.truncate 40 is}"
        }

    let allBefore =
        sides |> List.collect (fun (_, before, _) -> versionsOf valueBefore before)

    let packageDowngrades =
        [
            for _, before, after in sides do
                for (p, _, is), (_, _, was) in
                    downgrades
                        idOf
                        (fun p -> p.Condition)
                        (versionsOf valueBefore before)
                        (versionsOf valueAfter after)
                        allBefore do
                    // A property is reported where it is set.
                    if not (p.Version.Contains "$(") then
                        lowered "package" p.Location p.Id was is
        ]

    let propertyDowngrades =
        let parsed contents =
            versionProperties contents
            |> List.map (fun p -> p, (parseVersion p.Value).Value, p.Value)

        let all = files |> List.collect (fun f -> parsed f.Base.Contents)

        [
            for f in files do
                for (p, _, is), (_, _, was) in
                    downgrades
                        (fun (p: MsBuildProperty) -> p.Name)
                        (fun p -> p.Condition)
                        (parsed f.Base.Contents)
                        (parsed f.Head.Contents)
                        all do
                    lowered "version" p.Location p.Name was is
        ]

    added @ packageDowngrades @ propertyDowngrades

// ---- CG042 ----

let private projectReferences (files: ChangedFile list) : TestFinding list =
    let renames =
        files
        |> List.choose (fun f ->
            match f.Change.Status with
            | Diff.Renamed old -> Some(old.ToLowerInvariant(), f.Change.Path.ToLowerInvariant())
            | _ -> None)
        |> dict

    let nameOf (path: string) =
        path.Substring((directoryOf path).Length).ToLowerInvariant()

    // A project that was moved without telling git is deleted and added.
    let goneByName =
        files
        |> List.filter (fun f -> f.Change.Status = Diff.Deleted && isLeaf f.Change.Path)
        |> List.groupBy (fun f -> nameOf f.Change.Path)
        |> dict

    /// The target of a reference: a path from the top when it can be found out.
    let targets path contents =
        match contents with
        | MsBuild scan ->
            [
                for i in scan.Items do
                    if i.Kind = "projectreference" && not i.IsDefinition then
                        for spec in splitList i.Include do
                            let spec = unescape spec

                            let target =
                                resolve (directoryOf path) spec
                                |> Option.defaultValue spec
                                |> fun target -> target.ToLowerInvariant()

                            i, target, spec
            ]
        | _ -> []

    let now (target: string) =
        match renames.TryGetValue target with
        | true, current -> current
        | _ -> target

    let sides =
        files
        |> List.map (fun f ->
            let before =
                targets (oldPath f.Change) f.Base.Contents
                |> List.map (fun (_, target, _) -> now target)
                |> HashSet

            f, before, targets f.Change.Path f.Head.Contents)

    [
        for file, before, after in sides do
            let path = file.Change.Path

            let movedTargets =
                before |> Seq.map nameOf |> Seq.filter goneByName.ContainsKey |> HashSet

            // Files that applied to this one, or this one before it was moved without telling git.
            let sources =
                sides
                |> List.filter (fun (other, _, _) ->
                    covers (oldPath other.Change) path
                    || (file.Change.Status = Diff.Added
                        && other.Change.Status = Diff.Deleted
                        && nameOf other.Change.Path = nameOf path))

            let had target =
                before.Contains target
                || movedTargets.Contains(nameOf target)
                || sources |> List.exists (fun (_, references, _) -> references.Contains target)

            for _, group in
                after
                |> List.distinctBy (fun (_, target, _) -> target)
                |> List.filter (fun (_, target, _) -> not (had target))
                |> List.groupBy (fun (i, _, _) -> i.Order) do
                let first, _, _ = group.Head

                {
                    RuleId = "CG042"
                    Severity = None
                    Location = first.Location
                    Symbol = Scanning.boundSymbol (group |> List.map (fun (_, t, _) -> t) |> String.concat ";")
                    Message =
                        $"new project reference: {listed (group |> List.map (fun (_, _, spec) -> spec.Replace('\\', '/')))}"
                }
    ]

/// The findings about the project files of a change.
let evaluate (changes: ChangeSet) : TestFinding list =
    let files =
        changes.Files
        |> List.filter (fun f -> isMsBuild f.Change.Path || isMsBuild (oldPath f.Change))

    if files.IsEmpty then
        []
    else
        let sides =
            files
            |> List.map (fun f -> f, sideOf (oldPath f.Change) f.Base.Contents, sideOf f.Change.Path f.Head.Contents)

        let surrounding =
            changes.Projects.Surrounding
            |> List.map (fun (path, scan) -> sideOf path (MsBuild scan))

        analysis (inHead files changes.Projects.Surrounding) sides surrounding
        @ cutOff files changes.Projects.Surrounding
        @ packages files
        @ projectReferences files
