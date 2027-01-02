module PhilaSDB.Bible.Tests.DisplayOptionsTests

open Xunit
open PhilaSDB.Bible.Remote

let private ofQuery (pairs: (string * string) list) =
    DisplayOptions.fromQuery (fun key -> pairs |> List.tryFind (fun (k, _) -> k = key) |> Option.map snd)

[<Fact>]
let ``Missing query values fall back to the defaults`` () =
    Assert.Equal(DisplayOptions.defaults, ofQuery [])

[<Fact>]
let ``Unknown values are replaced by the defaults`` () =
    let options = ofQuery [ "position", "sideways"; "size", "<script>"; "theme", "light" ]
    Assert.Equal(DisplayOptions.defaults.Position, options.Position)
    Assert.Equal(DisplayOptions.defaults.Size, options.Size)
    Assert.Equal("light", options.Theme)

[<Fact>]
let ``ref=0 hides the reference`` () =
    Assert.False (ofQuery [ "ref", "0" ]).ShowReference
    Assert.True (ofQuery [ "ref", "1" ]).ShowReference

[<Fact>]
let ``The query string round-trips`` () =
    let options = DisplayOptions.create "top" "x-large" "clear" "left" false
    let query = DisplayOptions.toQueryString options
    let pairs = query.Split('&') |> Array.map (fun p -> let kv = p.Split('=') in kv.[0], kv.[1]) |> Array.toList
    Assert.Equal(options, ofQuery pairs)

[<Fact>]
let ``Fill the screen is a size that survives the display URL`` () =
    let options = DisplayOptions.create "bottom" "fill" "dark" "center" true
    Assert.Equal("fill", options.Size)
    let pairs = [ for pair in (DisplayOptions.toQueryString options).Split '&' -> let kv = pair.Split '=' in kv[0], kv[1] ]
    Assert.Equal(options, ofQuery pairs)

[<Fact>]
let ``The custom box colour and opacity survive the query string and are validated`` () =
    let options = DisplayOptions.create "bottom" "medium" "custom" "center" true |> DisplayOptions.withBackground "#FF8800" 35
    let pairs = [ for pair in (DisplayOptions.toQueryString options).Split '&' -> let kv = pair.Split '=' in kv[0], System.Uri.UnescapeDataString kv[1] ]
    Assert.Equal(options, ofQuery pairs)
    Assert.Equal("rgba(255, 136, 0, 0.35)", DisplayOptions.backgroundCss options)
    let bad = ofQuery [ "bg", "red;}"; "alpha", "250" ]
    Assert.Equal(DisplayOptions.defaults.BgColor, bad.BgColor)
    Assert.Equal(100, bad.BgAlpha)
    Assert.Equal(DisplayOptions.defaults.BgAlpha, (ofQuery [ "alpha", "x" ]).BgAlpha)

[<Theory>]
[<InlineData(null)>]
[<InlineData("")>]
[<InlineData("#12345")>]
[<InlineData("#12345g")>]
[<InlineData("1234567")>]
let ``Invalid box colours fall back to the default`` (color: string) =
    let options = DisplayOptions.withBackground color 100 DisplayOptions.defaults
    Assert.Equal(DisplayOptions.defaults.BgColor, options.BgColor)

[<Theory>]
[<InlineData("#000000", "#fff")>]
[<InlineData("#ffffff", "#16181d")>]
[<InlineData("#00ff00", "#16181d")>]
[<InlineData("#ff0000", "#16181d")>]
[<InlineData("#0000ff", "#fff")>]
[<InlineData("#777777", "#fff")>]
[<InlineData("#7d7d7d", "#16181d")>]
let ``Box text uses the higher contrast foreground`` color expected =
    let options = DisplayOptions.withBackground color 100 DisplayOptions.defaults
    Assert.Equal(expected, DisplayOptions.textColorCss options)
