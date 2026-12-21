/// Which mutants are found, and where nothing is changed.
module AgentGates.FsMutate.Tests.DiscoverTests

open System.Threading
open Expecto
open AgentGates.FsMutate
open AgentGates.FsMutate.Model

let private find mutators defines (text: string) =
    Expect.wantOk (Discover.run CancellationToken.None mutators defines [ "A.fs", text ]) "it can be parsed"

/// The mutants of one line of code in a function, as the mutator, the original and the replacement.
let private inLine (code: string) =
    find Mutators.all [] $"module A\n\nlet f a b c x y =\n    {code}\n"
    |> List.map (fun m -> m.Mutator, m.Original, m.Replacement, m.Status)

let private pending (mutator, original, replacement) = mutator, original, replacement, Pending

let private finds (code: string) (expected: (string * string * string) list) =
    testCase $"in {code}"
    <| fun () -> Expect.equal (inLine code) (expected |> List.map pending) "mutants"

/// Nothing is found in whole files, where the same code elsewhere has mutants.
let private nothingIn (name: string) (text: string) =
    testCase name
    <| fun () -> Expect.equal (find Mutators.all [] text) [] "no mutants"

let private positive =
    testList
        "Found"
        [
            finds "true" [ "bool", "true", "false" ]
            finds "false" [ "bool", "false", "true" ]
            finds "not a" [ "not", "not a", "a" ]
            finds "not (g a)" [ "not", "not (g a)", "(g a)" ]
            finds "a < b" [ "compare", "a < b", "a <= b" ]
            finds "a <= b" [ "compare", "a <= b", "a < b" ]
            finds "a > b" [ "compare", "a > b", "a >= b" ]
            finds "a >= b" [ "compare", "a >= b", "a > b" ]
            finds "a = b" [ "compare", "a = b", "a <> b" ]
            finds "a <> b" [ "compare", "a <> b", "a = b" ]
            finds "a && b" [ "logic", "a && b", "a || b" ]
            finds "a || b" [ "logic", "a || b", "a && b" ]
            finds "a + b" [ "arith", "a + b", "a - b" ]
            finds "a - b" [ "arith", "a - b", "a + b" ]
            finds "a * b" [ "arith", "a * b", "a / b" ]
            finds "a / b" [ "arith", "a / b", "a * b" ]
            finds "Some a" [ "option", "Some a", "None" ]
            finds "Ok a" [ "result", "Ok a", "Error Unchecked.defaultof<_>" ]
            finds "List.filter g a" [ "filter", "List.filter g", "List.filter ((g) >> not)" ]
            finds "a |> Seq.filter (g b)" [ "filter", "Seq.filter (g b)", "Seq.filter (((g b)) >> not)" ]
            finds "Array.filter g a" [ "filter", "Array.filter g", "Array.filter ((g) >> not)" ]
            finds "List.isEmpty a" [ "isEmpty", "List.isEmpty a", "not (List.isEmpty a)" ]
            finds
                "System.String.IsNullOrEmpty(a)"
                [
                    "isEmpty", "System.String.IsNullOrEmpty(a)", "not (System.String.IsNullOrEmpty(a))"
                ]
            finds "\"text\"" [ "string", "\"text\"", "\"\"" ]
            finds "@\"a\\b\"" [ "string", "@\"a\\b\"", "\"\"" ]
            finds "g \"text\"" [ "string", "\"text\"", "\"\"" ]
            finds "sprintf \"%s\" \"text\"" [ "string", "\"text\"", "\"\"" ]

            // Each keeps the others as they are. The outer one comes first.
            finds
                "a < b && not c"
                [
                    "logic", "a < b && not c", "a < b || not c"
                    "compare", "a < b", "a <= b"
                    "not", "not c", "c"
                ]
            finds "a - b - c" [ "arith", "a - b - c", "a - b + c"; "arith", "a - b", "a + b" ]

            // The operator with the comment in front of it, and one without spaces.
            finds "a (* < *) < b" [ "compare", "a (* < *) < b", "a (* < *) <= b" ]
            finds "a<b" [ "compare", "a<b", "a<=b" ]

            finds "Option.Some a" [ "option", "Option.Some a", "None" ]
            finds "Result.Ok a" [ "result", "Result.Ok a", "Error Unchecked.defaultof<_>" ]
            finds "Seq.isEmpty a" [ "isEmpty", "Seq.isEmpty a", "not (Seq.isEmpty a)" ]
            finds "Array.isEmpty a" [ "isEmpty", "Array.isEmpty a", "not (Array.isEmpty a)" ]
            finds "kfprintf a b \"%s\" \"text\"" [ "string", "\"text\"", "\"\"" ]

            // Not a named argument.
            finds "g x (a = b)" [ "compare", "a = b", "a <> b" ]
            finds "Expect.equal x y (a = b)" [ "compare", "a = b", "a <> b" ]
            finds "List.head (a = b)" [ "compare", "a = b", "a <> b" ]
            finds "not (a = b)" [ "not", "not (a = b)", "(a = b)"; "compare", "a = b", "a <> b" ]
            finds "a && (x = y)" [ "logic", "a && (x = y)", "a || (x = y)"; "compare", "x = y", "x <> y" ]

            testCase "the condition of a case"
            <| fun () ->
                let found =
                    find
                        Mutators.all
                        []
                        "module A\nlet f x =\n    match x with\n    | n when n > 1 -> n\n    | n when true -> n\n"

                Expect.equal
                    (found
                     |> List.filter (fun m -> m.Span.Line = 4)
                     |> List.map (fun m -> m.Mutator, m.Original, m.Replacement))
                    [ "compare", "n > 1", "n >= 1"; "guard", "n > 1", "true" ]
                    "both"

                Expect.isFalse (found |> List.exists (fun m -> m.Mutator = "guard" && m.Span.Line = 5)) "already true"

            testCase "the conditions of function and of try"
            <| fun () ->
                let text =
                    "namespace N\nmodule A =\n    let f = function n when g n -> 1 | _ -> 2\n"
                    + "    let h x = try x with e when k e -> 3\n"

                Expect.equal
                    (find Mutators.all [] text |> List.map (fun m -> m.Mutator, m.Original))
                    [ "guard", "g n"; "guard", "k e" ]
                    "both"

            testCase "in object expressions, interfaces and properties"
            <| fun () ->
                let text =
                    "module A\nlet a = { new I with member _.M x = x > 1 }\ntype T() =\n    member val P = b > 2\n"
                    + "    interface I with\n        member _.M x = x > 3\n"

                Expect.equal (find Mutators.all [] text |> List.map _.Original) [ "x > 1"; "b > 2"; "x > 3" ] "all"

            testCase "in members, loops, conditions, lambdas and computation expressions"
            <| fun () ->
                let text =
                    "module A\ntype T(a: int) =\n    let b = a > 1\n    member _.P = a > 2\n    static member Q(x) = x > 3\n"
                    + "let f x =\n    while x > 4 do\n        ()\n    if x > 5 then () elif x > 6 then ()\n    [ for y in x do if y > 7 then y ]\n"
                    + "let g = async { let! z = h\n                return z > 8 }\nlet k = List.map (fun z -> z > 9)\nlet r = { A = q > 10 }\n"

                Expect.equal
                    (find Mutators.all [] text
                     |> List.filter (fun m -> m.Mutator = "compare")
                     |> List.map _.Original)
                    [
                        "a > 1"
                        "a > 2"
                        "x > 3"
                        "x > 4"
                        "x > 5"
                        "x > 6"
                        "y > 7"
                        "z > 8"
                        "z > 9"
                        "q > 10"
                    ]
                    "everywhere"
        ]

