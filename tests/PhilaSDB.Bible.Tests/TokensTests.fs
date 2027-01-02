module PhilaSDB.Bible.Tests.TokensTests

open System
open Xunit
open PhilaSDB.Bible.Remote

[<Fact>]
let ``Pair codes use the unambiguous alphabet`` () =
    for _ in 1 .. 200 do
        let code = Tokens.newPairCode ()
        Assert.Equal(Tokens.pairCodeLength, code.Length)
        Assert.All(code, fun c -> Assert.Contains(c, Tokens.pairCodeAlphabet))

[<Theory>]
[<InlineData("abc-def", "ABCDEF")>]
[<InlineData(" ABC DEF ", "ABCDEF")>]
[<InlineData("abcdef", "ABCDEF")>]
[<InlineData("", "")>]
let ``Typed codes are normalised`` (input: string, expected: string) =
    Assert.Equal(expected, Tokens.normalizePairCode input)

[<Fact>]
let ``Null codes normalise to empty`` () =
    Assert.Equal("", Tokens.normalizePairCode null)

[<Fact>]
let ``Codes are shown in two groups`` () =
    Assert.Equal("ABC-DEF", Tokens.formatPairCode "ABCDEF")

[<Fact>]
let ``Tokens are URL-safe and unique`` () =
    let tokens = [ for _ in 1 .. 500 -> Tokens.newToken () ]
    Assert.Equal(500, tokens |> List.distinct |> List.length)
    Assert.All(tokens, fun t ->
        Assert.Equal(24, t.Length)
        Assert.True(t |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_'), t))
