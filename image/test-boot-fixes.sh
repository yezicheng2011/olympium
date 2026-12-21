#!/bin/bash
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
#
# Self-test for the boot fixes that can be checked without booting: the
# data-disk selection of olympium-storage (with stubbed disk tools, nothing is
# formatted or mounted) and olympium-wine-exec (with a fake wine). Run from
# anywhere:   image/test-boot-fixes.sh
# The Wine part needs the .NET SDK (make -C vbnet build first, or it builds).
set -u
REPO=$(cd "$(dirname "$0")/.." && pwd)
T=$(mktemp -d)
trap 'rm -rf "$T"' EXIT
fail=0
ok() { echo "ok   $*"; }
bad() { echo "FAIL $*"; fail=1; }

# ----------------------------------------------------------------- storage
mkdir -p "$T/bin" "$T/state"
GIB=$((1024 * 1024 * 1024))
cat > "$T/bin/lsblk" <<'E'
#!/bin/bash
# Fixture lines: NAME TYPE RO SIZE NPARTS MOUNT SIG LABEL   (SIG: blank|ext4|gpt|iso9660)
args="$*"
fx() { grep -v '^#' "$FIX"; }
case "$args" in
*"-dbnpr -o NAME,TYPE,RO,SIZE"*)
	fx | while read -r n t ro sz np mp sig lb; do echo "$n $t $ro $sz"; done ;;
*"-rno NAME "*)
	dev=${args##* }
	fx | while read -r n t ro sz np mp sig lb; do
		[ "$n" = "$dev" ] || continue
		echo "$n"
		for ((i = 1; i <= np; i++)); do echo "${n}${i}"; done
	done ;;
*"-rno MOUNTPOINT "*)
	dev=${args##* }
	fx | while read -r n t ro sz np mp sig lb; do [ "$n" = "$dev" ] && [ "$mp" != - ] && echo "$mp"; done ;;
*"-rno PKNAME "*)
	dev=${args##* }
	case "$dev" in /dev/vda1) echo vda ;; esac ;;
esac
exit 0
E
cat > "$T/bin/blkid" <<'E'
#!/bin/bash
# blkid -L LABEL | blkid -p -o export DEV | blkid -p -o value -s TYPE DEV
if [ "$1" = -L ]; then
	grep -v '^#' "$FIX" | while read -r n t ro sz np mp sig lb; do [ "$lb" = "$2" ] && echo "$n" && break; done
	exit 0
fi
dev=${*: -1}
sig=$(grep -v '^#' "$FIX" | while read -r n t ro sz np mp s lb; do [ "$n" = "$dev" ] && echo "$s"; done)
case "$sig" in
blank | "") exit 2 ;;
esac
if [[ "$*" == *"-s TYPE"* ]]; then echo "$sig"; else echo "TYPE=$sig"; fi
E
cat > "$T/bin/wipefs" <<'E'
#!/bin/bash
dev=${*: -1}
sig=$(grep -v '^#' "$FIX" | while read -r n t ro sz np mp s lb; do [ "$n" = "$dev" ] && echo "$s"; done)
case "$sig" in blank | "") exit 0 ;; *) echo "DEVICE OFFSET TYPE"; echo "$dev 0x0 $sig" ;; esac
E
cat > "$T/bin/findmnt" <<'E'
#!/bin/bash
case "$*" in *"/run/live/medium"*) echo /dev/vda1 ;; *) exit 1 ;; esac
E
printf '#!/bin/bash\nexit 1\n' > "$T/bin/mountpoint"
printf '#!/bin/bash\nexit 0\n' > "$T/bin/udevadm"
chmod +x "$T/bin/"*

run_storage() { # fixture-text cmdline -> output
	printf '%s\n' "$1" > "$T/fix.txt"
	mkdir -p "$T/lower"
	FIX="$T/fix.txt" PATH="$T/bin:$PATH" OLYMPIUM_STORAGE_DRYRUN=1 OLYMPIUM_STORAGE_STATE="$T/state" \
		OLYMPIUM_STORAGE_LOWER="$T/lower" \
		OLYMPIUM_STORAGE_CMDLINE="$2" bash "$REPO/image/olympium-storage" 2>&1
}