let private negative =
    testList
        "Left out"
        [
            // Bindings, record fields and arguments with a name have no comparison.
            nothingIn "bindings" "module A\nlet x = 1\nlet f y = y\n"
            nothingIn "record fields" "module A\nlet f r = { r with A = 1; B = 2 }\nlet g = {| C = 3 |}\n"
            nothingIn
                "named arguments"
                "module A\nlet a = Person(Name = x)\nlet b = new Person(Name = x, Age = 3)\nlet c = p.Move(left = 1)\nlet d = Circle (radius = 1)\nlet e = p.move (left = x)\nlet g = f(a = b)\nlet h = P(?left = x)\n"
            nothingIn
                "attributes"
                "module A\n[<Obsolete(\"text\", true)>]\nlet f x = x\n[<A(1 + 2)>]\ntype T() = class end\n"
            nothingIn "literals" "module A\n[<Literal>]\nlet Name = \"text\"\n[<LiteralAttribute>]\nlet Sum = 1 + 2\n"
            nothingIn
                "quotations"
                "module A\nlet a = <@ 1 + 2 = 3 @>\nlet b = <@@ not true @@>\nlet c = <@ match x with y when y > 1 -> 1 | _ -> 2 @>\n"
            nothingIn "queries" "module A\nlet a = query { for x in xs do where (x > 1 && true) }\n"
            nothingIn
                "patterns"
                "module A\nlet f x =\n    match x with\n    | \"text\", true -> 1\n    | (_, false) -> 2\n    | _ -> 3\n"
            nothingIn
                "formats"
                "module A\nlet a = sprintf \"%d\" 1\nlet b () = printfn \"text\"\nlet c () = failwithf \"%s\" x\nlet d w = Printf.fprintf w \"%s\" x\nlet e k = Printf.kprintf k (\"%s\") x\n"
            nothingIn "interpolated strings" "module A\nlet a = $\"text {1 + 2} and {not b}\"\n"
            nothingIn
                "inline functions with members of types"
                "module A\nlet inline f (x: ^T) = (^T: (member Name: string) x) = \"text\"\nlet inline g<'T when 'T: (member Name: string)> (x: 'T) = x.Name = \"text\"\n"
            nothingIn
                "arithmetic of inline functions, whose types can depend on it"
                "module A\nlet inline add a b = a + b\n"

            nothingIn
                "inline functions with much space, which takes no time"
                ("module A\nlet inline f (x: ^T) = (x :"
                 + System.String(' ', 200_000)
                 + "int) > 1\n")

            nothingIn "empty strings" "module A\nlet a = \"\"\n"
            nothingIn "types" "module A\ntype T = Provided<\"text\", true>\n"
            nothingIn
                "other operators"
                "module A\nlet f a b = a % b\nlet g a = -a\nlet h a b = a |> b\nlet k a b = (<) a b\n"

            testCase "code that is not compiled with the symbols of the project"
            <| fun () ->
                let text = "module A\n#if A\nlet a = 1 + 2\n#else\nlet a = 1 - 2\n#endif\n"

                let originals defines =
                    find Mutators.all defines text |> List.map _.Original

                Expect.equal (originals []) [ "1 - 2" ] "without"
                Expect.equal (originals [ "A" ]) [ "1 + 2" ] "with"

            testCase "expressions on several lines are listed and ignored"
            <| fun () ->
                let text =
                    "module A\nlet f a b =\n    a\n    && b > 1\nlet g x =\n    x |> List.filter (fun y ->\n        y)\n"

                Expect.equal
                    (find Mutators.all [] text
                     |> List.map (fun m -> m.Mutator, m.Span.Line, m.Status))
                    [
                        "logic", 3, Ignored "multi-line"
                        "compare", 4, Pending
                        "filter", 6, Ignored "multi-line"
                    ]
                    "the inner one can be made"

            testCase "mutators that are not chosen"
            <| fun () ->
                let defaults = Mutators.all |> List.filter _.IsDefault

                let text =
                    "module A\nlet f a = Ok(a > 1)\nlet g x = match x with y when y -> 1 | _ -> 2\n"

                Expect.equal (find defaults [] text |> List.map _.Mutator) [ "compare"; "guard" ] "not result"
                let compare = Mutators.all |> List.filter (fun m -> m.Id = "compare")
                Expect.equal (find compare [] text |> List.map _.Mutator) [ "compare" ] "one"
        ]

