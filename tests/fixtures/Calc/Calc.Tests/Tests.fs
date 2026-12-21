module Calc.Tests

open Expecto
open Calc

[<Tests>]
let tests =
    testList
        "Calc"
        [
            testCase "adults"
            <| fun () ->
                Expect.isTrue (Rules.isAdult 18) "at the limit"
                Expect.isFalse (Rules.isAdult 17) "below"

            testCase "discount"
            <| fun () ->
                Expect.equal (Rules.discount 150) 140 "above"
                Expect.equal (Rules.discount 50) 50 "below"

            testCase "division"
            <| fun () ->
                Expect.equal (Rules.tryDivide 6 2) (Some 3) "possible"
                Expect.equal (Rules.tryDivide 6 0) None "not possible"

            testCase "sides"
            <| fun () ->
                Expect.equal (Rules.parseSide "left") (Ok -1) "left"
                Expect.equal (Rules.parseSide "right") (Ok 1) "right"
                Expect.equal (Rules.parseSide "up") (Error "up") "neither"

            testCase "signs"
            <| fun () ->
                Expect.equal (Rules.describe -5) "negative" "below"
                Expect.equal (Rules.describe 0) "zero" "zero"
                Expect.equal (Rules.describe 5) "positive" "above"

            testCase "positives"
            <| fun () -> Expect.equal (Rules.positives [ 1; 2 ]) [ 1; 2 ] "all of them"

            testCase "greeting"
            <| fun () -> Expect.stringEnds (Rules.greet "Ada") "Ada" "the name"

            testCase "deleting"
            <| fun () ->
                Expect.isTrue (Rules.mayDelete true false) "an administrator"
                Expect.isFalse (Rules.mayDelete false true) "somebody who is blocked"

            testCase "names" <| fun () -> Expect.isTrue (Rules.isUnnamed []) "none"

            testCase "counting" <| fun () -> Expect.equal (Loops.countTo 3) 3 "to the limit"
        ]

[<EntryPoint>]
let main args = runTestsInAssemblyWithCLIArgs [] args
