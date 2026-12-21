#!/bin/bash
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
#
# Boot-test samples installed under /usr/share/olympium/samples, shared by
# build-iso.sh and repack-install.sh. ROOT, ARCH and REPO are set.
#
#   DeskMac.dmg DeskMac.pkg   desktop/mac-fixtures.py output. Header-only Mach-O
#                             inside: they exercise the installer, not Darling.
#   darling-echo              Darling's own x86_64 Mach-O build of echo, a real
#                             program: olympium-mac-run darling-echo hello
#   DeskEcho.dmg              the same program in a disk image, for dev-install.
#   hello-win64.exe/32.exe    Windows console programs (mingw), when the build
#                             machine has mingw-w64: run them directly.
#   wine-cmd64.exe/32.exe     Wine's own cmd.exe (a real PE), when Wine is in the root.
#   Calc_Demo.hap             a publisher-signed OpenHarmony HAP (stage_oh_samples).

stage_mac_samples() {
	local root=$1 arch=$2 repo=${REPO:?REPO must be set}
	local samples=$root/usr/share/olympium/samples
	install -d "$samples"
	local fx
	fx=$(mktemp -d)
	python3 "$repo/desktop/mac-fixtures.py" "$fx" > /dev/null
	install -m 644 "$fx/DeskMac.dmg" "$fx/DeskMac.pkg" "$samples/"
	rm -f "$samples/DeskEcho.dmg" "$samples/darling-echo"
	if [ "$arch" = amd64 ]; then
		local echo_bin="" cand
		for cand in "$root/usr/libexec/darling/bin/echo" "$root/usr/local/libexec/darling/bin/echo"; do
			if [ -f "$cand" ]; then
				echo_bin=$cand
				break
			fi
		done
		if [ -n "$echo_bin" ]; then
			install -m 755 "$echo_bin" "$samples/darling-echo"
			python3 "$repo/desktop/mac-fixtures.py" --wrap "$echo_bin" "Desk Echo" "$fx/DeskEcho.dmg"
			install -m 644 "$fx/DeskEcho.dmg" "$samples/"
			echo "mac samples: DeskMac.dmg DeskMac.pkg darling-echo DeskEcho.dmg"
		else
			echo "mac samples: Darling is not in $root, so no runnable Mach-O sample was made" >&2
		fi
	fi
	rm -rf "$fx"
}

stage_win_samples() {
	local root=$1 arch=$2 repo=${REPO:?REPO must be set}
	[ "$arch" = amd64 ] || return 0
	local samples=$root/usr/share/olympium/samples
	install -d "$samples"
	local made=0
	if command -v x86_64-w64-mingw32-gcc > /dev/null 2>&1; then
		x86_64-w64-mingw32-gcc -O2 -o "$samples/hello-win64.exe" "$repo/desktop/hello-win.c"
		x86_64-w64-mingw32-gcc -mwindows -O2 -o "$samples/desk-win.exe" "$repo/desktop/desk-win.c"
		made=1
	fi
	if command -v i686-w64-mingw32-gcc > /dev/null 2>&1; then
		i686-w64-mingw32-gcc -O2 -o "$samples/hello-win32.exe" "$repo/desktop/hello-win.c"
		i686-w64-mingw32-gcc -mwindows -O2 -o "$samples/desk-win32.exe" "$repo/desktop/desk-win.c"
		made=1
	fi
	# Without mingw: Wine's own cmd.exe is a real PE per architecture, enough to
	# prove that a PE is executed directly: ./wine-cmd32.exe /c echo hi
	local cmd64 cmd32
	cmd64=$(find "$root/usr/lib" -path '*wine/x86_64-windows/cmd.exe' 2> /dev/null | head -n 1)
	cmd32=$(find "$root/usr/lib" -path '*wine/i386-windows/cmd.exe' 2> /dev/null | head -n 1)
	if [ -n "$cmd64" ]; then
		install -m 755 "$cmd64" "$samples/wine-cmd64.exe"
		made=1
	fi
	if [ -n "$cmd32" ]; then
		install -m 755 "$cmd32" "$samples/wine-cmd32.exe"
		made=1
	fi
	if [ "$made" = 1 ]; then
		echo "win samples: $(ls "$samples" | grep -E '\.exe$' | tr '\n' ' ')"
	else
		echo "win samples: no PE samples: install gcc-mingw-w64 on the build machine, or install Wine in the root first" >&2
	fi
}

# stage_oh_samples ROOT ARCH: a real, publisher-signed HAP for the OpenHarmony
# boot test. The Oniro image already carries the Calc_Demo calculator
# (ohos.samples.distributedcalc); it is read out of the staged system.img with
# 7-Zip, so nothing is downloaded and nothing is built. Needs the layer staged
# first (stage_mobile_layers) and 7z on the build machine.
stage_oh_samples() {
	local root=$1 arch=$2
	[ "$arch" = amd64 ] || return 0
	local layers=${MOBILE_LAYER_DIR:-${OLYMPIUM_LAYER_DIR:-/var/tmp/dev-live/layers-$arch}}
	local img=$layers/openharmony/opt/olympium/openharmony/oniro/images/system.img
	if [ ! -f "$img" ]; then
		echo "oh samples: no staged OpenHarmony image, so no sample .hap" >&2
		return 0
	fi
	local sz
	sz=$(command -v 7z || command -v 7zz || true)
	if [ -z "$sz" ]; then
		echo "oh samples: 7z is not installed on the build machine (p7zip-full); no sample .hap" >&2
		return 0
	fi
	local tmp
	tmp=$(mktemp -d)
	"$sz" x -y "-o$tmp" "$img" system/app/com.example.distributedcalc/Calc_Demo.hap > /dev/null
	install -d "$root/usr/share/olympium/samples"
	install -m 644 "$tmp/system/app/com.example.distributedcalc/Calc_Demo.hap" \
		"$root/usr/share/olympium/samples/Calc_Demo.hap"
	rm -rf "$tmp"
	echo "oh samples: Calc_Demo.hap (bundle ohos.samples.distributedcalc, ability MainAbility)"
}
