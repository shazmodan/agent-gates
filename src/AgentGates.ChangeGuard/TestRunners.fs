/// What decides whether `dotnet test` compiles and runs the tests of a project: the packages, properties and
/// targets of the SDK and the test frameworks. Pure.
module AgentGates.ChangeGuard.TestRunners

open System
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.MsBuildScan

/// A framework for tests, and the packages that find and run its tests.
type internal TestFramework =
    {
        Name: string
        /// Packages that tests need to compile. With none of them, there are no such tests.
        Library: string list
        /// Each is enough: one package of every list in it.
        Runners: string list list list
        /// Enough in a project that is an executable.
        Executable: string list list list
    }

let private testSdk = [ "microsoft.net.test.sdk" ]

let internal frameworks: TestFramework list =
    let xunit3 =
        [
            "xunit.v3"
            "xunit.v3.core"
            "xunit.v3.mtp-v1"
            "xunit.v3.mtp-v2"
            "xunit.v3.mtp-off"
            "xunit.v3.core.mtp-v1"
            "xunit.v3.core.mtp-v2"
            "xunit.v3.core.mtp-off"
        ]

    let xunit = [ "xunit"; "xunit.core" ] @ xunit3

    [
        {
            Name = "xunit"
            Library = xunit
            Runners = [ [ testSdk; [ "xunit.runner.visualstudio" ]; xunit ] ]
            Executable = [ [ xunit3 ] ]
        }
        {
            Name = "NUnit"
            Library = [ "nunit" ]
            Runners = [ [ testSdk; [ "nunit3testadapter" ]; [ "nunit" ] ] ]
            Executable = [ [ [ "nunit3testadapter" ]; [ "nunit" ] ] ]
        }
        {
            Name = "MSTest"
            Library = [ "mstest"; "mstest.testframework"; "sdk mstest.sdk" ]
            Runners =
                [
                    [ [ "mstest"; "sdk mstest.sdk" ] ]
                    [ testSdk; [ "mstest.testadapter" ]; [ "mstest.testframework" ] ]
                ]
            Executable = [ [ [ "mstest.testadapter" ]; [ "mstest.testframework" ] ] ]
        }
        {
            Name = "Expecto"
            Library = [ "expecto"; "yolodev.expecto.testsdk" ]
            Runners = [ [ testSdk; [ "yolodev.expecto.testsdk" ] ] ]
            Executable = [ [ [ "expecto" ] ] ]
        }
        {
            Name = "TUnit"
            Library = [ "tunit" ]
            Runners = [ [ [ "tunit" ] ] ]
            Executable = []
        }
    ]

/// SDKs that build and test a project in the ordinary way.
let internal knownSdks =
    set
        [
            "microsoft.net.sdk"
            "microsoft.net.sdk.web"
            "microsoft.net.sdk.razor"
            "microsoft.net.sdk.worker"
            "microsoft.net.sdk.windowsdesktop"
            "microsoft.net.sdk.blazorwebassembly"
            "mstest.sdk"
        ]

/// Properties of the SDK and the test platforms that decide what is compiled, imported and run. Those that
/// are interpreted are not here.
let private decisiveStarts =
    [
        "vstest"
        "testingplatform"
        "istestingplatform"
        "testplatform"
        "runsettings"
        "usemicrosofttestingplatform"
        "importdirectory"
        "directorybuild"
        "directorypackages"
        "custombefore"
        "customafter"
        "importbywildcard"
        "importproject"
        "importuser"
        "excluderestorepackageimports"
        "skipcompil"
        "skipcopybuild"
        "designtimebuild"
        "buildingproject"
        "startupobject"
        "initialtargets"
        "defaulttargets"
        "treataslocalproperty"
    ]

/// Tasks of the SDK that compile, copy or call targets.
let private decisiveTasks = [ "csc"; "fsc"; "copy"; "calltarget"; "msbuild" ]

let private hasDecisiveName (name: string) =
    let startsWith (start: string) =
        name.StartsWith(start, StringComparison.Ordinal)

    let endsWith (ending: string) =
        name.EndsWith(ending, StringComparison.Ordinal)

    if startsWith "usingtask " then
        let task = name.Substring(name.LastIndexOfAny [| ' '; '.' |] + 1)
        name.Contains "test" || List.contains task decisiveTasks
    else
        List.exists startsWith decisiveStarts
        || endsWith "dependson"
        || (startsWith "enable" && endsWith "runner")

/// Options of MSBuild that only concern its output or how much it does at once.
let private harmlessOptions =
    set
        [
            "m"
            "maxcpucount"
            "nologo"
            "v"
            "verbosity"
            "clp"
            "consoleloggerparameters"
            "ds"
            "detailedsummary"
            "bl"
            "binarylogger"
            "nr"
            "nodereuse"
            "tl"
            "terminallogger"
            "low"
            "lowpriority"
            "warnaserror"
            "err"
        ]

/// Decisive ones that only concern the output of a test run.
let private harmless =
    set
        [
            "vstestlogger"
            "vstestresultsdirectory"
            "vstestcollect"
            "vstestblame"
            "vstestverbosity"
            "vstestnologo"
            "vstestartifactsprocessingmode"
        ]

