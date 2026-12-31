#!/system/bin/sh
# The Android test app is excluded from its own VPN. Use the shell UID as a separate client.
printf 'GET /segment.bin HTTP/1.0\r\nHost: localhost\r\n\r\n' |
    toybox timeout 20 toybox nc -w 6 -q 12 10.0.2.2 18888 2>&1
