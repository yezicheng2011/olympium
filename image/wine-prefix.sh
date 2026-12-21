#!/bin/bash
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
#
# Builds the Wine prefix once, while the image is built, so the first Windows
# program on a booted system does not wait for Wine to build it. Run with the
# root file system as the argument, after Wine is installed in it and with
# /proc mounted there.
#
# The prefix is about 690 MB of files that are byte-for-byte the DLLs already
# in /usr/lib/x86_64-linux-gnu/wine. mksquashfs stores identical files once,
# so both copies below add well under 1 MB to the ISO. They are real files,
# not links into /usr/lib: a Windows installer that overwrites a system DLL
# must change the prefix and never the Wine package.
#
#   /usr/lib/olympium/wine-prefix   the copy dev-install seeds a prefix from
#   /var/lib/olympium/desk/wine     the live session's own prefix, already in
#                                   place, so a live boot copies nothing
#
# Nothing here downloads anything. mscoree and mshtml are disabled so Wine
# does not ask for Mono or Gecko.
set -euo pipefail
ROOT=${1:?root file system}
TPL=/usr/lib/olympium/wine-prefix
LIVE=/var/lib/olympium/desk/wine
run() {
	if [ "$ROOT" = / ]; then
		env "$@"
	else
		chroot "$ROOT" /usr/bin/env "$@"
	fi
}
# /usr/bin/wineboot is a symlink to /etc/alternatives/wineboot. Tested from
# outside the root with -x, that absolute link points into the BUILD machine's
# /etc and the test fails, so the prefix was silently never built. Ask the root.
if ! run test -x /usr/bin/wineboot; then
	echo "wine-prefix: no Wine in $ROOT; no prefix was built"
	exit 0
fi
rm -rf "$ROOT$TPL" "$ROOT$LIVE"
mkdir -p "$ROOT/usr/lib/olympium" "$ROOT/var/lib/olympium/desk" "$ROOT/tmp"
LOG=/tmp/wine-prefix-build.log
rm -f "$ROOT$LOG"
if ! run -u DISPLAY -u WAYLAND_DISPLAY -u WINEARCH HOME=/root WINEPREFIX="$TPL" WINEDEBUG=-all \
		WINEDLLOVERRIDES="mscoree,mshtml=" /usr/bin/wineboot --init >"$ROOT$LOG" 2>&1; then
	echo "wine-prefix: wineboot --init failed in $ROOT" >&2
	tail -n 20 "$ROOT$LOG" >&2 || true
	exit 1
fi
run HOME=/root WINEPREFIX="$TPL" /usr/bin/wineserver -w >>"$ROOT$LOG" 2>&1 || true
# A usable prefix has both registry hives and the Windows directory tree.
# "wine: could not open working directory C:\windows\system32\" at run time
# means one of these was missing.
for need in system.reg user.reg userdef.reg drive_c/windows/system32; do
	if [ ! -e "$ROOT$TPL/$need" ]; then
		echo "wine-prefix: wineboot did not produce $need; no prefix was installed" >&2
		tail -n 20 "$ROOT$LOG" >&2 || true
		rm -rf "$ROOT$TPL"
		exit 1
	fi
done
# The 32-bit half. Without it a 32-bit Windows program starts and draws nothing.
if [ -d "$ROOT/usr/lib/i386-linux-gnu/wine" ] && [ ! -d "$ROOT$TPL/drive_c/windows/syswow64" ]; then
	echo "wine-prefix: WARNING: wine32 is installed but the prefix has no syswow64 directory" >&2
fi
# Smoke test: run a Windows console program in the new prefix, the way the
# desktop does. OLYMPIUM_WINE_SMOKE=0 skips it (a build machine that cannot run
# Wine in the chroot).
if [ "${OLYMPIUM_WINE_SMOKE:-1}" = 1 ]; then
	out=$(run -u DISPLAY -u WAYLAND_DISPLAY HOME=/root WINEPREFIX="$TPL" WINEDEBUG=-all \
		WINEDLLOVERRIDES="mscoree,mshtml=" timeout 180 /usr/bin/wine cmd /c echo olympium-wine-prefix-ok 2>&1 || true)
	run HOME=/root WINEPREFIX="$TPL" /usr/bin/wineserver -k >/dev/null 2>&1 || true
	if ! printf '%s' "$out" | grep -q olympium-wine-prefix-ok; then
		echo "wine-prefix: smoke test failed: wine cmd /c echo printed: $out" >&2
		echo "wine-prefix: set OLYMPIUM_WINE_SMOKE=0 to skip this check" >&2
		exit 1
	fi
	echo "wine-prefix: smoke test ok (wine cmd /c echo)"
fi
cp -a "$ROOT$TPL" "$ROOT$LIVE"
rm -f "$ROOT$LOG"
du -sh "$ROOT$TPL" | awk '{ print "wine-prefix: built, " $1 " before deduplication" }'
