module PhilaSDB.Web.Views.Layout

open Oxpecker.ViewEngine
open PhilaSDB.Web.Domain
open PhilaSDB.Web.Views.Components

let private datastarCdn =
    "https://cdn.jsdelivr.net/gh/starfederation/datastar@main/bundles/datastar.js"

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
            script (async = true, src = "https://www.googletagmanager.com/gtag/js?id=G-MZMXKFJVK9")

            script () {
                raw
                    """
window.dataLayer = window.dataLayer || [];
function gtag(){dataLayer.push(arguments);}
gtag('js', new Date());
gtag('config', 'G-MZMXKFJVK9');
"""
            }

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
            link (
                rel = "stylesheet",
                href = "https://cdn.jsdelivr.net/npm/@picocss/pico@2.1.1/css/pico.min.css",
                integrity = "sha384-L1dWfspMTHU/ApYnFiMz2QID/PlP1xCW9visvBdbEkOLkSSWsP6ZJWhPw6apiXxU",
                crossorigin = "anonymous"
            )
            link (rel = "stylesheet", href = "/css/global.css")
            style () { raw "html, body { margin: 0; width: 100%; height: 100%; }" }
            script (type' = "module", src = datastarCdn)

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