out=$(run_storage "/dev/vda disk 0 $((4 * GIB)) 1 - iso9660 -
/dev/vdb disk 0 $((16 * GIB)) 0 - blank -" "boot=live quiet")
echo "$out" | grep -q "mkfs.ext4 .*OLYMPIUM-DATA.* /dev/vdb" && ok "blank 16G disk is formatted" || { bad "blank disk not formatted"; echo "$out"; }
echo "$out" | grep -q "mount -t overlay" && ok "/var/lib/olympium becomes an overlay" || bad "no overlay mount"
echo "$out" | grep -q "mount --bind $T/.*/var/tmp\|mount --bind /var/lib/olympium-data/vartmp /var/tmp" && ok "/var/tmp bind mounted" || bad "no /var/tmp bind"

out=$(run_storage "/dev/vda disk 0 $((16 * GIB)) 1 - iso9660 -" "boot=live")
echo "$out" | grep -q "mkfs" && bad "boot medium disk was formatted" || ok "live medium disk is never used"

out=$(run_storage "/dev/vdb disk 0 $((16 * GIB)) 0 - ext4 -" "boot=live")
echo "$out" | grep -q "mkfs" && bad "disk with a file system was formatted" || ok "a disk with a file system is left alone"

out=$(run_storage "/dev/vdb disk 0 $((16 * GIB)) 2 - gpt -" "boot=live")
echo "$out" | grep -q "mkfs" && bad "partitioned disk was formatted" || ok "a partitioned disk is left alone"

out=$(run_storage "/dev/vdb disk 0 $((1 * GIB)) 0 - blank -" "boot=live")
echo "$out" | grep -q "mkfs" && bad "1 GiB disk used" || ok "too-small disk is skipped"

out=$(run_storage "/dev/vdb1 part 0 $((8 * GIB)) 0 - ext4 OLYMPIUM-DATA" "boot=live")
{ echo "$out" | grep -q "mkfs"; } && bad "labelled data partition formatted" || { echo "$out" | grep -q "mount -t ext4 .*/dev/vdb1" && ok "labelled OLYMPIUM-DATA is mounted, not formatted" || bad "labelled disk not mounted"; }

out=$(run_storage "/dev/vdb disk 0 $((16 * GIB)) 0 - blank -" "boot=live olympium.data=none")
echo "$out" | grep -q "mkfs\|mount" && bad "olympium.data=none ignored" || ok "olympium.data=none disables it"

out=$(run_storage "/dev/vdb disk 0 $((16 * GIB)) 0 - ext4 -" "boot=live olympium.data=/dev/vdb")
echo "$out" | grep -q "mkfs" && bad "explicit ext4 device formatted without olympium.datafmt=1" || ok "explicit device with data is kept"

out=$(run_storage "/dev/vda disk 0 $((4 * GIB)) 1 - iso9660 -" "boot=live")
echo "$out" | grep -q "no data disk found" && ok "no disk: clear message, exit 0" || bad "no-disk message missing"

# ----------------------------------------------------------------- wine-exec
if command -v dotnet > /dev/null 2>&1 || [ -x "$HOME/.dotnet/dotnet" ]; then
	export PATH="$HOME/.dotnet:$PATH"
	OUT=$T/vbout
	if (cd "$REPO/vbnet" && dotnet build Olympium/Olympium.vbproj -c Release -o "$OUT" --nologo > "$T/build.log" 2>&1); then
		W=$T/w
		mkdir -p "$W/run" "$W/x11" "$W/desk" "$W/bin"
		cat > "$W/bin/wine" <<'E'
#!/bin/sh
echo "cwd=$(pwd) DISPLAY=${DISPLAY-unset} WAYLAND=${WAYLAND_DISPLAY-unset} PREFIX=$WINEPREFIX" >> "$FAKE_LOG"
case "$1" in
wineboot) mkdir -p "$WINEPREFIX/drive_c/windows/system32" "$WINEPREFIX/dosdevices"; : > "$WINEPREFIX/system.reg"; : > "$WINEPREFIX/user.reg"; exit 0 ;;
esac
[ -d "$WINEPREFIX/drive_c/windows/system32" ] || { echo 'wine: could not open working directory L"C:\windows\system32\"'; exit 1; }
echo wine-ran
E
		printf '#!/bin/sh\nsleep 5 &\nexit 0\n' > "$W/bin/wineserver"
		chmod +x "$W/bin/"*
		python3 - "$W" <<'PY'
