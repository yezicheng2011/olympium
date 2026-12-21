#!/bin/bash
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
#
# Runtime layers: the Android 17 + microG and OpenHarmony runtimes are several
# GB, so they are not part of the root file system. They are unpacked into layer
# directories (image/stage-mobile-runtimes.py) and packed as separate squashfs
# files next to filesystem.squashfs:
#
#   live/olympium-android.squashfs       /opt/olympium/android/**
#   live/olympium-openharmony.squashfs   /opt/olympium/openharmony/**
#
# live-boot mounts and stacks every live/*.squashfs, so the guest sees the files
# at their normal paths. Each file stays far below the 4 GiB ISO 9660 limit.
#
# Sourced by build-iso.sh, repack-install.sh and build-universal-iso.sh.
#
#   OLYMPIUM_PACK_ANDROID=1       pack the Android runtime (default 1, amd64 only)
#   OLYMPIUM_PACK_OPENHARMONY=1   pack hdc and the OpenHarmony images (default 1, amd64 only)
#   OLYMPIUM_MOBILE_CACHE=DIR     download cache (default /var/tmp/dev-live/mobile-cache)
#   OLYMPIUM_LAYER_DIR=DIR        unpacked layers (default /var/tmp/dev-live/layers-amd64)
#
# Downloads are pinned by URL, size and checksum and are cached. The first build
# fetches about 1.3 GB (Android) and 3.9 GB (OpenHarmony: the SDK archive, of which
# only hdc is kept, and the Oniro emulator images).

mobile_layers_wanted() {
	local arch=$1
	[ "$arch" = amd64 ] || return 1
	[ "${OLYMPIUM_PACK_ANDROID:-1}" = 1 ] || [ "${OLYMPIUM_PACK_OPENHARMONY:-1}" = 1 ]
}

# stage_mobile_layers ARCH: downloads and unpacks the wanted layers.
stage_mobile_layers() {
	local arch=$1 repo=${REPO:?REPO must be set}
	if ! mobile_layers_wanted "$arch"; then
		echo "mobile layers: not packed for $arch (only amd64 has the x86_64 emulator and images)"
		return 0
	fi
	MOBILE_LAYER_DIR=${OLYMPIUM_LAYER_DIR:-/var/tmp/dev-live/layers-$arch}
	local cache=${OLYMPIUM_MOBILE_CACHE:-/var/tmp/dev-live/mobile-cache}
	local flags=()
	[ "${OLYMPIUM_PACK_ANDROID:-1}" = 1 ] && flags+=(--android)
	[ "${OLYMPIUM_PACK_OPENHARMONY:-1}" = 1 ] && flags+=(--openharmony)
	mkdir -p "$MOBILE_LAYER_DIR" "$cache"
	echo "mobile layers: the Android emulator and system image are under the Android SDK License."
	echo "mobile layers: use this ISO for testing; build with OLYMPIUM_PACK_ANDROID=0 to publish."
	PYTHONDONTWRITEBYTECODE=1 python3 "$repo/image/stage-mobile-runtimes.py" \
		--out "$MOBILE_LAYER_DIR" --cache "$cache" "${flags[@]}"
}

# pack_mobile_layers ARCH DESTDIR: squashfs for each staged layer into DESTDIR.
pack_mobile_layers() {
	local arch=$1 dest=$2
	mobile_layers_wanted "$arch" || { rm -f "$dest"/olympium-android.squashfs "$dest"/olympium-openharmony.squashfs; return 0; }
	local dir=${MOBILE_LAYER_DIR:-${OLYMPIUM_LAYER_DIR:-/var/tmp/dev-live/layers-$arch}}
	mkdir -p "$dest"
	local name
	for name in android openharmony; do
		local var=OLYMPIUM_PACK_$(echo "$name" | tr a-z A-Z)
		rm -f "$dest/olympium-$name.squashfs"
		[ "${!var:-1}" = 1 ] || continue
		if [ ! -d "$dir/$name/opt/olympium/$name" ]; then
			echo "mobile layers: $dir/$name is not staged" >&2
			return 1
		fi
		mksquashfs "$dir/$name" "$dest/olympium-$name.squashfs" -comp xz -b 1M -Xbcj x86 \
			-noappend -all-root -quiet -no-progress
		local bytes
		bytes=$(stat -c %s "$dest/olympium-$name.squashfs")
		echo "mobile layers: olympium-$name.squashfs $((bytes / 1048576)) MiB"
		if [ "$bytes" -ge $((4 * 1024 * 1024 * 1024 - 1048576)) ]; then
			echo "mobile layers: olympium-$name.squashfs is too large for one ISO 9660 file" >&2
			return 1
		fi
	done
}

