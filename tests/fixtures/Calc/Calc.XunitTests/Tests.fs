module Calc.XunitTests

open Xunit
open Calc

[<Fact>]
let adults () =
    Assert.True(Rules.isAdult 18)
    Assert.False(Rules.isAdult 17)

[<Fact>]
let discount () =
    Assert.Equal(140, Rules.discount 150)
    Assert.Equal(50, Rules.discount 50)

[<Fact>]
let division () =
    Assert.Equal(Some 3, Rules.tryDivide 6 2)
    Assert.Equal(None, Rules.tryDivide 6 0)

[<Fact>]
let sides () =
    Assert.Equal(Ok -1, Rules.parseSide "left")
    Assert.Equal(Ok 1, Rules.parseSide "right")
    Assert.Equal(Error "up", Rules.parseSide "up")

[<Fact>]
let signs () =
    Assert.Equal("negative", Rules.describe -5)
    Assert.Equal("zero", Rules.describe 0)
    Assert.Equal("positive", Rules.describe 5)

[<Fact>]
let positives () =
    Assert.Equal<int list>([ 1; 2 ], Rules.positives [ 1; 2 ])

[<Fact>]
let greeting () =
    Assert.EndsWith("Ada", Rules.greet "Ada")

[<Fact>]
let deleting () =
    Assert.True(Rules.mayDelete true false)
    Assert.False(Rules.mayDelete false true)

[<Fact>]
let names () = Assert.True(Rules.isUnnamed [])

[<Fact>]
let counting () = Assert.Equal(3, Loops.countTo 3)
