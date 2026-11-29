#!/usr/bin/env bash
# Builds the ordered-chapters fixture into the directory given as $1 (needs ffmpeg + mkvmerge).
#   OP.mkv   5s   red,   440 Hz   (segment uid 0011...eeff), subtitle "op line" at 1-2 s
#   ep01.mkv 20s  green, 880 Hz   (ordered edition: OP 0-5, body 3.3-17.7, ED 0-4.96), subtitle "body line" at 10-12 s
#   ED.mkv   5s   blue,  1320 Hz  (segment uid ffee...1100)
# Virtual duration: 5.00 + 14.40 + 4.96 = 24.36 s. A second ordered edition leaves out the opening (19.36 s). Body cut is deliberately off-keyframe (-g 48 = 2 s GOP).
set -euo pipefail
out="${1:?usage: make.sh <output-dir>}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mkdir -p "$out"
enc=(-c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 48 -keyint_min 48 -sc_threshold 0 -c:a aac -ar 44100 -ac 1)
ffmpeg -v error -y -f lavfi -i "color=red:s=320x240:r=24:d=5"    -f lavfi -i "sine=frequency=440:sample_rate=44100:d=5"    "${enc[@]}" "$out/op.mp4"
ffmpeg -v error -y -f lavfi -i "color=green:s=320x240:r=24:d=20" -f lavfi -i "sine=frequency=880:sample_rate=44100:d=20"  "${enc[@]}" "$out/body.mp4"
ffmpeg -v error -y -f lavfi -i "color=blue:s=320x240:r=24:d=5"   -f lavfi -i "sine=frequency=1320:sample_rate=44100:d=5"  "${enc[@]}" "$out/ed.mp4"
# Subtitles: the opening and the episode each carry an English track, the ending none.
printf '1\n00:00:01,000 --> 00:00:02,000\nop line\n\n' > "$out/op.srt"
printf '1\n00:00:10,000 --> 00:00:12,000\nbody line\n\n' > "$out/body.srt"
mkvmerge -q -o "$out/OP.mkv" --segment-uid 0x00112233445566778899aabbccddeeff "$out/op.mp4" --language 0:eng "$out/op.srt"
mkvmerge -q -o "$out/ED.mkv" --segment-uid 0xffeeddccbbaa99887766554433221100 "$out/ed.mp4"
mkvmerge -q -o "$out/ep01.mkv" --chapters "$here/chapters.xml" "$out/body.mp4" --language 0:eng "$out/body.srt"

# Mismatched-format variant: ED2 is 640x360 @ 25 fps, 48 kHz stereo (segment uid ...1101), used by ep02.mkv.
ffmpeg -v error -y -f lavfi -i "color=blue:s=640x360:r=25:d=5" -f lavfi -i "sine=frequency=1320:sample_rate=48000:d=5" \
  -c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 50 -keyint_min 50 -sc_threshold 0 -c:a aac -ar 48000 -ac 2 "$out/ed2.mp4"
mkvmerge -q -o "$out/ED2.mkv" --segment-uid 0xffeeddccbbaa99887766554433221101 "$out/ed2.mp4"
mkvmerge -q -o "$out/ep02.mkv" --chapters "$here/chapters_mismatch.xml" "$out/body.mp4"