let private general =
    testList
        "All"
        [
            testCase "places and numbers"
            <| fun () ->
                let files =
                    [
                        "B.fs", "module B\r\nlet å = \"ö😀\" + \"x\"\r\n"
                        "A.fs", "module A\nlet a = 1 < 2\n"
                    ]

                let found =
                    Expect.wantOk (Discover.run CancellationToken.None Mutators.all [] files) "parsed"

                Expect.equal
                    (found
                     |> List.map (fun m -> m.Id, m.File, m.Span.Line, m.Span.Column, m.Span.EndColumn, m.Original))
                    [
                        0, "B.fs", 2, 8, 19, "\"ö😀\" + \"x\""
                        1, "B.fs", 2, 8, 13, "\"ö😀\""
                        2, "B.fs", 2, 16, 19, "\"x\""
                        3, "A.fs", 2, 8, 13, "1 < 2"
                    ]
                    "in the order of the files"

            testCase "a file that cannot be parsed is an error"
            <| fun () ->
                let reason =
                    Expect.wantError
                        (Discover.run CancellationToken.None Mutators.all [] [ "src/A.fs", "module A\nlet = (\n" ])
                        "no tree"

                Expect.stringStarts reason "src/A.fs:2: " "where"

            testCase "the names around a mutant"
            <| fun () ->
                let text =
                    "namespace N.O\nmodule A =\n    let f x =\n        let g (y: int) = y > 1\n        x > 2\n"
                    + "    type T() =\n        member this.M x = x > 3\n        member _.P = b > 4\n    let (c, d) = e > 5, 1\n"

                Expect.equal
                    (find Mutators.all [] text |> List.map (fun m -> m.Original, m.Symbol))
                    [
                        "y > 1", "N.O.A.f.g"
                        "x > 2", "N.O.A.f"
                        "x > 3", "N.O.A.T.this.M"
                        "b > 4", "N.O.A.T._.P"
                        "e > 5", "N.O.A"
                    ]
                    "from the outside"

            testCase "what follows a place where nothing is changed"
            <| fun () ->
                let text =
                    "module A\nlet a = <@ 1 + (2 * 3) @> , 4 + 5\nlet inline f x = x > 1 && g (x + 2)\nlet b = 6 + 7\n"

                Expect.equal
                    (find Mutators.all [] text |> List.map _.Original)
                    [ "4 + 5"; "x > 1 && g (x + 2)"; "x > 1"; "6 + 7" ]
                    "only that"

            testCase "expressions that are too long are ignored"
            <| fun () ->
                let sum = String.concat " + " (List.replicate 1000 "1")
                let found = find Mutators.all [] $"module A\nlet a = {sum}\n"
                let ignored = found |> List.filter (fun m -> m.Status = Ignored "too long")
                Expect.equal (found.Length, ignored.Length) (999, 500) "those with more than 500 numbers"

                let isTooMany m =
                    m.Status = Ignored "too many on the line"

                Expect.equal (found |> List.filter isTooMany).Length 499 "and none after the first hundred of a line"
                Expect.all ignored (fun m -> m.Original.Length = 201 && m.Original.EndsWith '…') "a part is shown"

            // Alone, because the memory is that of the whole program.
            testSequenced
            <| testCase "a line with very many operators takes little memory" (fun () ->
                let sum = String.concat "+" (List.replicate 20_000 "1")
                let before = System.GC.GetTotalAllocatedBytes()
                Expect.equal (find Mutators.all [] $"module A\nlet a = {sum}\n").Length 19_999 "all of them"
                // The texts of all expressions would be 800 MB.
                Expect.isLessThan (System.GC.GetTotalAllocatedBytes() - before) 600_000_000L "bytes")

            testCase "a run that is cancelled stops"
            <| fun () ->
                Expect.throwsT<System.OperationCanceledException>
                    (fun () ->
                        Discover.run (CancellationToken true) Mutators.all [] [ "A.fs", "module A" ]
                        |> ignore)
                    "stopped"

            testCase "expressions that are nested deeply"
            <| fun () ->
                let sum = String.concat " + " (List.replicate 2000 "1")
                Expect.equal (find Mutators.all [] $"module A\nlet a = {sum}\n").Length 1999 "all of them"
        ]