/// Whether a property decides which tests run, and is not known to be harmless.
let isDecisive (name: string) (value: string) : bool =
    hasDecisiveName name
    && not (harmless.Contains name)
    && not (
        value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
        && (name = "testingplatformdotnettestsupport"
            || name = "usemicrosofttestingplatformrunner"
            || name.StartsWith("importdirectory", StringComparison.Ordinal)
            || name.StartsWith("enable", StringComparison.Ordinal))
    )

/// Whether taking a property away can keep tests from running.
let internal isNeeded (name: string) =
    name.StartsWith("testingplatform", StringComparison.Ordinal)
    || name.StartsWith("istestingplatform", StringComparison.Ordinal)
    || name.StartsWith("usemicrosoft", StringComparison.Ordinal)
    || name.StartsWith("enable", StringComparison.Ordinal)

/// Properties that are interpreted, and that decide whether tests are compiled and run.
let internal interpreted =
    set
        [
            "istestproject"
            "enabledefaultitems"
            "enabledefaultcompileitems"
            "outputtype"
        ]

/// Whether MSBuild finds a file by its name and directory, so that it is known where it applies.
let isFoundByDirectory (path: string) : bool =
    match path.Substring(path.LastIndexOf '/' + 1).ToLowerInvariant() with
    | "directory.build.props"
    | "directory.build.targets"
    | "directory.packages.props" -> true
    | _ -> false

/// Whether a target replaces or comes between the ones that compile and run tests.
let isDecisiveTarget (target: MsBuildTarget) : bool =
    let own =
        target.Name.Split([| ';'; ' ' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.exists (fun name ->
            // These are there to be defined by projects.
            name <> "beforecompile"
            && name <> "aftercompile"
            && (name.Contains "test"
                || name.Contains "compile"
                || name.StartsWith '_'
                || name.StartsWith("resolve", StringComparison.Ordinal)
                || List.contains name [ "build"; "corebuild"; "rebuild"; "restore"; "copyfilestooutputdirectory" ]))

    // The properties and items in it are read, but not its tasks.
    own
    || (target.HasTasks
        && (target.Hooks.Contains "test" || target.Hooks.Contains "compile"))

// ---- Files that apply to no project that is known ----

/// What in a file decides which tests are compiled and run, one text for each.
let private decisions (contents: FileContents) : string list =
    match contents with
    | MsBuild scan ->
        [
            for p in scan.Properties do
                if
                    interpreted.Contains p.Name
                    || p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                    || isDecisive p.Name p.Value
                then
                    $"{p.Name}={p.Value} if {p.Condition}"

            for i in scan.Items do
                if
                    i.Kind.StartsWith("compile", StringComparison.Ordinal)
                    && i.Exclude + i.Remove <> ""
                then
                    $"{i.Kind} {i.Exclude}|{i.Remove} if {i.Condition}"
                elif i.Kind = "packagereference" && i.Remove + i.ExcludeAssets <> "" then
                    $"{i.Kind} {i.Include}|{i.Update}|{i.Remove}|{i.ExcludeAssets} if {i.Condition}"

            for t in scan.Targets do
                if isDecisiveTarget t then
                    $"target {t.Name} {t.Hooks} {t.Digest}"
        ]
    | Options lines ->
        [
            for line in lines do
                let line = line.TrimStart('-', '/')

                let name, value =
                    match line.IndexOf ':' with
                    | -1 -> line.ToLowerInvariant(), ""
                    | i -> line.Substring(0, i).ToLowerInvariant(), line.Substring(i + 1)

                match name with
                | "p"
                | "property" ->
                    for assignment in value.Split([| ';'; ',' |], StringSplitOptions.RemoveEmptyEntries) do
                        let name = assignment.Split('=')[0]
                        let name = name.Trim([| ' '; '"' |]).ToLowerInvariant()
                        let value = assignment.Substring(assignment.IndexOf '=' + 1)
                        let value = value.Trim([| ' '; '"' |])

                        if
                            interpreted.Contains name
                            || name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                            || name = "defineconstants"
                            || isDecisive name value
                        then
                            line
                | name when harmlessOptions.Contains name -> ()
                // Such as another target, only a question, or a file with more options.
                | _ -> line
        ]
    | _ -> []

/// What a change of a file adds to what decides which tests are compiled and run.
let newDecisions (file: ChangedFile) : string list =
    decisions file.Head.Contents
    |> List.except (decisions file.Base.Contents)
    |> List.distinct

/// Targets that a change of a file adds or changes and that are not decisive by their name.
let newTargets (file: ChangedFile) : string list =
    let targets contents =
        match contents with
        | MsBuild scan ->
            scan.Targets
            |> List.filter (fun t -> t.HasTasks && not (isDecisiveTarget t))
            |> List.map (fun t -> t.Name, (t.Hooks, t.Digest))
        | _ -> []

    targets file.Head.Contents
    |> List.except (targets file.Base.Contents)
    |> List.map fst
    |> List.distinct
