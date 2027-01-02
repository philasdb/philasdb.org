module PhilaSDB.Bible.EndToEnd.RemoteDisplayTests

open System
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Text.RegularExpressions
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Playwright
open Xunit
open PhilaSDB.Bible
open PhilaSDB.Bible.EndToEnd.BibleApp

let private expect (locator: ILocator) = Assertions.Expect(locator)

let private acceptDialogs (page: IPage) =
    page.Dialog.Add(fun dialog -> dialog.AcceptAsync() |> ignore)

/// Wait for a navigation to reach its URL, not for the page's load event. Host pages embed the live display
/// in an iframe and `load` waits for that too, which can stall on a busy CI runner; each wait is followed
/// by an action or assertion that waits for the content the test actually needs.
let private untilCommit = PageWaitForURLOptions(WaitUntil = WaitUntilState.Commit)

/// A host page, the OBS display and a phone joined by code, each in its own browser context
type private Rig = { Host: IPage; Display: IPage; Phone: IPage; Code: string }

[<Collection("app")>]
type RemoteDisplayTests(app: BibleAppFixture) =

    let newPage (viewport: ViewportSize) =
        task {
            let! context = app.Browser.NewContextAsync(BrowserNewContextOptions(ViewportSize = viewport))
            return! context.NewPageAsync()
        }

    let desktop () = newPage (ViewportSize(Width = 1100, Height = 900))
    let phoneSized () = newPage (ViewportSize(Width = 390, Height = 844))

    /// Create a display from /remote and land on its host page
    let createDisplay (host: IPage) =
        task {
            let! _ = host.GotoAsync(app.BaseUrl + "/remote")
            do! host.ClickAsync("button.primary-button")
            do! host.WaitForURLAsync(Regex "/remote/host/", untilCommit)
            do! expect(host.Locator(".connection-status.is-online")).ToBeVisibleAsync()
        }

    let joinByCode (phone: IPage) (code: string) =
        task {
            let! _ = phone.GotoAsync(app.BaseUrl + "/remote/join")
            do! phone.FillAsync("#join-code", code)
            do! phone.ClickAsync(".join-form button")
            do! phone.WaitForURLAsync(Regex "/remote/control/", untilCommit)
            do! expect(phone.Locator(".connection-status.is-online")).ToBeVisibleAsync()
        }

    let rig () =
        task {
            let! host = desktop ()
            do! createDisplay host
            let! code = host.TextContentAsync(".pair-code")
            let! displayUrl = host.InputValueAsync("#display-url")
            let! display = newPage (ViewportSize(Width = 1280, Height = 720))
            let! _ = display.GotoAsync(displayUrl)
            let! phone = phoneSized ()
            // Codes are case-insensitive
            do! joinByCode phone (code.Trim().ToLowerInvariant())
            return { Host = host; Display = display; Phone = phone; Code = code.Trim() }
        }

    let showOnPhone (phone: IPage) (text: string) =
        task {
            do! phone.FillAsync("#q", text)
            do! phone.ClickAsync(".remote-lookup button[type=submit]")
        }

    [<Fact>]
    member _.``The setup page previews the chosen style before a display exists``() =
        task {
            let! page = desktop ()
            let! _ = page.GotoAsync(app.BaseUrl + "/remote")
            let! _ = page.SelectOptionAsync("#opt-theme", "light")
            do! expect(page.Locator("#display-preview iframe")).ToHaveAttributeAsync("src", Regex "theme=light")
            let! _ = page.SelectOptionAsync("#opt-position", "top")
            do! expect(page.Locator("#display-preview iframe")).ToHaveAttributeAsync("src", Regex "position=top")
        }

    [<Fact>]
    member _.``Pages link their CSS and JS by content version``() =
        task {
            let! page = desktop ()
            let! response = page.GotoAsync(app.BaseUrl + "/remote")
            Assert.True(response.Ok)
            let! href = page.Locator("link[href*='/remote.css']").GetAttributeAsync("href")
            Assert.Matches(Regex @"^/remote\.css\?v=[0-9a-f]{12}$", href)
            let! css = page.APIRequest.GetAsync(app.BaseUrl + href)
            Assert.Contains("immutable", css.Headers.["cache-control"])
        }

    [<Fact>]
    member _.``Filling the screen turns off the position choice``() =
        task {
            let! page = desktop ()
            let! _ = page.GotoAsync(app.BaseUrl + "/remote")
            do! expect(page.Locator("#opt-position")).ToBeEnabledAsync()
            let! _ = page.SelectOptionAsync("#opt-size", "fill")
            do! expect(page.Locator("#opt-position")).ToBeDisabledAsync()
            do! expect(page.Locator("#display-preview iframe")).ToHaveAttributeAsync("src", Regex "size=fill")
        }

    [<Fact>]
    member _.``A filled screen fits long verses and enlarges short ones``() =
        task {
            let! r = rig ()
            let! displayUrl = r.Host.InputValueAsync("#display-url")
            let fillUrl = Regex.Replace(displayUrl, "size=[a-z-]+", "size=fill")

            // A 16:9 TV and a 4:3 projector
            for width, height in [ 1920, 1080; 1024, 768 ] do
                let! screen = newPage (ViewportSize(Width = width, Height = height))
                let! _ = screen.GotoAsync(fillUrl)

                // Solid black behind the text so a projector browser doesn't show a white page
                let! background = screen.EvaluateAsync<string>("getComputedStyle(document.documentElement).backgroundColor")
                Assert.Equal("rgb(0, 0, 0)", background)

                // The longest verse in the Bible stays entirely on screen
                do! showOnPhone r.Phone "Esther 8:9"
                do! expect(screen.Locator("#verse-Esth-8-9")).ToBeVisibleAsync()
                let! fits = screen.EvaluateAsync<bool>("""(() => {
                    const box = document.querySelector('fit-text'), verse = box.firstElementChild;
                    const rect = verse.getBoundingClientRect();
                    return verse.scrollHeight <= box.clientHeight && rect.bottom <= innerHeight && rect.right <= innerWidth;
                })()""")
                Assert.True(fits, $"Esther 8:9 overflows at {width}x{height}")

                // A short verse gets bigger text than the largest fixed size (4.8vw)
                do! showOnPhone r.Phone "John 11:35"
                do! expect(screen.Locator("#verse-John-11-35")).ToBeVisibleAsync()
                let! fontSize = screen.EvaluateAsync<float>("parseFloat(getComputedStyle(document.querySelector('.overlay')).fontSize)")
                Assert.True(fontSize > float width * 0.048, $"John 11:35 is only {fontSize}px at {width}x{height}")
        }

    [<Fact>]
    member _.``A phone shows a typed passage on the display and steps through it``() =
        task {
            let! r = rig ()

            do! r.Phone.FillAsync("#q", "Ps 23")
            do! expect(r.Phone.Locator("#remote-results .result-card strong")).ToHaveTextAsync("Psalms 23")
            do! r.Phone.ClickAsync(".remote-lookup button[type=submit]")

            do! expect(r.Display.Locator("#verse-Ps-23-1")).ToBeVisibleAsync()
            do! expect(r.Host.Locator("#remote-live .live-ref")).ToHaveTextAsync("Psalms 23:1")
            do! expect(r.Phone.Locator("#q")).ToHaveValueAsync("")

            do! r.Phone.ClickAsync(".next-button")
            do! expect(r.Display.Locator("#verse-Ps-23-2")).ToBeVisibleAsync()

            do! r.Phone.ClickAsync(".verse-chip >> text='5'")
            do! expect(r.Display.Locator("#verse-Ps-23-5")).ToBeVisibleAsync()

            // Prev is the first transport button
            do! r.Phone.Locator(".transport-button").First.ClickAsync()
            do! expect(r.Display.Locator("#verse-Ps-23-4")).ToBeVisibleAsync()
        }

    [<Fact>]
    member _.``Hide takes the verse off the display and show brings it back``() =
        task {
            let! r = rig ()
            do! showOnPhone r.Phone "John 3:16"
            do! expect(r.Display.Locator("#verse-John-3-16")).ToBeVisibleAsync()

            do! r.Phone.ClickAsync(".visibility-button >> text='Hide'")
            do! expect(r.Display.Locator("#display .overlay")).ToHaveCountAsync(0)
            do! expect(r.Host.Locator(".badge-hidden")).ToBeVisibleAsync()

            do! r.Phone.ClickAsync(".visibility-button.is-hidden >> text='Show'")
            do! expect(r.Display.Locator("#verse-John-3-16")).ToBeVisibleAsync()
        }

    [<Fact>]
    member _.``The host can hide the setup and keep just the controls``() =
        task {
            let! r = rig ()
            do! expect(r.Host.Locator("#host-setup-pairing")).ToBeVisibleAsync()
            do! expect(r.Host.Locator(".setup-toggle")).ToHaveAttributeAsync("aria-expanded", "true")

            do! r.Host.ClickAsync(".setup-toggle")
            do! expect(r.Host.Locator(".setup-toggle")).ToHaveAttributeAsync("aria-expanded", "false")
            do! expect(r.Host.Locator("#host-setup-obs")).ToBeHiddenAsync()
            do! expect(r.Host.Locator("#host-setup-pairing")).ToBeHiddenAsync()
            do! expect(r.Host.Locator(".remote-controller")).ToBeVisibleAsync()

            // The choice survives a reload
            let! _ = r.Host.ReloadAsync(PageReloadOptions(WaitUntil = WaitUntilState.Commit))
            do! expect(r.Host.Locator("#host-setup-pairing")).ToBeHiddenAsync()
            do! expect(r.Host.Locator(".setup-toggle")).ToHaveAttributeAsync("aria-expanded", "false")

            do! r.Host.ClickAsync(".setup-toggle")
            do! expect(r.Host.Locator(".setup-toggle")).ToHaveAttributeAsync("aria-expanded", "true")
            do! expect(r.Host.Locator("#host-setup-pairing")).ToBeVisibleAsync()
        }

    [<Fact>]
    member _.``A search result can be queued and reached with a clicker from the host``() =
        task {
            let! r = rig ()
            do! showOnPhone r.Phone "John 3:16-17"
            do! expect(r.Display.Locator("#verse-John-3-16")).ToBeVisibleAsync()

            do! r.Phone.FillAsync("#q", "good shepherd")
            let firstResult = r.Phone.Locator("#remote-results .result-row").First
            let! reference = firstResult.Locator("strong").TextContentAsync()
            do! firstResult.Locator(".result-queue").ClickAsync()
            do! expect(r.Phone.Locator("#remote-queue .queue-item").Nth(1)).ToContainTextAsync(reference)
            // Queuing a search result keeps the search so more can be picked
            do! expect(r.Phone.Locator("#q")).ToHaveValueAsync("good shepherd")

            // Page Down is what most presentation clickers send
            do! r.Host.Keyboard.PressAsync("PageDown")
            do! expect(r.Display.Locator("#verse-John-3-17")).ToBeVisibleAsync()
            do! r.Host.Keyboard.PressAsync("PageDown")
            do! expect(r.Display.Locator(".overlay-ref")).ToContainTextAsync(reference)

            do! r.Host.Keyboard.PressAsync("b")
            do! expect(r.Display.Locator("#display .overlay")).ToHaveCountAsync(0)
        }

    [<Fact>]
    member _.``A misspelled book shows a suggestion instead of changing the screen``() =
        task {
            let! r = rig ()
            do! showOnPhone r.Phone "Hezekiah 4:2"
            do! expect(r.Phone.Locator("#control-message .form-error")).ToContainTextAsync("Ezekiel 4:2")
            do! expect(r.Display.Locator("#display .overlay")).ToHaveCountAsync(0)
        }

    [<Fact>]
    member _.``Resetting access disconnects controllers and the old code stops working``() =
        task {
            let! r = rig ()
            acceptDialogs r.Host
            do! r.Host.ClickAsync("form.inline-form button")
            do! expect(r.Phone.Locator(".remote-revoked")).ToBeVisibleAsync()
            do! expect(r.Host.Locator(".pair-code")).Not.ToHaveTextAsync(r.Code)

            let! other = phoneSized ()
            let! _ = other.GotoAsync(app.BaseUrl + "/remote/join")
            do! other.FillAsync("#join-code", r.Code)
            do! other.ClickAsync(".join-form button")
            do! expect(other.Locator(".form-error")).ToBeVisibleAsync()
        }

    [<Fact>]
    member _.``Host style changes update the OBS URL and are remembered``() =
        task {
            let! host = desktop ()
            do! createDisplay host
            let! _ = host.SelectOptionAsync("#opt-position", "top")
            do! expect(host.Locator("#display-url")).ToHaveValueAsync(Regex "position=top")
            do! host.UncheckAsync("input[name=ref]")
            do! expect(host.Locator("#display-url")).ToHaveValueAsync(Regex "ref=0")

            let! _ = host.ReloadAsync()
            do! expect(host.Locator("#opt-position")).ToHaveValueAsync("top")
            do! expect(host.Locator("input[name=ref]")).Not.ToBeCheckedAsync()
        }

    [<Fact>]
    member _.``Deleting a display disconnects controllers and the browser forgets it``() =
        task {
            let! r = rig ()
            let! _ = r.Host.GotoAsync(app.BaseUrl + "/remote")
            do! r.Host.ClickAsync("a.button-link >> text='Open it'")
            do! r.Host.WaitForURLAsync(Regex "/remote/host/", untilCommit)

            acceptDialogs r.Host
            do! r.Host.ClickAsync(".remote-danger summary")
            do! r.Host.ClickAsync(".danger-button")
            do! r.Host.WaitForURLAsync(app.BaseUrl + "/remote", untilCommit)

            do! expect(r.Phone.Locator(".remote-revoked")).ToBeVisibleAsync()
            do! expect(r.Host.Locator("a.button-link >> text='Open it'")).ToHaveCountAsync(0)
        }

    [<Fact>]
    member _.``SSE streams are Brotli-compressed and still deliver each event immediately``() =
        task {
            let store = app.Services.GetRequiredService<Remote.RemoteStore>()
            let session = store.Create(Remote.DisplayOptions.defaults, DateTimeOffset.UtcNow)
            use client = new HttpClient(BaseAddress = Uri app.BaseUrl)
            use request = new HttpRequestMessage(HttpMethod.Get, $"/remote/display/{session.DisplayToken}/stream")
            request.Headers.AcceptEncoding.ParseAdd("br")

            use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            Assert.Contains("br", response.Content.Headers.ContentEncoding)

            // The stream stays open, so reading the first event only succeeds if it was flushed through the compressor
            use! body = response.Content.ReadAsStreamAsync()
            use reader = new StreamReader(new BrotliStream(body, CompressionMode.Decompress))
            let! firstLine = reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 5.0)
            Assert.Equal("event: datastar-patch-elements", firstLine)
        }