import struct, sys
w = sys.argv[1]
def pe(path, machine, subsystem):
    dos = bytearray(64); dos[0:2] = b'MZ'; struct.pack_into('<I', dos, 0x3c, 64)
    coff = struct.pack('<HHIIIHH', machine, 0, 0, 0, 0, 240, 0x102)
    opt = bytearray(240); struct.pack_into('<H', opt, 0, 0x20b); struct.pack_into('<H', opt, 68, subsystem)
    open(path, 'wb').write(bytes(dos) + b'PE\0\0' + coff + bytes(opt))
pe(w + '/con.exe', 0x8664, 3)
pe(w + '/gui.exe', 0x8664, 2)
PY
		wx() {
			FAKE_LOG="$W/log" OLYMPIUM_WINE_BIN="$W/bin/wine" OLYMPIUM_WINESERVER_BIN="$W/bin/wineserver" \
				OLYMPIUM_DESK_HOME="$W/desk" OLYMPIUM_RUN_DIR="$W/run" OLYMPIUM_X11_DIR="$W/x11" \
				OLYMPIUM_HOST_MACHINE=x86_64 XDG_RUNTIME_DIR="$W/run" OLYMPIUM_WINE_XWAIT=0 \
				env -u DISPLAY -u WAYLAND_DISPLAY timeout 60 dotnet "$OUT/Olympium.dll" olympium-wine-exec "$@"
		}
		echo ":7" > "$W/run/olympium-xdisplay"; touch "$W/x11/X7"
		: > "$W/log"
		r=$(wx "$W/con.exe" 2>&1); rc=$?
		[ $rc = 0 ] && echo "$r" | grep -q wine-ran && ok "wine-exec runs a PE in an empty prefix (prefix is built first)" || { bad "wine-exec rc=$rc: $r"; }
		grep -q "DISPLAY=:7" "$W/log" && ok "DISPLAY comes from the compositor's olympium-xdisplay file" || bad "DISPLAY not found from status file"
		[ -f "$W/desk/wine/system.reg" ] && ok "prefix initialised before the program started" || bad "prefix missing"
		( mkdir "$W/gone" && cd "$W/gone" && rmdir "$W/gone" && : > "$W/log" && wx "$W/con.exe" > /dev/null 2>&1 )
		grep -q "cwd=/" "$W/log" && ok "deleted caller directory does not break the working directory" || bad "cwd check"
		rm -f "$W/x11/X7" "$W/run/olympium-xdisplay"
		r=$(wx "$W/gui.exe" 2>&1); rc=$?
		[ $rc = 3 ] && ok "GUI program without any display fails clearly (rc 3)" || bad "GUI without display rc=$rc"
		: > "$W/log"; touch "$W/run/wayland-0"
		OLYMPIUM_WINE_WAYLAND=1 wx "$W/gui.exe" > /dev/null 2>&1
		grep -q "DISPLAY=unset WAYLAND=wayland-0" "$W/log" && ok "Wine's Wayland driver is used when there is no Xwayland" || bad "wayland fallback"
	else
		bad "vbnet build failed: $(tail -n 5 "$T/build.log")"
	fi
else
	echo "skip wine-exec tests (no dotnet)"
fi

[ $fail = 0 ] && echo "ALL OK" || echo "FAILURES"
exit $fail
