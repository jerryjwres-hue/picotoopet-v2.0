This 1-second 96x64 10fps original synthetic visual test chart has exactly one H.264 stream and **no audio**. It was produced with the already-installed local CPU libx264, from FFmpeg's testsrc2 pattern, not from any owner media, recording, external clip or soundtrack.

SHA-256: 2707c00d4c477aac3d8a3f8a9d9c165292f564b33124f97fcd6878ece3312de2
Bytes: 12,996
Generation parameters: -f lavfi -i testsrc2=size=96x64:rate=10 -frames:v 10 -an -c:v libx264 -preset ultrafast -pix_fmt yuv420p -bf 0 -threads 1 -x264-params keyint=10:min-keyint=10:scenecut=0 -movflags +faststart -map_metadata -1
It is a test-only fixture and is not an application payload or content release.
