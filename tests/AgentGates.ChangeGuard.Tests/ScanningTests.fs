module AgentGates.ChangeGuard.Tests.ScanningTests

open System
open System.Threading
open Expecto
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Model

[<Tests>]
let timeLimitTests =
    testList
        "Time limit of a scan"
        [
            testCase "is 20 seconds"
            <| fun () -> Expect.equal Scanning.parseTimeout (TimeSpan.FromSeconds 20.0) "limit"

            testCase "is what both scanners use"
            <| fun () ->
                for (name, limited, scan) in
                    [
                        "C#", CSharpScan.limited, CSharpScan.scan
                        "F#", FSharpScan.limited, FSharpScan.scan
                    ] do
                    Expect.equal limited.Limit Scanning.parseTimeout name
                    // The same object, so `scan` cannot have a limit of its own.
                    Expect.isTrue (obj.ReferenceEquals(scan, limited.Scan)) $"{name}: scan is the limited scanner"

            testCase "is what the scanners with settings use"
            <| fun () ->
                let options = Settings.defaultOptions "a"

                for (name, limited) in [ "C#", CSharpScan.limitedFor options; "F#", FSharpScan.limitedFor options ] do
                    Expect.equal limited.Limit Scanning.parseTimeout name

            testCase "ends a scan made with it"
            <| fun () ->
                let scanText _ _ (cancellation: CancellationToken) _ =
                    cancellation.WaitHandle.WaitOne() |> ignore
                    emptyScan

                let limited = Scanning.limitedTo (TimeSpan.FromMilliseconds 100.0) scanText
                Expect.isTrue (limited.Scan "a.cs" "").TimedOut "timed out"

            testCase "keeps what was reported, and asks the thread to stop"
            <| fun () ->
                let occurrence = (CSharpScan.scan "a.cs" "class C { int M() => x!; }").Occurrences
                use stopped = new ManualResetEventSlim()

                let result =
                    Scanning.scanWithin (TimeSpan.FromMilliseconds 200.0) (fun cancellation report ->
                        report occurrence

                        try
                            while true do
                                cancellation.ThrowIfCancellationRequested()
                        finally
                            stopped.Set()

                        emptyScan)

                Expect.isTrue result.TimedOut "timed out"
                Expect.isSome result.Skipped "reported"
                Expect.equal result.Occurrences occurrence "kept"
                Expect.isTrue (stopped.Wait(TimeSpan.FromSeconds 30.0)) "the thread ended"

            for (name, path, scanText, source) in
                [
                    "C#", "a.cs", CSharpScan.scanText, "class C { int M() => x!; }\n#if A\n#endif\n#if B\n#endif"
                    "F#", "a.fs", FSharpScan.scanText, "let x = unbox 1\n#if A\n#endif\n#if B\n#endif"
                ] do
                testCase $"is shared by all parses of a file: {name}"
                <| fun () ->
                    let complete = ref 0

                    scanText path source CancellationToken.None (fun _ -> complete.Value <- complete.Value + 1)
                    |> ignore

                    Expect.equal complete.Value 4 "parses without a limit"

                    // The first parse uses up the limit, however fast the machine is.
                    let parses = ref 0
                    use ended = new ManualResetEventSlim()

                    let result =
                        Scanning.scanWithin (TimeSpan.FromSeconds 5.0) (fun cancellation report ->
                            let reportSlowly occurrences =
                                report occurrences
                                Interlocked.Increment parses |> ignore
                                cancellation.WaitHandle.WaitOne() |> ignore

                            try
                                scanText path source cancellation reportSlowly
                            finally
                                ended.Set())

                    Expect.isTrue (ended.Wait(TimeSpan.FromSeconds 30.0)) "the thread ended"
                    Expect.isTrue result.TimedOut "timed out"
                    Expect.isSome result.Skipped "reported"
                    Expect.hasLength result.Occurrences 1 "what the first parse found is kept"
                    Expect.equal parses.Value 1 "nothing is left for a second parse"

            testCase "also stops the search for combinations"
            <| fun () ->
                // Every set of 16 symbols is tried for many conditions that all give the same two combinations.
                let parity =
                    [ for i in 1..16 -> Conditional.Symbol $"S{i}" ]
                    |> List.reduce (fun a b -> Conditional.Equal(a, b))

                let seen directive : Conditional.Seen =
                    {
                        Position = 0
                        Directive = directive
                        IsTaken = None
                    }

                let directives =
                    [
                        for _ in 1..1_000 do
                            seen (Conditional.If parity)
                            seen Conditional.EndIf
                    ]

                use cancellation = new CancellationTokenSource(100)
                let parse _ = Ok([], directives)

                Expect.throwsT<OperationCanceledException>
                    (fun () -> Conditional.scanAll cancellation.Token ignore Set.empty parse |> ignore)
                    "stopped"
        ]