[<Collection("app")>]
type ExistingSiteTests(app: BibleAppFixture) =

    [<Fact>]
    member _.``Live search and infinite scroll still work with the vendored Datastar``() =
        task {
            let! page = app.Browser.NewPageAsync()
            let! _ = page.GotoAsync(app.BaseUrl + "/")
            do! page.FillAsync("#q", "John 3:16")
            do! expect(page.Locator("#results .passage h2")).ToContainTextAsync("John 3:16")

            do! page.FillAsync("#q", "grace")
            do! expect(page.Locator(".search-result")).ToHaveCountAsync(20)
            do! page.Locator("#search-sentinel").ScrollIntoViewIfNeededAsync()
            do! expect(page.Locator(".search-result")).ToHaveCountAsync(40)
        }

    [<Fact>]
    member _.``Settings links to the remote display``() =
        task {
            let! page = app.Browser.NewPageAsync()
            let! _ = page.GotoAsync(app.BaseUrl + "/John/3")
            do! page.ClickAsync("header a.settings-link")
            do! page.ClickAsync("a.remote-link")
            do! expect(page.Locator("h1")).ToHaveTextAsync("Remote display")
            do! page.ClickAsync("header a.home-link")
            do! Assertions.Expect(page).ToHaveURLAsync(app.BaseUrl + "/")
        }

    [<Fact>]
    member _.``Appearance changes apply at once and are remembered``() =
        task {
            let! context = app.Browser.NewContextAsync()
            let! page = context.NewPageAsync()
            let! _ = page.GotoAsync(app.BaseUrl + "/John/3")
            do! expect(page.Locator("#appearance-panel")).ToBeHiddenAsync()

            do! page.ClickAsync("header .appearance-toggle")
            do! expect(page.Locator("#appearance-panel")).ToBeVisibleAsync()
            let saved = page.WaitForResponseAsync(fun (r: IResponse) -> r.Url.EndsWith "/preferences")
            let! _ = page.SelectOptionAsync("#theme", "dark")
            let! response = saved
            Assert.Equal(204, response.Status)
            do! expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "dark")
            do! Assertions.Expect(page).ToHaveURLAsync(app.BaseUrl + "/John/3")

            let! _ = page.ReloadAsync()
            do! expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "dark")
            do! expect(page.Locator("#appearance-panel")).ToBeHiddenAsync()
        }
