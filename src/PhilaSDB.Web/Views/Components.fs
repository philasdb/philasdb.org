module PhilaSDB.Web.Views.Components

open Oxpecker.ViewEngine
open PhilaSDB.Web.Domain

let livestreamBadge (status: LivestreamStatus) =
    li (id = "livestream-nav-badge") {
        a (href = "/livestream") {
            span (
                id = "live-stream-status-icon",
                class' = (if status.IsLive then "live-indicator live-indicator-red" else "live-indicator")
            ) {
                if status.IsLive then "🔴" else "⚪"
            }

            raw " "

            span (class' = (if status.IsLive then "live-label live-label-live" else "live-label")) {
                "LIVESTREAM"
            }
        }
    }

let livestreamOverlay (status: LivestreamStatus) =
    let displayStyle = if status.IsLive then "none" else "flex"

    div (
        id = "offline-overlay",
        style =
            $"position: absolute; top: 0; left: 0; width: 100%%; height: 100%%; display: {displayStyle}; z-index: 10; background: rgba(0, 0, 0, 0.85); border-radius: 8px;"
    ) {
        div (
            style =
                "display: flex; flex-direction: column; align-items: center; justify-content: center; width: 100%; height: 100%; padding: 2rem; text-align: center; color: white;"
        ) {
            h2 (style = "margin-bottom: 1rem; color: white;") { "Livestream Currently Offline" }

            p (style = "font-size: 1.2rem; margin: 0.5rem 0; color: white; font-weight: 500;") {
                "Join us live on "
                strong (style = "color: white;") { "Saturdays at 11:00 AM EST" }
            }

            p (style = "margin: 0.5rem 0; color: white; opacity: 0.95;") {
                "Sabbath School, Praise & Worship, and Divine Worship"
            }

            p (style = "margin: 1.5rem 0;") {
                a(
                    href = "/sermons",
                    style = "background-color: #0066cc; color: white; font-weight: 600;"
                )
                    .attr("role", "button") {
                    "Watch Previous Sermons"
                }
            }

            p (style = "font-size: 0.85rem; opacity: 0.7; margin-top: 1rem;") {
                "Waiting for livestream to begin..."
            }
        }
    }

let headerView (status: LivestreamStatus) (isLivestreamPage: bool) =
    let headerTag =
        let h =
            header (
                style =
                    "position: fixed; top: 0; width: 100%; background-color: white; z-index: 1000; padding: 4px; box-shadow: 0 2px 5px rgba(0,0,0,0.1);"
            )

        if isLivestreamPage then
            h.attr("data-init", "@get('/livestream/events?view=player')")
        else
            h

    headerTag {
        nav (class' = "navbar-full") {
            ul () {
                li () {
                    a (href = "/") {
                        strong () {
                            "PHILADELPHIA 7"
                            sup () { "th" }
                            " DAY BAPTIST CHURCH"
                        }
                    }
                }
            }

            ul () {
                li () {
                    a(
                        href = "https://www.youtube.com/@PhiladelphiaSDBChurch",
                        target = "_blank",
                        rel = "noopener noreferrer"
                    )
                        .attr("aria-label", "Visit our YouTube channel") {
                        "YouTube"
                    }
                }

                li () {
                    a(
                        href = "https://www.facebook.com/PhilaSDB/",
                        target = "_blank",
                        rel = "noopener noreferrer"
                    )
                        .attr("aria-label", "Visit our Facebook page") {
                        "Facebook"
                    }
                }
            }

            ul () {
                li () { a (href = "/") { "HOME" } }
                li () { a (href = "/about") { "ABOUT" } }
                livestreamBadge status
                li () { a (href = "/sermons") { "SERMONS" } }
                li () { a (href = "/giving") { "GIVING" } }
            }
        }

        nav (class' = "navbar-mobile") {
            ul () {
                li () {
                    strong () {
                        "PHILADELPHIA 7"
                        sup () { "th" }
                        " DAY BAPTIST CHURCH"
                    }
                }
            }

            ul () {
                li () {
                    details (class' = "dropdown") {
                        summary().attr("aria-label", "Toggle navigation menu") {
                            div (class' = "hamburger-icon") {
                                span ()
                                span ()
                                span ()
                            }
                        }

                        ul (dir = "rtl") {
                            li () { a (href = "/") { "HOME" } }
                            li () { a (href = "/about") { "ABOUT" } }
                            li () { a (href = "/livestream") { "LIVESTREAM" } }
                            li () { a (href = "/sermons") { "SERMONS" } }
                            li () { a (href = "/giving") { "GIVING" } }
                        }
                    }
                }
            }
        }
    }

let footerView () =
    footer (class' = "container") {
        div (style = "text-align: center;") {
            address () {
                div () { "6841 Ardleigh St, Philadelphia, PA 19119" }
                div () { a (href = "tel:+12673352987") { "(267) 335-2987" } }
                div () { a (href = "mailto:philasdb@gmail.com") { "philasdb@gmail.com" } }
                div () { raw "&copy; Philadelphia Seventh Day Baptist Church, All Rights Reserved" }
            }
        }
    }

let breadcrumb (items: (string * string option) list) =
    nav().attr("aria-label", "breadcrumb") {
        ul () {
            for label, hrefOpt in items do
                li () {
                    match hrefOpt with
                    | Some href -> a (href = href) { label }
                    | None -> label
                }
        }
    }
