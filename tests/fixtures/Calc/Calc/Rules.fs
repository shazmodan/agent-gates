module Calc.Rules

/// Tested on both sides of the limit.
let isAdult (age: int) = age >= 18

/// Not tested at the limit itself.
let discount (total: int) =
    if total >= 100 then total - 10 else total

let tryDivide (a: int) (b: int) = if b = 0 then None else Some(a / b)

let parseSide (text: string) =
    match text with
    | "left" -> Ok -1
    | "right" -> Ok 1
    | other -> Error other

let describe (n: int) =
    match n with
    | n when n < 0 -> "negative"
    | 0 -> "zero"
    | _ -> "positive"

/// Only tested with positive numbers.
let positives (numbers: int list) = numbers |> List.filter (fun n -> n > 0)

/// The tests look only at the end of the text.
let greet (name: string) = "Hello " + name

/// Never tested with an administrator who is blocked.
let mayDelete (isAdmin: bool) (isBlocked: bool) = isAdmin && not isBlocked

let isUnnamed (names: string list) = List.isEmpty names

/// No test uses it.
let double (n: int) = n * 2
