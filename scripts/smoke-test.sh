#!/usr/bin/env bash
# Smoke test for the shipped app: starts it and exercises every route, the Datastar signal parsing,
# remote-display persistence across a restart, and semantic search with the real model.
#
# Native AOT failures (trimmed members, disabled reflection) only show up at runtime, so this runs the
# real native executable or the real container image rather than the test projects.
#
# Usage:
#   scripts/smoke-test.sh <publish-dir> [port]   the executable from `dotnet publish -r linux-x64`, with the
#                                                bible.db and model from $BIBLE_DATA (default .data, made by
#                                                scripts/build-data.sh)
#   scripts/smoke-test.sh --image <image> [port] the Docker image, which has the data built in
set -euo pipefail

usage="usage: $0 <publish-dir> [port] | --image <image> [port]"
image=""
if [ "${1:-}" = "--image" ]; then
    image=${2:?$usage}
    port=${3:-5179}
else
    app_dir=$(cd "${1:?$usage}" && pwd)
    port=${2:-5179}
    data_dir=$(cd "${BIBLE_DATA:-.data}" && pwd)
    [ -f "$data_dir/bible.db" ] || { echo "No $data_dir/bible.db; run scripts/build-data.sh first"; exit 1; }
fi
base="http://127.0.0.1:$port"
work=$(mktemp -d)
log="$work/app.log"
pid=""
container=""
failures=0

stop_app() {
    if [ -n "$container" ]; then
        docker logs "$container" >>"$log" 2>&1 || true
        docker rm -f "$container" >/dev/null 2>&1 || true
        container=""
    fi
    if [ -n "$pid" ]; then
        kill "$pid" 2>/dev/null || true
        wait "$pid" 2>/dev/null || true
        pid=""
    fi
}

cleanup() {
    stop_app
    rm -rf "$work"
}
trap cleanup EXIT

# The app's log so far (a running container's output is only collected when it stops)
app_log() {
    cat "$log"
    [ -z "$container" ] || docker logs "$container" 2>&1
}

start_app() {
    if [ -n "$image" ]; then
        # remote.db lives in $work, mounted like the Fly volume, so it survives the restart below
        container=$(docker run -d --user "$(id -u):$(id -g)" -p "127.0.0.1:$port:8080" \
            -v "$work:/data" -e ConnectionStrings__RemoteDb="Data Source=/data/remote.db" "$image")
    else
        (cd "$app_dir" && \
            ASPNETCORE_URLS="$base" \
            ConnectionStrings__BibleDb="Data Source=$data_dir/bible.db" \
            ConnectionStrings__RemoteDb="Data Source=$work/remote.db" \
            Bible__ModelPath="$data_dir/model" \
            exec ./PhilaSDB.Bible >>"$log" 2>&1) &
        pid=$!
    fi
    for _ in $(seq 1 120); do
        curl -fs -o /dev/null "$base/" && return 0
        if [ -n "$pid" ]; then
            kill -0 "$pid" 2>/dev/null || break
        elif [ "$(docker inspect -f '{{.State.Running}}' "$container")" != "true" ]; then
            break
        fi
        sleep 1
    done
    echo "App did not start:"; app_log; exit 1
}

pass() { echo "  ok   $1"; }
fail() { echo "  FAIL $1"; failures=$((failures + 1)); }

# check <description> <expected status> <expected text or ""> <curl args...>
check() {
    local name=$1 status=$2 text=$3; shift 3
    local code
    code=$(curl -s -o "$work/body" -w '%{http_code}' "$@") || true
    if [ "$code" != "$status" ]; then
        fail "$name (status $code, expected $status)"
    elif [ -n "$text" ] && ! grep -qF -- "$text" "$work/body"; then
        fail "$name (missing '$text')"
    else
        pass "$name"
    fi
}

# Datastar sends signals as JSON in the `datastar` query parameter for GET requests
signals() { python3 -c 'import json,sys,urllib.parse; print(urllib.parse.quote(sys.argv[1]))' "$1"; }

