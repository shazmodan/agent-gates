module FsLib.Tests.DiscountTests

open Xunit

[<Fact>]
let ``no discount below 100`` () =
    Assert.Equal(20, FsLib.Discount.total 10 2)
