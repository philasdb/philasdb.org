module PhilaSDB.Web.Views.Pages

open System.Globalization
open System.Text.Json
open Oxpecker.ViewEngine
open PhilaSDB.Web.Domain
open PhilaSDB.Web.SermonService
open PhilaSDB.Web.Views.Components
open PhilaSDB.Web.Views.Layout

let private defaultDescription = "Philadelphia Seventh Day Baptist Church"

let homePage (status: LivestreamStatus) =
    let content =
        Fragment() {
            section (id = "welcome") {
                h1 () { "WELCOME" }

                p () {
                    "Welcome to Philadelphia Seventh Day Baptist Church! We're a Bible-centered "
                    a (href = "https://www.seventhdaybaptist.org/", target = "_blank", rel = "noopener noreferrer") {
                        "Seventh Day Baptist"
                    }
                    " church in the Mt. Airy neighborhood of Philadelphia. We invite you to worship with us and join us for fellowship."
                }
            }

            section (id = "hero") {
                div (style = "position: relative; width: 100%; height: auto; aspect-ratio: 16/9;") {
                    img(
                        src = "/images/cover_image.webp?v=1",
                        alt = "Philadelphia Seventh Day Baptist Church",
                        width = 925,
                        height = 520,
                        style = "width: 100%; height: 100%; object-fit: cover;",
                        loading = "eager"
                    )
                        .attr("srcset", "/images/cover_image-640.webp?v=1 640w, /images/cover_image.webp?v=1 925w")
                        .attr("sizes", "(max-width: 768px) calc(100vw - 2rem), 925px")
                        .attr("fetchpriority", "high")
                }

                blockquote () {
                    div () {
                        i () {
                            sup () { strong () { "8" } }
                            " Remember the sabbath day, to keep it holy. "
                            strong () { "- Exodus 20:8" }
                        }
                    }
                }
            }

            section (id = "pastor") {
                h2 () { "PASTOR KENROY CRUICKSHANK" }

                div (class' = "pastor-info") {
                    div (class' = "pastor-bio") {
                        blockquote () {
                            img(
                                src = "/images/pastor.webp?v=1",
                                alt = "Pastor",
                                width = 180,
                                height = 180,
                                loading = "lazy"
                            )
                                .attr("decoding", "async")

                            p () {
                                i () {
                                    "\"When I look back to over 35 years ago, it seems like only yesterday that I got off the plane and I was met by my wife Mauleen. As I arrived in Ambler, it was as if I was in a strange world. I could not understand the people and they could not understand me. However, I believed deep in my heart that I was called to start a Seventh Day Baptist Church in this area. The ministry is part of me and the conviction was deep in my spirit. Over the years, the Lord has blessed me with two children and a church. I accept the challenge to seek out new opportunities and ways of leading others to Christ in and around Philadelphia. As pastor, I invite you to come and worship with us. - "
                                    b () { "Pastor Kenroy Cruickshank" }
                                }
                            }
                        }
                    }
                }
            }

            section (id = "services") {
                h2 () { "SERVICES" }
                a (href = "/bulletin") { "Latest Bulletin" }

                div (class' = "grid") {
                    div () {
                        table () {
                            thead () { tr () { th () { "Sabbath (Saturday)" } } }

                            tbody () {
                                tr () {
                                    td () {
                                        "Sabbath School "
                                        b () { "@ 11:00AM" }
                                    }
                                }

                                tr () { td () { "Praise & Worship" } }
                                tr () { td () { "Divine Worship" } }
                                tr () { td () { "Lunch" } }
                                tr () { td () { "Vespers" } }
                            }
                        }
                    }

                    div () {
                        table () {
                            thead () { tr () { th () { "Additional Services" } } }

                            tbody () {
                                tr () {
                                    td () {
                                        div () { "Prayer & Bible Study" }
                                        div () { b () { "Wednesdays, 6-7:30PM" } }
                                    }
                                }

                                tr () {
                                    td () {
                                        div () { "Prayer Meeting" }
                                        div () { b () { "First Monday of the Month @ 7:00PM on Zoom" } }
                                    }
                                }

                                tr () {
                                    td () {
                                        div () { "Women's Meeting" }
                                        div () { b () { "Every Monday @ 7:00PM on Zoom (Except for the first Monday of the month)" } }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            section (id = "location") {
                h2 () { "VISIT US" }

                p () {
                    "We are located at the corner of Gorgas and Ardleigh St in Mt. Airy, Philadelphia a few blocks away from Stenton Avenue and a short walk away from the Stenton Station on the Chestnut Hill East Line. Our services start at "
                    strong () { "11:00 AM" }
                    ", beginning with Sabbath School on Saturdays."
                }

                address () {
                    div () { "6841 Ardleigh St" }
                    div () { "Philadelphia, PA 19119" }
                    div () { a (href = "tel:+12673352987") { "(267) 335-2987" } }
                    div () { a (href = "mailto:philasdb@gmail.com") { "philasdb@gmail.com" } }
                }

                div (id = "location-map", class' = "map-facade") {
                    div (class' = "map-facade-card") {
                        raw
                            """<svg class="map-facade-pin" viewBox="0 0 24 24" width="36" height="36" fill="currentColor" aria-hidden="true"><path d="M12 2C8.13 2 5 5.13 5 9c0 5.25 7 13 7 13s7-7.75 7-13c0-3.87-3.13-7-7-7zm0 9.5a2.5 2.5 0 1 1 0-5 2.5 2.5 0 0 1 0 5z"/></svg>"""

                        p (class' = "map-facade-title") {
                            strong () { "Philadelphia Seventh Day Baptist Church" }
                        }

                        p (class' = "map-facade-address") { "6841 Ardleigh St, Philadelphia, PA 19119" }

                        div (class' = "map-facade-actions") {
                            button (type' = "button", id = "load-map-btn") { "Load Interactive Map" }

                            a(
                                href = "https://www.google.com/maps/place/?q=place_id:ChIJx2YWY5W5xokRrhQ-T3jbglk",
                                target = "_blank",
                                rel = "noopener noreferrer",
                                class' = "secondary outline"
                            )
                                .attr("role", "button") {
                                "Open in Google Maps"
                            }
                        }
                    }
                }

                script () {
                    raw
                        """
(function () {
  var btn = document.getElementById("load-map-btn");
  var container = document.getElementById("location-map");
  if (!btn || !container) return;
  btn.addEventListener("click", function () {
    var iframe = document.createElement("iframe");
    iframe.title = "Philadelphia Seventh Day Baptist Church Location";
    iframe.style.cssText = "width: 100%; height: 450px; border: 0; display: block;";
    iframe.allowFullscreen = true;
    iframe.referrerPolicy = "no-referrer-when-downgrade";
    iframe.src = "https://www.google.com/maps/embed/v1/place?q=place_id:ChIJx2YWY5W5xokRrhQ-T3jbglk&key=AIzaSyCmUq3PwmL4LFtfQABxKIbAl-4yxgn4J8M";
    container.replaceChildren(iframe);
    container.classList.add("map-facade-loaded");
  });
})();
"""
                }
            }
        }

    let extraHead: HtmlElement list =
        [ link(rel = "preload")
              .attr("as", "image")
              .attr("imagesrcset", "/images/cover_image-640.webp?v=1 640w, /images/cover_image.webp?v=1 925w")
              .attr("imagesizes", "(max-width: 768px) calc(100vw - 2rem), 925px")
              .attr("fetchpriority", "high")
          :> HtmlElement ]

    mainLayout "Home" "" defaultDescription status false extraHead content

let aboutPage (status: LivestreamStatus) =
    let content =
        Fragment() {
            breadcrumb [ "Home", Some "/"; "About", None ]

            section (id = "beliefs") {
                h1 () { "OUR BELIEFS" }

                p () {
                    "At Philadelphia Seventh Day Baptist Church we consider liberty of thought under the guidance of the Holy Spirit to be essential to Christian belief and practice. Therefore we encourage the unhindered study and open discussion of Scripture. We uphold the individual's freedom of conscience in seeking to determine and obey the will of God. The following statement is not intended to be exhaustive, but is an expression of our common belief, which is derived from our understanding of scripture:"
                }

                blockquote () {
                    div () {
                        i () {
                            sup () { "17" }
                            " Now the Lord is that Spirit: and where the Spirit of the Lord is, there is liberty. "
                            sup () { "18" }
                            " But we all, with open face beholding as in a glass the glory of the Lord, are changed into the same image from glory to glory, even as by the Spirit of the Lord. "
                            strong () { "- 2 Corinthians 3:17-18" }
                        }
                    }

                    div () {
                        i () {
                            sup () { "15" }
                            " Study to shew thyself approved unto God, a workman that needeth not to be ashamed, rightly dividing the word of truth. "
                            strong () { "- 2 Timothy 2:15" }
                        }
                    }
                }

                h3 () { "MORE" }

                div () {
                    a (
                        href = "https://www.seventhdaybaptist.org/statement-of-belief/",
                        target = "_blank",
                        rel = "noopener noreferrer"
                    ) {
                        "Statement of Belief"
                    }
                }

                div () {
                    a (
                        href = "https://www.seventhdaybaptist.org/salvation/",
                        target = "_blank",
                        rel = "noopener noreferrer"
                    ) {
                        "Salvation"
                    }
                }

                div () {
                    a (
                        href = "https://www.seventhdaybaptist.org/sabbath/",
                        target = "_blank",
                        rel = "noopener noreferrer"
                    ) {
                        "Sabbath"
                    }
                }
            }
        }

    mainLayout "About" "about" defaultDescription status false [] content

let givingPage (status: LivestreamStatus) =
    let content =
        Fragment() {
            breadcrumb [ "Home", Some "/"; "Giving", None ]
            h1 (style = "text-align: center;") { "GIVING" }

            p (style = "text-align: center; font-size: 1.2em;") {
                "Thank you for your generosity! Your contributions help us to continue our mission and serve our community."
            }

            hr ()

            div (class' = "grid") {
                div (id = "giving-tithely") {
                    h3 () { "Tithe.ly" }

                    button(
                        class' = "tithely-give-button",
                        style =
                            "background-color: #00DB72; font-family: inherit; font-weight: bold; font-size: 19px; padding: 15px 70px; border-radius: 4px; cursor: pointer; background-image: none; color: white; text-shadow: none; display: inline-block; float: none; border: none;"
                    )
                        .attr("data-form", "6620135f-5d42-11ee-90fc-1260ab546d11") {
                        "Give"
                    }

                    script (src = "https://static.tithely.com/give/give.js", defer = true)
                }

                div (id = "giving-cashapp") {
                    h3 () { "Cash App" }

                    div () {
                        a (href = "https://cash.app/$philasdb", target = "_blank", rel = "noopener noreferrer") {
                            "$PhilaSDB"
                        }
                    }

                    a (href = "https://cash.app/$philasdb", target = "_blank", rel = "noopener noreferrer") {
                        img(
                            src = "/images/cashapp.webp?v=1",
                            width = 256,
                            height = 256,
                            id = "cashapp",
                            class' = "centered",
                            alt = "Cash App QR code",
                            loading = "lazy"
                        )
                            .attr("decoding", "async")
                    }
                }

                div (id = "giving-paypal") {
                    h3 () { "PayPal" }

                    div (id = "donate-button-container") {
                        div (id = "donate-button")
                        script(src = "https://www.paypalobjects.com/donate/sdk/donate-sdk.js").attr("charset", "UTF-8")

                        script () {
                            raw
                                """
PayPal.Donation.Button({
  env: "production",
  hosted_button_id: "ZQF5AXVD49T78",
  image: {
    src: "https://www.paypalobjects.com/en_US/i/btn/btn_donate_LG.gif",
    alt: "Donate with PayPal button",
    title: "PayPal - The safer, easier way to pay online!"
  }
}).render("#donate-button");
"""
                        }
                    }
                }
            }
        }

    mainLayout "Giving" "giving" defaultDescription status false [] content

let sermonsPage (status: LivestreamStatus) (result: SermonResult) =
    let culture = CultureInfo.InvariantCulture

    let content =
        Fragment() {
            breadcrumb [ "Home", Some "/"; "Sermons", None ]
            h1 () { "Sermons" }
            p () { "Welcome to our Sermons page! Here you can find a collection of our recent sermons." }

            match result.ErrorMessage with
            | Some msg when result.Sermons.IsEmpty ->
                article () {
                    p () { msg }

                    p () {
                        a(
                            href = "https://www.youtube.com/@PhiladelphiaSDBChurch",
                            target = "_blank",
                            rel = "noopener noreferrer"
                        )
                            .attr("role", "button") {
                            "Watch on YouTube"
                        }
                    }
                }
            | _ ->
                div (
                    class' = "sermons-list",
                    style = "display: grid; gap: 2rem; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr));"
                ) {
                    for item in result.Sermons do
                        a (
                            href = $"https://www.youtube.com/watch?v={item.VideoId}",
                            target = "_blank",
                            rel = "noopener noreferrer",
                            style =
                                "text-decoration: none; color: inherit; border: 1px solid #eee; border-radius: 8px; overflow: hidden; background: #fff;"
                        ) {
                            img(
                                src = item.ThumbnailUrl,
                                alt = item.Title,
                                width = 480,
                                height = 360,
                                loading = "lazy",
                                style = "width: 100%; height: auto; display: block;"
                            )
                                .attr("decoding", "async")

                            div (style = "padding: 1rem;") {
                                h3 (style = "margin: 0 0 0.5rem 0; font-size: 1.1rem;") { item.Title }

                                p (style = "margin: 0; color: #666;") {
                                    item.PublishedAt.UtcDateTime.ToString("MMMM d, yyyy", culture)
                                }
                            }
                        }
                }
        }

    mainLayout "Sermons" "sermons" defaultDescription status false [] content

let livestreamPage (status: LivestreamStatus) =
    let initialHlsJson =
        match status.IsLive, status.HlsUrl with
        | true, Some url -> "\"" + JsonEncodedText.Encode(url).ToString() + "\""
        | _ -> "null"

    let extraHead : HtmlElement list =
        [ link (rel = "stylesheet", href = "https://vjs.zencdn.net/8.21.0/video-js.css") :> HtmlElement
          script (src = "https://vjs.zencdn.net/8.21.0/video.min.js") :> HtmlElement ]

    let content =
        Fragment() {
            breadcrumb [ "Home", Some "/"; "Livestream", None ]

            section (style = "position: relative;") {
                livestreamOverlay status

                div(id = "video-wrapper").attr("data-ignore-morph", "") {
                    video (
                        id = "my-video",
                        class' = "video-js",
                        style = "position: relative; width: 100%; height: auto; aspect-ratio: 16/9;",
                        controls = true,
                        preload = "auto",
                        poster = "/images/cover_image.webp?v=1"
                    ) {
                        p (class' = "vjs-no-js") {
                            "To view this video please enable JavaScript, and consider upgrading to a web browser that "
                            a (
                                href = "https://videojs.com/html5-video-support/",
                                target = "_blank",
                                rel = "noopener noreferrer"
                            ) {
                                "supports HTML5 video"
                            }
                        }
                    }
                }
            }

            script () {
                raw
                    $$"""
(function () {
  let player = null;
  let currentSrc = null;

  function showOfflineOverlay(show) {
    const overlay = document.getElementById("offline-overlay");
    if (overlay) {
      overlay.style.display = show ? "flex" : "none";
    }
  }

  window.startLivestreamPlayer = function (hlsUrl) {
    if (!hlsUrl || typeof videojs === "undefined") return;
    showOfflineOverlay(false);
    if (!player) {
      player = videojs("my-video", {
        sources: [{ src: hlsUrl, type: "application/x-mpegURL" }],
        autoplay: "muted",
        liveui: true,
        controls: true
      });
      player.on("error", function () {
        if (currentSrc) {
          showOfflineOverlay(true);
        }
      });
      player.on("playing", function () {
        showOfflineOverlay(false);
      });
      currentSrc = hlsUrl;
    } else if (currentSrc !== hlsUrl) {
      player.src({ src: hlsUrl, type: "application/x-mpegURL" });
      player.play().catch(function () {});
      currentSrc = hlsUrl;
    } else if (player.paused()) {
      player.play().catch(function () {});
    }
  };

  window.stopLivestreamPlayer = function () {
    currentSrc = null;
    if (player) {
      player.pause();
      player.reset();
    }
    showOfflineOverlay(true);
  };

  const initialHlsUrl = {{initialHlsJson}};
  if (initialHlsUrl) {
    window.startLivestreamPlayer(initialHlsUrl);
  }
})();
"""
            }
        }

    mainLayout "Livestream" "livestream" defaultDescription status true extraHead content

let concert2025Page (status: LivestreamStatus) =
    let content =
        section (
            style =
                "max-width: 700px; margin: 2rem auto; background: #f7f2ff; border-radius: 1.5rem; box-shadow: 0 4px 24px rgba(80,0,80,0.08); overflow: hidden;"
        ) {
            div (style = "padding: 2rem;") {
                h1 (
                    style =
                        "color: #6c2eb7; font-size: 2.2rem; margin-bottom: 0.5rem; font-family: 'Montserrat', sans-serif; font-weight: 700;"
                ) {
                    "Annual Fundraising Concert"
                }

                p (style = "font-size: 1.1rem; color: #222; margin-bottom: 1.5rem;") {
                    "Join us for an inspiring evening of music and fellowship at Philadelphia 7th Day Baptist Church!"
                }

                div (style = "margin-bottom: 1.5rem;") {
                    div (style = "margin-bottom: 0.75rem;") {
                        strong () { "Date:" }
                        " "
                        span (style = "color: #6c2eb7;") { "4th October 2025" }
                    }

                    div (style = "margin-bottom: 0.75rem;") {
                        strong () { "Time:" }
                        " "
                        span (style = "color: #6c2eb7;") { "4:00 PM" }
                    }

                    div (style = "margin-bottom: 0.75rem;") {
                        strong () { "Location:" }
                        " 6841 Ardleigh Street, Philadelphia, PA 19119"
                    }
                }

                div (
                    style =
                        "background: #f8f9fa; border-radius: 0.75rem; padding: 1rem; margin-bottom: 1.5rem; border-left: 3px solid #6c2eb7;"
                ) {
                    div (style = "margin-bottom: 0.5rem;") {
                        strong () { "Tickets:" }
                        " $20 (17+), $10 (5-16), Free (under 5)"
                    }

                    div (style = "color: #666; font-size: 0.9rem;") { "Refreshments available for purchase" }
                }

                div (
                    style =
                        "background: #f0f8ff; border-radius: 1rem; padding: 1.5rem; margin-bottom: 1.5rem; border: 2px solid #e6f3ff;"
                ) {
                    h2 (style = "color: #6c2eb7; font-size: 1.4rem; margin-bottom: 1rem; text-align: center;") {
                        "Join Us Online"
                    }

                    div (
                        style =
                            "background: #fff; border-radius: 0.75rem; padding: 1.25rem; margin-bottom: 1rem; box-shadow: 0 2px 8px rgba(0,0,0,0.1);"
                    ) {
                        h3 (style = "color: #2d5aa0; font-size: 1.1rem; margin-bottom: 0.75rem; display: flex; align-items: center;") {
                            span (style = "margin-right: 0.5rem;") { "📹" }
                            " Zoom Meeting"
                        }

                        div (style = "margin-bottom: 0.75rem;") {
                            strong () { "Meeting ID:" }
                            " 839 4792 5443"
                            br ()
                            strong () { "Passcode:" }
                            " 945577"
                        }

                        div (style = "margin-bottom: 1rem;") {
                            strong () { "One-tap mobile:" }
                            br ()
                            a (
                                href = "tel:+19294362866,,83947925443#,,,,*945577#",
                                style = "color: #2d5aa0; text-decoration: none; font-family: monospace; font-size: 0.9rem;"
                            ) {
                                "+1 (929) 436-2866"
                            }
                            br ()
                            a (
                                href = "tel:+13017158592,,83947925443#,,,,*945577#",
                                style = "color: #2d5aa0; text-decoration: none; font-family: monospace; font-size: 0.9rem;"
                            ) {
                                "+1 (301) 715-8592"
                            }
                        }

                        a (
                            href = "https://us02web.zoom.us/j/83947925443?pwd=Yy0OAWxeb14a80NqjYBpa4JmXft5da.1",
                            style =
                                "display: inline-block; background: #2d5aa0; color: white; padding: 0.75rem 1.5rem; border-radius: 0.5rem; text-decoration: none; font-weight: 600;"
                        ) {
                            "Join Zoom Meeting"
                        }
                    }

                    div (
                        style =
                            "background: #fff; border-radius: 0.75rem; padding: 1.25rem; margin-bottom: 1rem; box-shadow: 0 2px 8px rgba(0,0,0,0.1);"
                    ) {
                        h3 (style = "color: #6c2eb7; font-size: 1.1rem; margin-bottom: 0.75rem; display: flex; align-items: center;") {
                            span (style = "margin-right: 0.5rem;") { "🌐" }
                            " Our Website Stream"
                        }

                        a (
                            href = "/livestream",
                            style =
                                "display: inline-block; background: #6c2eb7; color: white; padding: 0.75rem 1.5rem; border-radius: 0.5rem; text-decoration: none; font-weight: 600;"
                        ) {
                            "Watch on Our Website"
                        }
                    }

                    div (
                        style =
                            "background: #fff; border-radius: 0.75rem; padding: 1.25rem; margin-bottom: 1rem; box-shadow: 0 2px 8px rgba(0,0,0,0.1);"
                    ) {
                        h3 (style = "color: #cc0000; font-size: 1.1rem; margin-bottom: 0.75rem; display: flex; align-items: center;") {
                            span (style = "margin-right: 0.5rem;") { "📺" }
                            " YouTube Live"
                        }

                        a (
                            href = "https://youtube.com/live/6LLhq5QE7LQ?feature=share",
                            style =
                                "display: inline-block; background: #cc0000; color: white; padding: 0.75rem 1.5rem; border-radius: 0.5rem; text-decoration: none; font-weight: 600;"
                        ) {
                            "Watch on YouTube"
                        }
                    }

                    div (
                        style =
                            "background: #fff; border-radius: 0.75rem; padding: 1.25rem; box-shadow: 0 2px 8px rgba(0,0,0,0.1);"
                    ) {
                        h3 (style = "color: #1877f2; font-size: 1.1rem; margin-bottom: 0.75rem; display: flex; align-items: center;") {
                            span (style = "margin-right: 0.5rem;") { "📘" }
                            " Facebook Live"
                        }

                        a (
                            href = "https://www.facebook.com/PhilaSDB/live_videos/",
                            style =
                                "display: inline-block; background: #1877f2; color: white; padding: 0.75rem 1.5rem; border-radius: 0.5rem; text-decoration: none; font-weight: 600;"
                        ) {
                            "Watch on Facebook"
                        }
                    }
                }
            }
        }

    mainLayout "Annual Fundraising Concert 2025" "concert/2025" defaultDescription status false [] content

let concert2025MenuPage () =
    html (lang = "en") {
        head () {
            meta (charset = "UTF-8")
            meta (name = "viewport", content = "width=device-width, initial-scale=1.0")
            title () { "Concert Menu - October 4th, 2025" }

            style () {
                raw
                    """
* { margin: 0; padding: 0; box-sizing: border-box; }
body { font-family: 'Arial', sans-serif; padding: 1rem; max-width: 800px; margin: 0 auto; background: white; }
.menu-container { padding: 1rem; }
.section { margin-bottom: 1.25rem; }
.section-title { color: #000; font-size: 1.4rem; margin-bottom: 0.6rem; border-bottom: 2px solid #000; padding-bottom: 0.3rem; font-weight: bold; }
.menu-item { display: flex; justify-content: space-between; padding: 0.5rem 0; border-bottom: 1px dashed #000; }
.menu-item:last-child { border-bottom: none; }
.item-name { font-size: 1.15rem; font-weight: 600; color: #000; }
.item-description { font-size: 0.95rem; color: #000; margin-top: 0.15rem; font-style: italic; }
.item-price { font-size: 1.15rem; font-weight: bold; color: #000; white-space: nowrap; margin-left: 1rem; }
.cashapp-section { text-align: center; margin-top: 1.25rem; padding-top: 1rem; border-top: 2px solid #000; }
.cashapp-title { font-size: 1rem; color: #000; margin-bottom: 0.4rem; font-weight: bold; }
.cashapp-qr { max-width: 150px; margin: 0 auto; }
.cashapp-qr img { max-width: 100%; height: auto; }
@media print { body { padding: 0.5rem; } .menu-container { border-width: 2px; padding: 1rem; } }
"""
            }
        }

        body () {
            div (class' = "menu-container") {
                div (class' = "section") {
                    h2 (class' = "section-title") { "Platters" }

                    for name in [ "Chicken Platter"; "Fish Platter"; "Curry Goat Platter" ] do
                        div (class' = "menu-item") {
                            div () {
                                div (class' = "item-name") { name }
                                div (class' = "item-description") { "Served with choice of sides" }
                            }

                            div (class' = "item-price") { "$_____" }
                        }
                }

                div (class' = "section") {
                    h2 (class' = "section-title") { "Appetizers" }

                    div (class' = "menu-item") {
                        div () { div (class' = "item-name") { "Fish Fritters" } }
                        div (class' = "item-price") { "$_____" }
                    }
                }

                div (class' = "section") {
                    h2 (class' = "section-title") { "Desserts" }

                    div (class' = "menu-item") {
                        div () { div (class' = "item-name") { "Banana or Sweet Potato Bread" } }
                        div (class' = "item-price") { "$_____" }
                    }

                    div (class' = "menu-item") {
                        div () { div (class' = "item-name") { "Banana or Sweet Potato Bread (Half)" } }
                        div (class' = "item-price") { "$_____" }
                    }
                }

                div (class' = "section") {
                    h2 (class' = "section-title") { "Beverages" }

                    div (class' = "menu-item") {
                        div () { div (class' = "item-name") { "Drinks & Water" } }
                        div (class' = "item-price") { "$1.00" }
                    }
                }

                div (class' = "cashapp-section") {
                    p (class' = "cashapp-title") { "Pay with Cash App" }

                    div (class' = "cashapp-qr") {
                        img(
                            src = "/images/cashapp.webp?v=1",
                            alt = "Cash App Payment",
                            width = 288,
                            height = 288,
                            loading = "lazy"
                        )
                            .attr("decoding", "async")
                    }
                }
            }
        }
    }

let concert2026Page (status: LivestreamStatus) =
    let content =
        section (
            style =
                "max-width: 700px; margin: 2rem auto; background: #f7f2ff; border-radius: 1.5rem; box-shadow: 0 4px 24px rgba(80,0,80,0.08); overflow: hidden;"
        ) {
            div (style = "padding: 2rem;") {
                h1 (
                    style =
                        "color: #6c2eb7; font-size: 2.2rem; margin-bottom: 0.5rem; font-family: 'Montserrat', sans-serif; font-weight: 700;"
                ) {
                    "Annual Fundraising Concert"
                }

                p (style = "font-size: 1.1rem; color: #222; margin-bottom: 1.5rem;") {
                    "Join us for an afternoon of praise, worship, and inspiration at Philadelphia 7th Day Baptist Church!"
                }

                div (style = "margin-bottom: 1.5rem;") {
                    div (style = "margin-bottom: 0.75rem;") {
                        strong () { "Date:" }
                        " "
                        span (style = "color: #6c2eb7;") { "September 26, 2026" }
                    }

                    div (style = "margin-bottom: 0.75rem;") {
                        strong () { "Time:" }
                        " "
                        span (style = "color: #6c2eb7;") { "4:00 PM" }
                    }

                    div (style = "margin-bottom: 0.75rem;") {
                        strong () { "Location:" }
                        " 6841 Ardleigh Street, Philadelphia, PA 19119"
                    }
                }

                div (
                    style =
                        "background: #f8f9fa; border-radius: 0.75rem; padding: 1rem; margin-bottom: 1.5rem; border-left: 3px solid #6c2eb7;"
                ) {
                    div (style = "margin-bottom: 0.5rem;") {
                        strong () { "Tickets:" }
                        " $20 for adults, $10 for children 15 and under"
                    }

                    div (style = "color: #666; font-size: 0.9rem;") { "Refreshments available for purchase" }
                }

                div (
                    style =
                        "background: #f0f8ff; border-radius: 1rem; padding: 1.5rem; border: 2px solid #e6f3ff; text-align: center;"
                ) {
                    h2 (style = "color: #6c2eb7; font-size: 1.3rem; margin-bottom: 0.75rem;") {
                        "RSVP by September 5th"
                    }

                    p (style = "margin-bottom: 1rem;") {
                        "Please let us know you're coming, and feel free to share this invitation with friends and family!"
                    }

                    a (
                        href = "mailto:philasdb@gmail.com?subject=Annual%20Fundraising%20Concert%20RSVP",
                        style =
                            "display: inline-block; background: #6c2eb7; color: white; padding: 0.75rem 1.5rem; border-radius: 0.5rem; text-decoration: none; font-weight: 600;"
                    ) {
                        "RSVP via Email"
                    }
                }
            }
        }

    mainLayout "Annual Fundraising Concert 2026" "concert/2026" defaultDescription status false [] content

let tylerGahaganPage (status: LivestreamStatus) =
    let registryUrl = "https://www.amazon.com/registries/gl/guest-view/KXFF62GWNUEW"

    let extraHead : HtmlElement list =
        [ style () {
              raw
                  """
.wish-list { padding: 2rem 1rem 4rem; }
.wish-list-card { box-sizing: border-box; max-width: 680px; margin: 0 auto; padding: clamp(2rem, 7vw, 4rem); border: 1px solid #e5e9ed; border-radius: 1.25rem; background: linear-gradient(145deg, #fff 55%, #f4f7f8); box-shadow: 0 16px 48px rgb(28 48 68 / 8%); text-align: center; }
.book-mark { display: grid; width: 4rem; height: 4rem; margin: 0 auto 1.5rem; place-items: center; border-radius: 50%; background: #edf3f4; color: #315f63; }
.book-mark svg { width: 2rem; height: 2rem; }
.intro { color: #344b5a; font-size: 1.15rem; line-height: 1.7; }
.wish-list-card > p:not(.link-note) { max-width: 520px; margin-right: auto; margin-left: auto; line-height: 1.75; }
.registry-link { display: inline-flex; align-items: center; justify-content: center; gap: 0.6rem; margin-top: 1rem; padding: 0.9rem 1.35rem; border-radius: 0.5rem; background: #315f63; color: #fff; font-weight: 700; text-decoration: none; transition: background-color 150ms ease; }
.registry-link:hover { background: #254a4e; color: #fff; }
.registry-link:focus-visible { outline: 3px solid #b27a32; outline-offset: 3px; }
.link-note { margin: 1rem 0 0; color: #586771; font-size: 0.9rem; }
"""
          }
          :> HtmlElement ]

    let content =
        Fragment() {
            breadcrumb [ "Home", Some "/"; "Tyler's Book Wish List", None ]

            div (class' = "wish-list") {
                section(class' = "wish-list-card").attr("aria-labelledby", "page-title") {
                    div(class' = "book-mark").attr("aria-hidden", "true") {
                        raw
                            """<svg viewBox="0 0 48 48" fill="none"><path d="M24 14.5c-4.4-3.1-10.2-3.7-16-1.8v22c5.8-1.9 11.6-1.3 16 1.8m0-22c4.4-3.1 10.2-3.7 16-1.8v22c-5.8-1.9-11.6-1.3-16 1.8m0-22v22" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"/></svg>"""
                    }

                    p (class' = "intro") {
                        "Tyler Gahagan, a member of our church, has begun pastoral ministry classes. These books will support his studies and preparation for ministry."
                    }

                    p () {
                        "If you'd like to encourage Tyler along the way, you can browse his book wish list on Amazon. Every gift is completely optional, and your support is appreciated."
                    }

                    a (
                        class' = "registry-link",
                        href = registryUrl,
                        target = "_blank",
                        rel = "noopener noreferrer"
                    ) {
                        "View Tyler's book wish list on Amazon "
                        span().attr("aria-hidden", "true") { "↗" }
                    }

                    p (class' = "link-note") {
                        "The list opens on Amazon. You can choose whether or not to purchase anything."
                    }
                }
            }
        }

    mainLayout
        "Tyler Gahagan's Book Wish List"
        "tyler-gahagan"
        "Support Philadelphia Seventh Day Baptist Church member Tyler Gahagan as he begins pastoral ministry classes. View his book wish list."
        status
        false
        extraHead
        content