echo "Starting ${image:-$app_dir/PhilaSDB.Bible}"
start_app

echo "Reading"
check "home page with book autocomplete data" 200 'window.__BIBLE_BOOKS__=[{"name":"Genesis"' "$base/"
check "chapter page" 200 "For God so loved the world" "$base/John/3"
check "book page (chapter list)" 200 "chapter-link" "$base/John"
check "book alias redirects" 302 "" "$base/jn"
check "non-numeric chapter is not found" 404 "" "$base/John/abc"
check "passage lookup" 200 "work together for good" "$base/passage?search=Romans+8:28"
check "settings page" 200 "" "$base/settings"
check "save preferences" 303 "" -X POST -d "theme=dark&textSize=large&returnUrl=/" "$base/preferences"
check "static file" 200 "" "$base/app.css"

echo "Search"
check "word search" 200 "shepherd" "$base/search?q=shepherd"
check "passage via Datastar signals" 200 "only begotten Son" "$base/passage/sse?datastar=$(signals '{"search":"John 3:16"}')"
check "load more via Datastar signals" 200 "datastar-patch-elements" "$base/search/sse/more?datastar=$(signals '{"search":"love","offset":20}')"

echo "Remote display"
check "landing page" 200 "" "$base/remote"
check "style preview from signals" 200 "x-large" "$base/remote/preview-panel?datastar=$(signals '{"position":"top","size":"x-large","theme":"light","align":"left","showref":false}')"
host_url=$(curl -s -o /dev/null -w '%{redirect_url}' -X POST -d "position=top&size=large&theme=light&align=left&ref=1" "$base/remote")
case "$host_url" in
    "$base"/remote/host/*) pass "create display" ;;
    *) fail "create display (redirected to '$host_url')" ;;
esac
host_page=$(curl -s "$host_url")
display_path=$(grep -oE '/remote/display/[A-Za-z0-9_-]+' <<<"$host_page" | head -1 || true)
control_path=$(grep -oE '/remote/control/[A-Za-z0-9_-]+' <<<"$host_page" | head -1 || true)
[ -n "$display_path" ] && [ -n "$control_path" ] && pass "host page links" || fail "host page links"
check "control page" 200 "" "$base$control_path"
check "show a passage (POST signals)" 200 "" -X POST -H "Content-Type: application/json" -d '{"query":"Psalm 23:1"}' "$base$control_path/show"
check "queue a passage (POST signals)" 200 "" -X POST -H "Content-Type: application/json" -d '{"query":"John 11:35"}' "$base$control_path/queue"
check "display shows the live verse" 200 "The LORD is my shepherd" "$base$display_path"
check "change display style (POST signals)" 200 "" -X POST -H "Content-Type: application/json" -d '{"position":"center","size":"small","theme":"clear","align":"center","showref":true}' "${host_url}/display"

echo "Restart (session state and display options are stored as JSON in remote.db)"
stop_app
start_app
check "display still shows the live verse" 200 "The LORD is my shepherd" "$base$display_path"
check "queued item survived" 200 "John 11:35" "$base$control_path"
check "display style survived" 200 "size=small" "$host_url"

echo "Semantic search"
# The model loads in the background once the app is up
for _ in $(seq 1 60); do
    app_log | grep -E "Embedding model loaded|BackgroundService failed" >/dev/null && break
    sleep 1
done
# (not grep -q: with pipefail, docker logs failing on the closed pipe would count as no match)
if app_log | grep "Embedding model loaded" >/dev/null; then
    check "related passages" 200 "Related Passages" "$base/search?q=$(signals 'the lord is my shepherd')"
else
    fail "embedding model did not load:"; app_log | tail -30
fi

echo "Log"
if app_log | grep -E "Exception|^fail:|^crit:" >/dev/null; then
    fail "errors in the app log:"; app_log | grep -E -A6 "Exception|^fail:|^crit:" | head -60
else
    pass "no errors logged"
fi

if [ "$failures" -gt 0 ]; then
    echo "$failures check(s) failed"; exit 1
fi
echo "All checks passed"
