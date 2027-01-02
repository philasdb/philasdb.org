module PhilaSDB.Web.Views.Layout

open System.IO
open System.Reflection
open Oxpecker.ViewEngine
open PhilaSDB.Web.Domain
open PhilaSDB.Web.Views.Components

let private inlineCss =
    let baseCss = "html, body { margin: 0; width: 100%; height: 100%; }"
    let asm = Assembly.GetExecutingAssembly()

    match asm.GetManifestResourceStream("PhilaSDB.Web.global.css") with
    | null -> baseCss
    | stream ->
        use reader = new StreamReader(stream)
        baseCss + "\n" + reader.ReadToEnd()

let mainLayout
    (pageTitle: string)
    (canonical: string)
    (description: string)
    (status: LivestreamStatus)
    (isLivestreamPage: bool)
    (extraHead: HtmlElement list)
    (content: HtmlElement)
    =
    let normalizedCanonical = canonical.TrimStart('/')
    let canonicalUrl =
        if System.String.IsNullOrEmpty(normalizedCanonical) then
            "https://philasdb.org/"
        else
            $"https://philasdb.org/{normalizedCanonical}"

    let fullTitle = $"{pageTitle} | Philadelphia Seventh Day Baptist Church"

    html(lang = "en").attr("data-theme", "light") {
        head () {
            meta (charset = "UTF-8")
            meta (name = "viewport", content = "width=device-width, initial-scale=1")
            meta (name = "color-scheme", content = "light dark")
            meta (name = "description", content = description)
            meta(content = "website").attr("property", "og:type")
            meta(content = fullTitle).attr("property", "og:title")
            meta(content = description).attr("property", "og:description")
            meta(content = canonicalUrl).attr("property", "og:url")
            meta (name = "author", content = "Philadelphia Seventh Day Baptist Church")
            meta (
                name = "keywords",
                content =
                    "Philadelphia Seventh Day Baptist Church, SDB, Sabbath worship, Mt. Airy, Saturday worship, Bible study, Philadelphia church, Christian, seventh day baptist"
            )
            link (rel = "canonical", href = canonicalUrl)
            link (rel = "icon", type' = "image/x-icon", href = "/favicon.ico")
            link (rel = "stylesheet", href = "/css/pico.min.css?v=2.1.1")
            style () { raw inlineCss }

            if isLivestreamPage then
                script (type' = "module", src = "/js/datastar.js?v=1.0.5")

            script () {
                raw
                    """
window.dataLayer = window.dataLayer || [];
function gtag(){dataLayer.push(arguments);}
gtag('js', new Date());
gtag('config', 'G-MZMXKFJVK9');
function loadGtag() {
  var s = document.createElement('script');
  s.async = true;
  s.src = 'https://www.googletagmanager.com/gtag/js?id=G-MZMXKFJVK9';
  document.head.appendChild(s);
}
if (document.readyState === 'complete') {
  loadGtag();
} else {
  window.addEventListener('load', loadGtag, { once: true });
}
"""
            }

            for el in extraHead do
                el

            title () { fullTitle }
        }

        body () {
            headerView status isLivestreamPage

            main (class' = "container", style = "margin-top: 80px;") { content }

            footerView ()
        }
    }
