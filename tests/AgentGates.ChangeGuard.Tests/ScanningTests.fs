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
