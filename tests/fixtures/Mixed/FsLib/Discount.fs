module FsLib.Discount

open CsLib

let total price count =
    let full = Price.Total(price, count)
    if full >= 100 then full - 10 else full
