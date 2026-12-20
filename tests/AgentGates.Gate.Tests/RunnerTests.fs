module AgentGates.Gate.Tests.RunnerTests

open System
open System.Collections.Generic
open Expecto
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.Gate.Step

let private step id dependsOn : Step =
    {
        Id = id
        Work = Builtin Build
        Args = []
        Modes = set [ Fast; Full ]
        DependsOn = dependsOn
        Timeout = TimeSpan.FromSeconds 1.0
        Threshold = None
    }

let private onlyFull (step: Step) = { step with Modes = set [ Full ] }
let private ids (steps: Step list) = steps |> List.map _.Id

[<Tests>]
let tests =
    testList
        "Runner"
        [
            testCase "steps run in the order of the file, after what they depend on"
            <| fun () ->
                let order steps = Runner.order steps |> ids
                Expect.equal (order [ step "a" []; step "b" [] ]) [ "a"; "b" ] "the file"

                Expect.equal
                    (order [ step "a" [ "c" ]; step "b" []; step "c" [ "d" ]; step "d" [] ])
                    [ "d"; "c"; "a"; "b" ]
                    "dependencies first"

                Expect.equal (order [ step "a" [ "x" ] ]) [ "a" ] "one that is not part of the run"

            testCase "a mode has its steps"
            <| fun () ->
                let steps = [ step "a" []; onlyFull (step "b" []) ]

                let chosen mode only =
                    Runner.select mode only steps |> Result.map ids

                Expect.equal (chosen Fast []) (Ok [ "a" ]) "fast"
                Expect.equal (chosen Full []) (Ok [ "a"; "b" ]) "full"
                Expect.equal (chosen Fast [ "b" ]) (Ok [ "b" ]) "a named step runs in any mode"
                Expect.stringContains (Expect.wantError (chosen Fast [ "c" ]) "unknown") "'c'" "names it"
                Expect.isError (Runner.select Fast [] [ onlyFull (step "b" []) ]) "nothing to run is no success"

            testCase "what depends on a failed step is skipped, also indirectly; the others run"
            <| fun () ->
                let started = List<string>()

                let runStep (s: Step) =
                    async {
                        started.Add s.Id

                        return
                            if s.Id = "a" then
                                failed "a" "broken" []
                            else
                                { failed s.Id "" [] with
                                    Outcome = Finished
                                }
                    }

                let results =
                    [ step "a" []; step "b" [ "a" ]; step "c" [ "b" ]; step "d" [] ]
                    |> Runner.run runStep
                    |> Async.RunSynchronously

                Expect.equal (List.ofSeq started) [ "a"; "d" ] "started"

                Expect.equal
                    (results |> List.map (fun r -> r.Id, r.Outcome))
                    [
                        "a", Failed("broken", [])
                        "b", Skipped "'a' failed"
                        "c", Skipped "'b' was skipped"
                        "d", Finished
                    ]
                    "results"

            testCase "an unexpected error fails its step only"
            <| fun () ->
                let runStep (s: Step) =
                    async {
                        return
                            if s.Id = "a" then
                                invalidOp "broken"
                            else
                                { failed s.Id "" [] with
                                    Outcome = Finished
                                }
                    }

                let results =
                    [ step "a" []; step "b" [ "a" ]; step "c" [] ]
                    |> Runner.run runStep
                    |> Async.RunSynchronously
                    |> List.map (fun r -> r.Id, r.Outcome)

                Expect.equal
                    results
                    [
                        "a", Failed("unexpected error: broken", [])
                        "b", Skipped "'a' failed"
                        "c", Finished
                    ]
                    "results"

            testCase "the time of a step is measured, also of one that fails"
            <| fun () ->
                let runStep (s: Step) =
                    async {
                        do! Async.Sleep 60
                        return failed s.Id "broken" []
                    }

                let results = Runner.run runStep [ step "a" [] ] |> Async.RunSynchronously
                Expect.isGreaterThan results[0].Duration.TotalMilliseconds 40.0 "measured"
        ]