# install_mobile_hooks ROOT: the parts of the runtimes that live in the root
# file system: the hdc link (its target arrives with the layer) and the notes.
install_mobile_hooks() {
	local root=$1 arch=$2
	install -d "$root/usr/local/bin" "$root/opt/olympium/android" "$root/opt/olympium/openharmony/sdk/toolchains"
	ln -sfn /opt/olympium/openharmony/sdk/toolchains/hdc "$root/usr/local/bin/hdc"
	local packed_android=0 packed_oh=0
	if mobile_layers_wanted "$arch"; then
		[ "${OLYMPIUM_PACK_ANDROID:-1}" = 1 ] && packed_android=1
		[ "${OLYMPIUM_PACK_OPENHARMONY:-1}" = 1 ] && packed_oh=1
	fi
	{
		echo "android_runtime_packed=$packed_android"
		echo "openharmony_runtime_packed=$packed_oh"
		echo "android_first_use_download=$([ "$packed_android" = 1 ] && echo 0 || echo 1)"
	} >> "$root/etc/olympium/mobile-runtime.conf"
}

# install_storage ROOT: the data-disk service and tool.
install_storage() {
	local root=$1 repo=${REPO:?REPO must be set}
	install -d "$root/usr/libexec/dev-desktop" "$root/etc/systemd/system/multi-user.target.wants"
	install -m 755 "$repo/image/olympium-storage" "$root/usr/libexec/dev-desktop/olympium-storage"
	install -m 644 "$repo/image/olympium-storage.service" "$root/etc/systemd/system/olympium-storage.service"
	ln -sfn /etc/systemd/system/olympium-storage.service \
		"$root/etc/systemd/system/multi-user.target.wants/olympium-storage.service"
	install -d "$root/var/lib/olympium-data" "$root/var/lib/olympium/desk"
}

# check_mobile_libs ROOT ARCH: every shared library the runtime programs need
# must resolve inside the image root. The layers are bind mounted read-only at
# their final paths for the check, then unmounted. A program that cannot load
# would otherwise fail only when somebody launches an app in a booted guest.
check_mobile_libs() {
	local root=$1 arch=$2
	mobile_layers_wanted "$arch" || return 0
	local dir=${MOBILE_LAYER_DIR:-${OLYMPIUM_LAYER_DIR:-/var/tmp/dev-live/layers-$arch}}
	local name bad=0 mounted=()
	for name in android openharmony; do
		[ -d "$dir/$name/opt/olympium/$name" ] || continue
		install -d "$root/opt/olympium/$name"
		if mountpoint -q "$root/opt/olympium/$name"; then
			continue
		fi
		mount --bind "$dir/$name/opt/olympium/$name" "$root/opt/olympium/$name"
		mount -o remount,ro,bind "$root/opt/olympium/$name" 2>/dev/null || true
		mounted+=("$root/opt/olympium/$name")
	done
	local bin out
	for bin in /opt/olympium/android/emulator/emulator \
			/opt/olympium/android/emulator/qemu/linux-x86_64/qemu-system-x86_64-headless \
			/opt/olympium/android/platform-tools/adb /opt/olympium/android/scrcpy/scrcpy \
			/opt/olympium/openharmony/sdk/toolchains/hdc; do
		[ -e "$root$bin" ] || continue
		# The emulator launcher puts emulator/lib64 on LD_LIBRARY_PATH before it
		# starts qemu, and the qemu binaries sit in emulator/qemu/<host>/ where their
		# $ORIGIN/lib64 rpath points nowhere. Check them with the same search path.
		local libpath=
		case "$bin" in
		/opt/olympium/android/emulator/qemu/*) libpath=/opt/olympium/android/emulator/lib64 ;;
		esac
		out=$(LD_LIBRARY_PATH=$libpath chroot "$root" ldd "$bin" 2>&1 | grep 'not found' || true)
		if [ -n "$out" ]; then
			echo "mobile layers: $bin has libraries that do not resolve in the image:" >&2
			echo "$out" >&2
			bad=1
		else
			echo "mobile layers: libraries ok for $bin"
		fi
	done
	local m
	for m in "${mounted[@]}"; do
		umount "$m" 2>/dev/null || umount -l "$m" || true
	done
	return "$bad"
}
