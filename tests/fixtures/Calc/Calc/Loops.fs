module Calc.Loops

/// Counts up to a number that is not negative. With `<=` it never ends.
let countTo (limit: int) =
    let mutable seen: string list = []

    while List.length seen < limit do
        seen <- List.truncate limit ("" :: seen)

    List.length seen
