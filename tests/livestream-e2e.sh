#!/usr/bin/env bash
# End-to-end tests: real RTMP clients publish into the server, and the HLS output is decoded strictly.
#
#   tests/e2e.sh [path/to/PSDB.LiveStream]     (defaults to `dotnet run` of src/PSDB.LiveStream)
#
# Needs: curl, ffmpeg/ffprobe. Optional: gst-launch-1.0 with rtmpsink (librtmp, like OBS) and rtmp2sink.
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "$0")/.." && pwd)
SERVER=${1:-}
if [ -n "$SERVER" ]; then SERVER=$(realpath "$SERVER"); fi
HTTP_PORT=${HTTP_PORT:-18080}
RTMP_PORT=${RTMP_PORT:-11935}
PASSWORD="e2e-$RANDOM-secret"
ORIGIN="https://allowed.example"
WORK=$(mktemp -d)
BASE="http://127.0.0.1:$HTTP_PORT"
URL="rtmp://127.0.0.1:$RTMP_PORT/live/stream"
PLAYLIST="$BASE/hls/live/stream/output.m3u8"
failures=0

pass() { echo "  PASS  $1"; }
fail() { echo "  FAIL  $1"; failures=$((failures + 1)); }
check() { if eval "$2"; then pass "$1"; else fail "$1"; fi; }

publish_ffmpeg() { # seconds stream-key [extra args]
  timeout $(( $1 + 15 )) ffmpeg -hide_banner -loglevel error -re \
    -f lavfi -i "testsrc2=size=1280x720:rate=30" -f lavfi -i "sine=frequency=440:sample_rate=48000" -t "$1" \
    -c:v libx264 -profile:v main -bf 2 -preset veryfast -g 60 -c:a aac -b:a 128k -ac 2 \
    -f flv "rtmp://127.0.0.1:$RTMP_PORT/live/$2" "${@:3}"
}

publish_gst() { # sink frames
  timeout 30 gst-launch-1.0 -q videotestsrc num-buffers="$2" is-live=true ! video/x-raw,width=640,height=360,framerate=30/1 \
    ! x264enc tune=zerolatency key-int-max=60 ! h264parse ! flvmux name=mux streamable=true \
    ! "$1" location="$URL?password=$PASSWORD" \
    audiotestsrc num-buffers=$(( $2 * 47 / 30 )) is-live=true ! audioconvert ! avenc_aac ! aacparse ! mux.
}

status() { curl -s "$BASE/api/status"; }
is_live() { status | grep -q '"isLive":true'; }
is_offline() { status | grep -q '"isLive":false'; }
video_frames() { ffprobe -v error -count_frames -select_streams v -show_entries stream=nb_read_frames -of csv=p=0 "$PLAYLIST" 2>/dev/null | head -1; }
strict_decode() { ffmpeg -hide_banner -v error -xerror -i "$PLAYLIST" -f null - >/dev/null 2>"$WORK/decode.log"; }

cleanup() { [ -n "${SERVER_PID:-}" ] && kill "$SERVER_PID" 2>/dev/null && wait "$SERVER_PID" 2>/dev/null; rm -rf "$WORK"; }
trap cleanup EXIT

echo "Starting server in $WORK"
cd "$WORK"
export HTTP_PORT RTMP_PORT PASSWORD ALLOWED_ORIGINS="$ORIGIN" WEBSITE_INTERNAL_URL="" PUBLIC_BASE_URL="$BASE"
if [ -n "$SERVER" ]; then "$SERVER" >"$WORK/server.log" 2>&1 & else
  dotnet run --no-launch-profile --project "$REPO_ROOT/src/PSDB.LiveStream" -c Release -p:RunWorkingDirectory="$WORK" >"$WORK/server.log" 2>&1 &
fi
SERVER_PID=$!
for _ in $(seq 1 120); do curl -sf -o /dev/null "$BASE/healthz" && break; sleep 0.5; done

echo "HTTP"
check "health check" '[ "$(curl -s $BASE/healthz)" = Healthy ]'
check "not live at start" 'is_offline'

echo "Publishing rules"
publish_ffmpeg 2 "stream?password=wrong" 2>/dev/null
check "wrong password is rejected" '[ $? -ne 0 ] && is_offline'
publish_ffmpeg 2 "stream" 2>/dev/null
check "missing password is rejected" '[ $? -ne 0 ]'
publish_ffmpeg 2 "..%2Fescape?password=$PASSWORD" 2>/dev/null
check "path traversal in the stream name is rejected" '[ $? -ne 0 ] && [ ! -e hls-output/escape ]'

