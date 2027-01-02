module PhilaSDB.Bible.Tests.RemoteStoreTests

open System
open Xunit
open PhilaSDB.Bible.Remote
open PhilaSDB.Bible.Tests.TestData

let private now = DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero)

let private newStore (db: TempDatabase) =
    let store = RemoteStore(db.ConnectionString)
    store.Initialize()
    store

[<Fact>]
let ``A created session can be found by each of its tokens`` () =
    use db = new TempDatabase()
    let store = newStore db
    let session = store.Create(DisplayOptions.defaults, now)

    for kind, token in [ HostToken, session.HostToken; DisplayToken, session.DisplayToken; ControlToken, session.ControlToken; PairCode, session.PairCode ] do
        Assert.Equal(Some session.Id, store.TryFind(kind, token) |> Option.map _.Id)

    // Tokens are not interchangeable
    Assert.Equal(None, store.TryFind(ControlToken, session.HostToken))
    Assert.Equal(None, store.TryFind(HostToken, ""))

[<Fact>]
let ``State and display options survive a save and reload`` () =
    use db = new TempDatabase()
    let store = newStore db
    let session = store.Create(DisplayOptions.defaults, now)
    let state = { Items = [ item "a" 2; item "b" 1 ]; Live = live "a" 1; Hidden = true }
    let display = DisplayOptions.create "top" "large" "clear" "left" false
    store.Save { session with State = state; Display = display }

    let reloaded = (store.TryFindById session.Id).Value
    Assert.Equal(state, reloaded.State)
    Assert.Equal(display, reloaded.Display)

[<Fact>]
let ``Rotating access invalidates the old code and controller link only`` () =
    use db = new TempDatabase()
    let store = newStore db
    let session = store.Create(DisplayOptions.defaults, now)
    let rotated = store.RotateAccess session

    Assert.NotEqual<string>(session.ControlToken, rotated.ControlToken)
    Assert.Equal(None, store.TryFind(ControlToken, session.ControlToken))
    Assert.Equal(Some session.Id, store.TryFind(ControlToken, rotated.ControlToken) |> Option.map _.Id)
    Assert.Equal(Some session.Id, store.TryFind(DisplayToken, session.DisplayToken) |> Option.map _.Id)
    Assert.Equal(Some session.Id, store.TryFind(HostToken, session.HostToken) |> Option.map _.Id)

[<Fact>]
let ``Idle sessions are deleted and recently used ones kept`` () =
    use db = new TempDatabase()
    let store = newStore db
    let old = store.Create(DisplayOptions.defaults, now.AddDays -40.0)
    let touched = store.Create(DisplayOptions.defaults, now.AddDays -40.0)
    let fresh = store.Create(DisplayOptions.defaults, now)
    store.Touch(touched.Id, now.AddDays -1.0)

    Assert.Equal(1, store.DeleteIdleSince(now.AddDays -30.0))
    Assert.Equal(None, store.TryFindById old.Id)
    Assert.True((store.TryFindById touched.Id).IsSome)
    Assert.True((store.TryFindById fresh.Id).IsSome)
