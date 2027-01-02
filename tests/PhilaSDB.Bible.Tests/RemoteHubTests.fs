module PhilaSDB.Bible.Tests.RemoteHubTests

open System
open System.Threading.Tasks
open Xunit
open PhilaSDB.Bible.Remote
open PhilaSDB.Bible.Tests.TestData

let private newHub (db: TempDatabase) =
    let store = RemoteStore(db.ConnectionString)
    store.Initialize()
    new RemoteHub(store, TimeProvider.System)

let private hasNotification (subscription: Subscription) =
    let mutable value = ()
    subscription.Reader.TryRead(&value)

[<Fact>]
let ``Applying a command saves it and notifies every subscriber of that session`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)
        let other = hub.Store.Create(DisplayOptions.defaults, hub.Now)
        use! display = hub.Subscribe session.Id
        use! controller = hub.Subscribe session.Id
        use! unrelated = hub.Subscribe other.Id

        let! result = hub.Apply(session.Id, Show [ item "a" 2 ])

        Assert.True(Result.isOk result)
        Assert.Equal(live "a" 0, (hub.Store.TryFindById session.Id).Value.State.Live)
        // Streams are notified before the caller's reply completes
        Assert.True(hasNotification display)
        Assert.True(hasNotification controller)
        Assert.False(hasNotification unrelated)
    }

[<Fact>]
let ``Rejected commands change nothing and notify no one`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)
        let full = [ for i in 1 .. RemoteState.maxItems -> item (string i) 1 ]
        let! _ = hub.Apply(session.Id, Enqueue full)
        use! subscription = hub.Subscribe session.Id

        let! result = hub.Apply(session.Id, Enqueue [ item "x" 1 ])

        Assert.True(Result.isError result)
        Assert.Equal(RemoteState.maxItems, (hub.Store.TryFindById session.Id).Value.State.Items.Length)
        Assert.False(hasNotification subscription)
    }

[<Fact>]
let ``A change that throws faults its caller but the hub keeps working`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)

        let! ex = Assert.ThrowsAsync<InvalidOperationException>(fun () ->
            hub.Update(session.Id, fun _ -> raise (InvalidOperationException "boom")) :> Task)

        Assert.Equal("boom", ex.Message)
        let! result = hub.Apply(session.Id, Enqueue [ item "a" 1 ])
        Assert.True(Result.isOk result)
    }

[<Fact>]
let ``Notifications coalesce so a slow stream renders once`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)
        use! subscription = hub.Subscribe session.Id

        for _ in 1 .. 5 do
            let! _ = hub.Apply(session.Id, ToggleHidden)
            ()

        Assert.True(hasNotification subscription)
        Assert.False(hasNotification subscription)
    }

[<Fact>]
let ``Disposing a subscription unsubscribes it`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let! subscription = hub.Subscribe 1L
        let! before = hub.SubscriberCount 1L

        (subscription :> IDisposable).Dispose()
        // The agent handles messages in order, so the count reflects the unsubscribe
        let! after = hub.SubscriberCount 1L

        Assert.Equal(1, before)
        Assert.Equal(0, after)
    }

[<Fact>]
let ``Concurrent commands are all applied`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)

        let! _ =
            [| for i in 1 .. 20 -> hub.Apply(session.Id, Enqueue [ item (string i) 1 ]) |]
            |> Task.WhenAll

        Assert.Equal(20, (hub.Store.TryFindById session.Id).Value.State.Items.Length)
    }

[<Fact>]
let ``Rotating access notifies streams so revoked controllers can close`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)
        use! subscription = hub.Subscribe session.Id

        let! rotated = hub.RotateAccess session.Id

        Assert.True(hasNotification subscription)
        Assert.NotEqual<string>(session.ControlToken, rotated.Value.ControlToken)
    }

[<Fact>]
let ``Deleting a session notifies its streams so they can close`` () =
    task {
        use db = new TempDatabase()
        use hub = newHub db
        let session = hub.Store.Create(DisplayOptions.defaults, hub.Now)
        use! subscription = hub.Subscribe session.Id

        do! hub.Delete session.Id

        Assert.True(hasNotification subscription)
        Assert.Equal(None, hub.Store.TryFindById session.Id)
    }