echo "ffmpeg (720p30, B-frames, 48 kHz stereo AAC)"
publish_ffmpeg 12 "stream?password=$PASSWORD" &
FF=$!
sleep 7
check "live while publishing" 'is_live && status | grep -q "/hls/live/stream/output.m3u8"'
check "playlist is served as an HLS playlist" \
  'curl -s -D - -o /dev/null $PLAYLIST | grep -qi "content-type: application/vnd.apple.mpegurl"'
check "CORS allows the configured origin" \
  'curl -s -D - -o /dev/null -H "Origin: $ORIGIN" $PLAYLIST | grep -qi "access-control-allow-origin: $ORIGIN"'
check "CORS ignores other origins" \
  '! curl -s -D - -o /dev/null -H "Origin: https://evil.example" $PLAYLIST | grep -qi access-control-allow-origin'
publish_ffmpeg 2 "other?password=$PASSWORD" 2>/dev/null
check "a second publisher is rejected while live" '[ $? -ne 0 ]'
wait $FF
check "ffmpeg publish succeeded" '[ $? -eq 0 ]'
sleep 1
check "not live after the stream ends" 'is_offline'
check "playlist ends with EXT-X-ENDLIST" 'curl -s $PLAYLIST | tail -1 | grep -q ENDLIST'
check "HLS decodes with no errors" 'strict_decode'
check "all 360 video frames arrive" '[ "$(video_frames)" = 360 ]'

for sink in rtmpsink rtmp2sink; do
  if gst-inspect-1.0 "$sink" >/dev/null 2>&1; then
    echo "GStreamer $sink"
    publish_gst "$sink" 150 >/dev/null 2>&1
    check "$sink publish succeeded" '[ $? -eq 0 ]'
    sleep 1
    check "$sink: HLS decodes with no errors" 'strict_decode'
    check "$sink: all 150 video frames arrive" '[ "$(video_frames)" = 150 ]'
  else
    echo "GStreamer $sink not installed, skipping"
  fi
done

echo "Recovery"
# A crashed encoder: the OS closes its socket, so the server notices at once.
publish_ffmpeg 20 "stream?password=$PASSWORD" -metadata comment=crash &
FF=$!
sleep 5
pkill -9 -f "comment=crash"; wait $FF 2>/dev/null
sleep 1
check "a crashed publisher releases the stream" 'is_offline'
publish_ffmpeg 4 "stream?password=$PASSWORD"
check "can publish again immediately" '[ $? -eq 0 ] && strict_decode'

# A frozen encoder or dead network: the socket stays open, as when wifi drops. Reconnecting takes over.
publish_ffmpeg 30 "stream?password=$PASSWORD" -metadata comment=frozen &
FROZEN=$!
sleep 5
pkill -STOP -f "comment=frozen"
publish_ffmpeg 6 "stream?password=$PASSWORD"
check "reconnecting to the same stream takes over from a stalled connection" '[ $? -eq 0 ] && strict_decode'
check "the stalled connection was dropped" 'grep -q "replaced by a newer connection" server.log'
check "the takeover is still not live after it ends" 'is_offline'
pkill -9 -f "comment=frozen"; wait $FROZEN 2>/dev/null

echo "Hostile clients"
head -c 100000 /dev/urandom | timeout 5 curl -s --max-time 4 -T - "telnet://127.0.0.1:$RTMP_PORT" >/dev/null 2>&1
check "garbage input doesn't crash the server" 'curl -sf -o /dev/null $BASE/healthz'
IDLE=()
for _ in $(seq 1 10); do (exec 3<>"/dev/tcp/127.0.0.1/$RTMP_PORT"; sleep 14) & IDLE+=($!); done
sleep 1
check "connections over the limit are refused" 'grep -q "connection limit reached" server.log'
sleep 13
check "idle connections are closed by the handshake timeout" '[ "$(grep -c "after a timeout" server.log)" -ge 8 ]'
wait "${IDLE[@]}"
check "HTTP path traversal is not served" \
  '[ "$(curl -s -o /dev/null -w "%{http_code}" --path-as-is "$BASE/hls/../appsettings.json")" != 200 ]'
check "temporary files are not served" \
  'touch hls-output/live/stream/x.tmp && [ "$(curl -s -o /dev/null -w "%{http_code}" $BASE/hls/live/stream/x.tmp)" = 404 ]'
check "server is still healthy" 'curl -sf -o /dev/null $BASE/healthz && [ "$(grep -ciE "unexpected error|unhandled" server.log)" = 0 ]'

echo
if [ "$failures" -eq 0 ]; then echo "All end-to-end checks passed."; else echo "$failures check(s) failed. Server log:"; tail -40 server.log; fi
exit "$failures"
