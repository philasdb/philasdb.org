module PhilaSDB.Bible.Tests.RemoteStateTests

open Xunit
open PhilaSDB.Bible.Remote
open PhilaSDB.Bible.Tests.TestData

let private apply command state =
    match RemoteState.apply command state with
    | Ok s -> s
    | Error e -> failwith e

let private ids (state: RemoteState) = state.Items |> List.map _.Id

let private twoItems = { RemoteState.empty with Items = [ item "a" 3; item "b" 2 ] }

[<Fact>]
let ``Show on an empty state queues the items and puts the first verse live`` () =
    let state = apply (Show [ item "a" 3 ]) RemoteState.empty
    Assert.Equal<string list>([ "a" ], ids state)
    Assert.Equal(live "a" 0, state.Live)

[<Fact>]
let ``Show inserts after the live item, not at the end`` () =
    let state = apply (Show [ item "c" 1 ]) { twoItems with Live = live "a" 1 }
    Assert.Equal<string list>([ "a"; "c"; "b" ], ids state)
    Assert.Equal(live "c" 0, state.Live)

[<Fact>]
let ``Show with several passages goes live on the first`` () =
    let state = apply (Show [ item "c" 1; item "d" 1 ]) twoItems
    Assert.Equal<string list>([ "a"; "b"; "c"; "d" ], ids state)
    Assert.Equal(live "c" 0, state.Live)

[<Fact>]
let ``Show clears a hidden screen`` () =
    let state = apply (Show [ item "c" 1 ]) { twoItems with Hidden = true }
    Assert.False state.Hidden

[<Fact>]
let ``Enqueue appends without changing the screen`` () =
    let before = { twoItems with Live = live "a" 2 }
    let state = apply (Enqueue [ item "c" 1 ]) before
    Assert.Equal<string list>([ "a"; "b"; "c" ], ids state)
    Assert.Equal(before.Live, state.Live)

[<Fact>]
let ``Adding past the queue limit is rejected`` () =
    let full = { RemoteState.empty with Items = [ for i in 1 .. RemoteState.maxItems -> item (string i) 1 ] }
    Assert.True(Result.isError (RemoteState.apply (Enqueue [ item "x" 1 ]) full))
    Assert.True(Result.isError (RemoteState.apply (Show [ item "x" 1 ]) full))

[<Fact>]
let ``Next steps through verses then into the next item`` () =
    let state = { twoItems with Live = live "a" 0 }
    let s1 = apply Next state
    let s2 = apply Next s1
    let s3 = apply Next s2
    Assert.Equal(live "a" 1, s1.Live)
    Assert.Equal(live "a" 2, s2.Live)
    Assert.Equal(live "b" 0, s3.Live)

[<Fact>]
let ``Next on the last verse of the last item stays put`` () =
    let state = apply Next { twoItems with Live = live "b" 1 }
    Assert.Equal(live "b" 1, state.Live)

[<Fact>]
let ``Next with nothing live starts the queue`` () =
    Assert.Equal(live "a" 0, (apply Next twoItems).Live)
    Assert.Equal(None, (apply Next RemoteState.empty).Live)

[<Fact>]
let ``Previous steps back into the last verse of the previous item`` () =
    Assert.Equal(live "a" 1, (apply Previous { twoItems with Live = live "a" 2 }).Live)
    Assert.Equal(live "a" 2, (apply Previous { twoItems with Live = live "b" 0 }).Live)
    Assert.Equal(live "a" 0, (apply Previous { twoItems with Live = live "a" 0 }).Live)

[<Fact>]
let ``Moving shows the screen again`` () =
    let hidden = { twoItems with Live = live "a" 0; Hidden = true }
    Assert.False (apply Next hidden).Hidden
    Assert.False (apply Previous hidden).Hidden
    Assert.False (apply (GoLive("b", 1)) hidden).Hidden

[<Fact>]
let ``GoLive ignores unknown items and out-of-range verses`` () =
    let state = { twoItems with Live = live "a" 0 }
    Assert.Equal(live "b" 1, (apply (GoLive("b", 1)) state).Live)
    Assert.Equal(state, apply (GoLive("b", 2)) state)
    Assert.Equal(state, apply (GoLive("b", -1)) state)
    Assert.Equal(state, apply (GoLive("missing", 0)) state)

[<Fact>]
let ``Hide removes the live verse without losing it`` () =
    let state = { twoItems with Live = live "a" 1 }
    let hidden = apply (SetHidden true) state
    Assert.Equal(None, RemoteState.onScreen hidden)
    Assert.Equal(RemoteState.liveVerse state, RemoteState.liveVerse hidden)
    Assert.Equal(RemoteState.liveVerse state, RemoteState.onScreen (apply ToggleHidden hidden))

[<Fact>]
let ``Removing the live item clears the screen`` () =
    let state = apply (Remove "a") { twoItems with Live = live "a" 1 }
    Assert.Equal<string list>([ "b" ], ids state)
    Assert.Equal(None, state.Live)

[<Fact>]
let ``Removing another item keeps the live verse`` () =
    let state = apply (Remove "b") { twoItems with Live = live "a" 1 }
    Assert.Equal(live "a" 1, state.Live)

[<Fact>]
let ``Move reorders and clamps at the ends`` () =
    let three = { RemoteState.empty with Items = [ item "a" 1; item "b" 1; item "c" 1 ] }
    Assert.Equal<string list>([ "b"; "a"; "c" ], ids (apply (Move("b", -1)) three))
    Assert.Equal<string list>([ "a"; "c"; "b" ], ids (apply (Move("b", 1)) three))
    Assert.Equal<string list>([ "a"; "b"; "c" ], ids (apply (Move("a", -1)) three))
    Assert.Equal<string list>([ "a"; "b"; "c" ], ids (apply (Move("c", 1)) three))

[<Fact>]
let ``ClearQueue keeps only the item on screen`` () =
    let cleared = apply ClearQueue { twoItems with Live = live "b" 1 }
    Assert.Equal<string list>([ "b" ], ids cleared)
    Assert.Equal(live "b" 1, cleared.Live)
    Assert.Empty((apply ClearQueue twoItems).Items)
