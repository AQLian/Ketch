# Cloudflare download smoke test

Endpoint: https://speed.cloudflare.com/__down?bytes=1000000

Create the scene using Ketch > Create Cloudflare Test Scene. This replaces the build scene list; use the demo project only. Build and install on Android. Test single 1 MB, three 10 MB tasks, 100 MB pause/resume and background, and deliberate length mismatch. Compare actual file length with requested bytes.

The endpoint is intended for speed testing; Range support and stable content are not assumed. Check response headers with curl.exe -sS -D - -o NUL -H "Range: bytes=100-199" "https://speed.cloudflare.com/__down?bytes=1000000". Only a valid 206 Content-Range demonstrates range support; a 200 requires restarting rather than appending. For hash validation use a stable fixture with independently known digest. No live endpoint or device verification has been performed.