/// Expressions that are put together at random.
let private expressions =
    let leaf = FsCheck.Gen.elements [ "a"; "1"; "true"; "\"text\""; "\"\"" ]

    let rec make size =
        if size <= 0 then
            leaf
        else
            let part = make (size / 2)

            FsCheck.Gen.oneof
                [
                    leaf
                    FsCheck.Gen.map3
                        (fun a operator b -> $"({a} {operator} {b})")
                        part
                        (FsCheck.Gen.elements [ "<"; "="; "&&"; "||"; "+"; "*"; "%"; "|>" ])
                        part
                    FsCheck.Gen.map2
                        (fun f a -> $"({f} {a})")
                        (FsCheck.Gen.elements [ "not"; "Some"; "List.isEmpty"; "sprintf \"%A\"" ])
                        part
                ]

    FsCheck.Gen.sized make

let private properties =
    testList
        "Properties"
        [
            testCase "the same source gives the same mutants, and each replaces what is there"
            <| fun () ->
                let property (lines: string list) =
                    let text =
                        "module A\n"
                        + (lines |> List.mapi (fun i line -> $"let f{i} a = {line}\n") |> String.concat "")

                    let found = find Mutators.all [] text
                    let starts = lineStarts text

                    found = find Mutators.all [] text
                    && (found |> List.map _.Id) = [ 0 .. found.Length - 1 ]
                    && found
                       |> List.forall (fun m -> textOf text starts m.Span = m.Original && m.Replacement <> m.Original)

                FsCheck.Prop.forAll (FsCheck.Arb.fromGen (FsCheck.Gen.listOf expressions)) property
                |> FsCheck.Check.QuickThrowOnFailure
        ]

[<Tests>]
let tests = testList "Discovery" [ positive; negative; general; properties ]
