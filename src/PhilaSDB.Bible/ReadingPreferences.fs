module PhilaSDB.Bible.ReadingPreferences

open Microsoft.AspNetCore.Http

type Preferences = {
    Theme: string
    TextSize: string
    ReturnUrl: string
}

let themes = [ "light", "Light"; "dark", "Dark"; "parchment", "Parchment" ]
let textSizes = [ "standard", "Standard (100%)"; "large", "Large (125%)"; "extra-large", "Extra large (150%)" ]

let private validated options fallback value =
    if options |> List.exists (fun (key, _) -> key = value) then value else fallback

let validateTheme = validated themes "light"
let validateTextSize = validated textSizes "standard"

let fromRequest (request: HttpRequest) = {
    Theme = validateTheme request.Cookies.["bible-theme"]
    TextSize = validateTextSize request.Cookies.["bible-text-size"]
    ReturnUrl = $"{request.PathBase}{request.Path}{request.QueryString}"
}
