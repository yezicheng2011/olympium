#!/bin/bash
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
#
# Builds a live ISO for amd64 or arm64 from Ubuntu 24.04 packages plus the
# first-party desktop. The image is not Ubuntu.
#
# amd64 also packs the Android 17 + microG runtime and the OpenHarmony runtime
# (hdc and the Oniro images) as extra squashfs layers beside filesystem.squashfs
# (image/stage-layers.sh): OLYMPIUM_PACK_ANDROID=0 / OLYMPIUM_PACK_OPENHARMONY=0
# leave them out. No Windows, macOS or Google Play image is embedded.
set -euo pipefail

ARCH=${1:-universal}
REPO=$(cd "$(dirname "$0")/.." && pwd)
if [ "$ARCH" = universal ]; then
	exec bash "$REPO/image/build-universal-iso.sh"
fi
case "$ARCH" in
	amd64|arm64) ;;
	*) echo "usage: $0 universal|amd64|arm64" >&2; exit 1 ;;
esac
ROOT=/var/tmp/dev-live/rootfs-$ARCH
WORK=/var/tmp/dev-live/iso-$ARCH
# shellcheck source=image/stage-layers.sh
. "$REPO/image/stage-layers.sh"
# shellcheck source=image/stage-samples.sh
. "$REPO/image/stage-samples.sh"
MIRROR_AMD64=http://archive.ubuntu.com/ubuntu
MIRROR_ARM64=http://ports.ubuntu.com/ubuntu-ports
SUITE=noble

# OLYMPIUM_REFRESH_FS=1 (amd64): the .NET SDK lives in the invoking user's home, so
# build the VB.NET assembly here, before sudo, and let the refresh below install it.
if [ "${OLYMPIUM_REFRESH_FS:-0}" = 1 ] && [ "$(id -u)" -ne 0 ]; then
	make -C "$REPO/vbnet" build
fi
if [ "$(id -u)" -ne 0 ]; then
	exec sudo -E bash "$0" "$@"
fi

write_sources() {
	local mirror=$1
	cat > "$ROOT/etc/apt/sources.list" <<EOF
deb $mirror $SUITE main universe
deb $mirror ${SUITE}-updates main universe
deb $mirror ${SUITE}-security main universe
EOF
}

bootstrap() {
	if [ -x "$ROOT/bin/sh" ] && [ -d "$ROOT/usr" ]; then
		echo "reusing $ROOT"
		return
	fi
	mkdir -p "$ROOT"
	if [ "$ARCH" = amd64 ]; then
		debootstrap --variant=minbase "$SUITE" "$ROOT" "$MIRROR_AMD64"
		write_sources "$MIRROR_AMD64"
	else
		if [ ! -e /proc/sys/fs/binfmt_misc/register ]; then
			mount -t binfmt_misc binfmt_misc /proc/sys/fs/binfmt_misc
		fi
		if [ ! -e /proc/sys/fs/binfmt_misc/qemu-aarch64 ]; then
			echo ':qemu-aarch64:M::\x7fELF\x02\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\xb7\x00:\xff\xff\xff\xff\xff\xff\xff\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/usr/bin/qemu-aarch64-static:F' \
				> /proc/sys/fs/binfmt_misc/register
		fi
		debootstrap --arch=arm64 --foreign --variant=minbase "$SUITE" "$ROOT" "$MIRROR_ARM64"
		cp /usr/bin/qemu-aarch64-static "$ROOT/usr/bin/qemu-aarch64-static"
		chroot "$ROOT" /debootstrap/debootstrap --second-stage
		write_sources "$MIRROR_ARM64"
	fi
}

mount_chroot() {
	mkdir -p "$ROOT/proc" "$ROOT/sys" "$ROOT/dev" "$ROOT/dev/pts"
	mountpoint -q "$ROOT/proc" || mount -t proc proc "$ROOT/proc"
	mountpoint -q "$ROOT/sys" || mount -t sysfs sysfs "$ROOT/sys"
	mountpoint -q "$ROOT/dev" || mount --bind /dev "$ROOT/dev"
	mountpoint -q "$ROOT/dev/pts" || mount --bind /dev/pts "$ROOT/dev/pts"
	cp /etc/resolv.conf "$ROOT/etc/resolv.conf"
}

umount_chroot() {
	umount "$ROOT/dev/pts" 2>/dev/null || true
	umount "$ROOT/dev" 2>/dev/null || true
	umount "$ROOT/proc" 2>/dev/null || true
	umount "$ROOT/sys" 2>/dev/null || true
}
trap umount_chroot EXIT

install_drivers() {
	mount_chroot
	chroot "$ROOT" apt-get update
	# Match the kernel already installed in this root, not the host kernel.
	local kver
	kver=$(ls -1 "$ROOT/lib/modules" | sort -V | tail -n 1)
	# Redistributable modules, Mesa, and linux-firmware.
	# NVIDIA proprietary and Broadcom STA are not installed; see driver-install.
	local pkgs="linux-modules-${kver} linux-modules-extra-${kver} linux-firmware mesa-vulkan-drivers mesa-va-drivers mesa-vdpau-drivers wireless-regdb pciutils usbutils alsa-ucm-conf firmware-sof-signed iproute2"
	# Open Intel VAAPI userspace. The non-free sibling stays out (multiverse).
	local cand
	cand=$(chroot "$ROOT" apt-cache policy intel-media-va-driver 2>/dev/null | awk '/Candidate:/{print $2}')
	if [ -n "$cand" ] && [ "$cand" != "(none)" ]; then
		pkgs="$pkgs intel-media-va-driver"
	fi
	if [ "$ARCH" = amd64 ]; then
		pkgs="$pkgs intel-microcode amd64-microcode"
		if chroot "$ROOT" apt-cache show "linux-modules-iwlwifi-${kver}" >/dev/null 2>&1; then
			pkgs="$pkgs linux-modules-iwlwifi-${kver}"
		fi
		if chroot "$ROOT" apt-cache show "linux-modules-ipu6-${kver}" >/dev/null 2>&1; then
			pkgs="$pkgs linux-modules-ipu6-${kver}"
		fi
	fi
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends $pkgs
	if [ ! -e "$ROOT/usr/share/doc/linux-firmware/copyright" ] && [ ! -e "$ROOT/usr/share/doc/linux-firmware-misc/copyright" ]; then
		echo "linux-firmware copyright file missing" >&2
		exit 1
	fi
}

verify_drivers() {
	local kver miss=0
	kver=$(ls -1 "$ROOT/lib/modules" | sort -V | tail -n 1)
	local builtin="$ROOT/lib/modules/$kver/modules.builtin"
	have_mod() {
		local name=$1 alt=${1//_/-}
		local hit
		hit=$(find "$ROOT/lib/modules/$kver" \( -name "${name}.ko*" -o -name "${alt}.ko*" \) -print -quit)
		if [ -n "$hit" ]; then
			return 0
		fi
		if [ -f "$builtin" ] && grep -E -q "/(${name}|${alt})\\.ko$" "$builtin"; then
			return 0
		fi
		return 1
	}
	local required="nvme snd xhci-hcd hid-multitouch btusb amdgpu radeon nouveau xe e1000 bochs virtio_net virtio_blk virtio-gpu qxl"
	if [ "$ARCH" = amd64 ]; then
		required="$required i915 iwlwifi"
	fi
	for name in $required; do
		if have_mod "$name"; then
			echo "driver-ok module $name"
		else
			echo "driver-missing module $name" >&2
			miss=1
		fi
	done
	local fwroot="$ROOT/lib/firmware"
	if [ -d "$ROOT/usr/lib/firmware" ]; then
		fwroot="$ROOT/usr/lib/firmware"
	fi
	for dir in amdgpu radeon xe i915 iwlwifi ath10k brcm rtl_nic nvidia; do
		local fw
		fw=$(find "$fwroot" -maxdepth 2 -name "${dir}*" -print -quit)
		if [ -d "$fwroot/$dir" ] || [ -n "$fw" ]; then
			echo "driver-ok firmware $dir"
		else
			echo "driver-missing firmware $dir" >&2
			miss=1
		fi
	done
	local dri="$ROOT/usr/lib/x86_64-linux-gnu/dri"
	if [ ! -d "$dri" ]; then
		dri="$ROOT/usr/lib/aarch64-linux-gnu/dri"
	fi
	if [ ! -d "$dri" ]; then
		echo "driver-missing mesa dri" >&2
		miss=1
	else
		for so in iris_dri.so radeonsi_dri.so r600_dri.so nouveau_dri.so; do
			if [ -e "$dri/$so" ]; then
				echo "driver-ok mesa $so"
			else
				echo "driver-missing mesa $so" >&2
				miss=1
			fi
		done
	fi
	for icd in intel_icd.json radeon_icd.json nouveau_icd.json; do
		if [ -e "$ROOT/usr/share/vulkan/icd.d/$icd" ]; then
			echo "driver-ok vulkan $icd"
		else
			echo "driver-missing vulkan $icd" >&2
			miss=1
		fi
	done
	# build/ is not in the repository, so a fresh clone does not have it yet.
	install -d "$ROOT/usr/share/olympium" "$REPO/build"
	{
		echo "arch ${ARCH}"
		echo "kernel ${kver}"
		for pat in 'linux-image-*' 'linux-modules-*' 'linux-firmware*' 'mesa-*' 'libgl1-mesa-*' \
			intel-microcode amd64-microcode wireless-regdb firmware-sof-signed \
			alsa-ucm-conf pciutils usbutils iproute2 intel-media-va-driver; do
			chroot "$ROOT" dpkg-query -W -f '${db:Status-abbrev} ${Package}\t${Version}\n' "$pat" 2>/dev/null \
				| awk '$1 == "ii" { $1=""; sub(/^ /,""); print }' || true
		done
		echo "not-bundled nvidia-driver broadcom-sta-dkms"
	} | tee "$ROOT/usr/share/olympium/driver-manifest.txt" "$REPO/build/driver-manifest-${ARCH}.txt"
	if [ "$miss" -ne 0 ]; then
		echo "driver verification failed" >&2
		exit 1
	fi
}

install_packages() {
	mount_chroot
	chroot "$ROOT" apt-get update
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
		linux-image-generic systemd systemd-sysv udev dbus kmod live-boot initramfs-tools \
		libcairo2 libpango-1.0-0 libpangocairo-1.0-0 libinput10 libxkbcommon0 \
		libdrm2 libpixman-1-0 libwayland-server0 libegl1 libgles2 libgl1-mesa-dri \
		libgtk-3-0 foot fonts-dejavu-core adwaita-icon-theme ca-certificates \
		e2fsprogs dosfstools parted grub-common util-linux bash coreutils \
		libwlroots12t64 libseat1 \
		7zip cpio librsvg2-common rpm rpm2cpio \
		network-manager wpasupplicant iw rfkill bluez modemmanager usb-modeswitch
	# network-manager with wpasupplicant joins Wi-Fi networks, bluez is the
	# Bluetooth stack, and modemmanager with usb-modeswitch drives LTE and 5G
	# modems that speak QMI, MBIM or AT. The kernel drivers and firmware for
	# them come with linux-modules-extra and linux-firmware below.
	# 7zip and cpio unpack Mac disk images and packages for dev-install.
	# rpm and rpm2cpio are what it reads and unpacks an .rpm with.
	# librsvg2-common lets Launchpad load a program's SVG icon.
	if [ "$ARCH" = amd64 ]; then
		DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
			grub-efi-amd64-bin grub-pc-bin
	else
		DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
			grub-efi-arm64-bin xorriso mtools build-essential pkg-config libwlroots-dev libwayland-dev \
			libcairo2-dev libpango1.0-dev libinput-dev libxkbcommon-dev libdrm-dev \
			libpixman-1-dev libgtk-3-dev wayland-protocols libxcb1-dev libxcb-xfixes0-dev \
			liblzma-dev zlib1g-dev
	fi
}

stage_desktop() {
	mount_chroot
	# install-to-disk needs sfdisk (fdisk) and grub-install (grub2-common).
	# dotnet-runtime-8.0 runs the VB.NET Olympium desktop apps and runtime tools.
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
		parted dosfstools kmod fdisk grub2-common desktop-file-utils shared-mime-info librsvg2-common \
		dotnet-runtime-8.0
	# Slim Android (scrcpy + adb + aapt) and slim OpenHarmony local SDK layout (no bloated full OS images).
	bash "$REPO/image/stage-mobile-slim.sh" "$ROOT" "$ARCH"
	install_mobile_hooks "$ROOT" "$ARCH"
	# The data-disk service: moves Wine, Android and interop state off the RAM overlay.
	install_storage "$ROOT"
	# Universal cross-architecture execution (x86/x86_64/arm32/arm64 via qemu-user-static + foreign libc + binfmt_misc).
	bash "$REPO/image/stage-crossarch.sh" "$ROOT" "$ARCH"
	# The shell, Files, and Settings are set in the Ubuntu typeface. Without it
	# Pango falls back to another face and every label changes width.
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends fonts-ubuntu
	if ! chroot "$ROOT" sh -c 'ls /usr/share/fonts/truetype/ubuntu/Ubuntu*.ttf >/dev/null 2>&1'; then
		echo "the Ubuntu typeface is missing from the image" >&2
		exit 1
	fi
	# Build low-level native C binaries (Wayland compositor, XCB clip helper,
	# libolympium-native.so confinement/Mach-O/accounts bridge, ELF/PE runner, splash).
	make -C "$REPO/desktop" libolympium-native.so dev-compositor olympium-run splash.png clip-helper
	make -C "$REPO/vbnet" build
	install -d "$ROOT/usr/bin" "$ROOT/usr/libexec/dev-desktop" "$ROOT/usr/lib/olympium" \
		"$ROOT/etc/dev-desktop" "$ROOT/etc/systemd/system/multi-user.target.wants" \
		"$ROOT/usr/share/doc/dev-desktop" "$ROOT/etc/binfmt.d"
	install -m 755 "$REPO/desktop/dev-compositor" "$REPO/desktop/olympium-run" "$ROOT/usr/bin/"
	install -m 755 "$REPO/desktop/olympium-run" "$ROOT/usr/libexec/dev-desktop/olympium-run"
	install -m 755 "$REPO/desktop/libolympium-native.so" "$ROOT/usr/lib/olympium/libolympium-native.so"
	# The clipboard helper is built where xcb-xfixes is on the build machine.
	if [ -x "$REPO/desktop/dev-clip-helper" ]; then
		install -m 755 "$REPO/desktop/dev-clip-helper" "$ROOT/usr/libexec/dev-desktop/"
	fi
	# Install VB.NET (.NET 8) desktop apps and system runtime managers via shared assembly + shims.
	bash "$REPO/vbnet/install-shims.sh" "$ROOT" "$REPO/vbnet/out"
	make -C "$REPO/image" openharmony-window olympium-run64 || true
	install -m 755 "$REPO/image/startup.sh" "$REPO/image/install-sample.sh" "$ROOT/usr/libexec/dev-desktop/"
	if [ -x "$REPO/image/openharmony-window" ]; then
		install -m 755 "$REPO/image/openharmony-window" "$ROOT/usr/libexec/dev-desktop/"
	fi
	if [ -x "$REPO/image/olympium-run64" ]; then
		install -m 755 "$REPO/image/olympium-run64" "$ROOT/usr/libexec/dev-desktop/"
	fi
	install -m 644 "$REPO/image/android-runtime-pins.json" "$ROOT/usr/libexec/dev-desktop/"
	# Install unified latest Olympium dragon icon across hicolor icon theme and /usr/share/olympium.
	install -d "$ROOT/usr/share/olympium"
	if [ -f "$REPO/branding/icons/olympium-1024.png" ]; then
		install -m 644 "$REPO/branding/icons/olympium-1024.png" "$ROOT/usr/share/olympium/olympium-1024.png"
		install -m 644 "$REPO/branding/icons/olympium-transparent-1024.png" "$ROOT/usr/share/olympium/olympium-transparent-1024.png"
		for sz in 48x48 128x128 256x256 512x512; do
			install -D -m 644 "$REPO/branding/icons/olympium-1024.png" \
				"$ROOT/usr/share/icons/hicolor/$sz/apps/olympium.png"
		done
	fi
	# Auto-Wine + binfmt_misc (default enabled on amd64 so Windows .exe runs natively on click).
	if [ "${OLYMPIUM_WINE:-1}" = 1 ] && [ "$ARCH" = amd64 ]; then
		bash "$REPO/image/install-wine.sh" "$ROOT" "$ARCH"
		bash "$REPO/image/wine-prefix.sh" "$ROOT"
	fi
	install -D -m 644 "$REPO/image/olympium-wine.binfmt.conf" "$ROOT/etc/binfmt.d/olympium-wine.conf"
	install -D -m 644 "$REPO/image/olympium-wine-exec.desktop" "$ROOT/usr/share/applications/olympium-wine-exec.desktop"
	if [ "$ARCH" = amd64 ]; then
		DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
			default-jre-headless libsmali-java
		# Build-time SDK/JDK stay outside the image. Only the tiny support assets
		# and their attribution enter the installed runtime.
		python3 "$REPO/image/build-android-support.py" --output "$REPO/build/android-support-assets"
		install -d "$ROOT/usr/libexec/dev-desktop/android-compat"
		install -m 644 "$REPO/build/android-support-assets/"{helper.dex,mount-helper,health.apk,profile.json,assets.json,LICENSE,musl-LICENSE} \
			"$ROOT/usr/libexec/dev-desktop/android-compat/"
	fi
	install -D -m 644 "$REPO/image/dev-install.desktop" "$ROOT/usr/share/applications/dev-install.desktop"
	install -D -m 644 "$REPO/image/olympium-hap.xml" "$ROOT/usr/share/mime/packages/olympium-hap.xml"
	chroot "$ROOT" update-mime-database /usr/share/mime
	chroot "$ROOT" update-desktop-database /usr/share/applications
	# Mac runtime (Darling GUI for Intel x86_64 & Universal2 Mac apps, plus optional M-series ARM64 stage).
	if [ "${OLYMPIUM_DARLING:-1}" = 1 ] && [ "$ARCH" = amd64 ]; then
		bash "$REPO/image/install-darling.sh" "$ROOT"
		if [ ! -x "$ROOT/usr/local/bin/darling" ] && [ ! -x "$ROOT/usr/bin/darling" ]; then
			echo "darling: OLYMPIUM_DARLING=1 but no darling binary is in $ROOT" >&2
			exit 1
		fi
	fi
	stage_mac_samples "$ROOT" "$ARCH"
	stage_win_samples "$ROOT" "$ARCH"
	install -D -m 644 "$REPO/image/foot.ini" "$ROOT/etc/xdg/foot/foot.ini"
	install -m 644 "$REPO/image/guest-pins.txt" "$ROOT/usr/share/olympium/guest-pins.txt"
	install -m 644 "$REPO/image/browser-home.html" "$ROOT/usr/share/olympium/browser-home.html"
	install -D -m 644 "$REPO/image/99-olympium-ui.conf" \
		"$ROOT/etc/fonts/conf.d/99-olympium-ui.conf"
	install -D -m 644 "$REPO/image/gtk-3.0-settings.ini" "$ROOT/etc/gtk-3.0/settings.ini"
	install -D -m 644 "$REPO/image/gtk-4.0-settings.ini" "$ROOT/etc/gtk-4.0/settings.ini"
	stage_firefox
	install -m 644 "$REPO/branding/branding.conf" "$ROOT/etc/dev-desktop/branding.conf"
	install -m 644 "$REPO/image/dev-desktop.service" "$ROOT/etc/systemd/system/dev-desktop.service"
	ln -sfn /etc/systemd/system/dev-desktop.service \
		"$ROOT/etc/systemd/system/multi-user.target.wants/dev-desktop.service"
	ln -sfn /dev/null "$ROOT/etc/systemd/system/getty@tty1.service"
	printf 'olympium\n' > "$ROOT/etc/hostname"
	cat > "$ROOT/etc/hosts" <<'EOF'
127.0.0.1 localhost olympium
::1 localhost ip6-localhost ip6-loopback
EOF
	printf 'Olympium\n' > "$ROOT/etc/issue"
	: > "$ROOT/etc/machine-id"
	cp "$REPO/LICENSE" "$REPO/NOTICE" "$REPO/THIRD_PARTY_NOTICES.md" \
		"$REPO/docs/isa-and-abi.md" "$REPO/docs/compatibility-matrix.md" \
		"$REPO/docs/firmware.md" "$REPO/docs/guest-images.md" \
		"$REPO/docs/32-bit.md" "$REPO/docs/olympium-integration.md" \
		"$REPO/docs/drivers.md" "$REPO/docs/runtime-layers-and-storage.md" \
		"$ROOT/usr/share/doc/dev-desktop/"
	cat > "$ROOT/usr/share/doc/dev-desktop/SOURCE" <<'EOF'
First-party desktop source is licensed under the Boost Software License, Version 1.0 (BSL-1.0).
The full text is the LICENSE file in the git tree that built this image.

Third-party binary packages keep their own licenses. Copyright files are under
/usr/share/doc. Corresponding Ubuntu source packages for the versions in
sbom.tsv are published by Ubuntu at http://archive.ubuntu.com/ubuntu (amd64)
and http://ports.ubuntu.com/ubuntu-ports (arm64). This image does not relicense
those packages.

No macOS, Windows, or Google Play image is included. iOS is not part of this system. Olympium source is
not vendored. When this image carries the Olympium runtime programs, their
commit, license, and notice are in /usr/share/doc/olympium-runtime.
EOF
	chroot "$ROOT" dpkg-query -W -f '${Package}\t${Version}\t${Architecture}\n' \
		> "$ROOT/usr/share/doc/dev-desktop/sbom.tsv"
	cp "$ROOT/usr/share/doc/dev-desktop/sbom.tsv" "$WORK-sbom.tsv"
	rm -f "$ROOT/var/cache/apt/archives/"*.deb || true
	rm -rf "$ROOT/var/lib/apt/lists/"* || true
}

# Mozilla publishes a real Firefox package for amd64 and arm64. Ubuntu's
# firefox package is a transitional wrapper around a snap, and a snap is not
# a browser in this live image, so that package is pinned out.
stage_firefox() {
	mount_chroot
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
		curl ca-certificates fonts-noto-core fonts-noto-mono fonts-noto-cjk
	install -d -m 0755 "$ROOT/etc/apt/keyrings" "$ROOT/etc/apt/preferences.d"
	curl -fsSL https://packages.mozilla.org/apt/repo-signing-key.gpg \
		-o "$ROOT/etc/apt/keyrings/packages.mozilla.org.asc"
	cat > "$ROOT/etc/apt/sources.list.d/mozilla.sources" <<'EOF'
Types: deb
URIs: https://packages.mozilla.org/apt
Suites: mozilla
Components: main
Signed-By: /etc/apt/keyrings/packages.mozilla.org.asc
EOF
	cat > "$ROOT/etc/apt/preferences.d/mozilla" <<'EOF'
Package: firefox
Pin: origin packages.mozilla.org
Pin-Priority: 1000

Package: firefox
Pin: release o=Ubuntu
Pin-Priority: -1
EOF
	chroot "$ROOT" apt-get update
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends firefox
	if chroot "$ROOT" dpkg -s snapd 2>/dev/null | grep -q '^Status: install ok installed'; then
		echo "firefox: snapd was installed; refusing the transitional package" >&2
		exit 1
	fi
	local ver
	ver=$(chroot "$ROOT" dpkg-query -W -f '${Version}' firefox)
	case "$ver" in
		*snap*)
			echo "firefox: version $ver is the Ubuntu snap transitional package" >&2
			exit 1
			;;
	esac
	if [ ! -x "$ROOT/usr/lib/firefox/firefox" ]; then
		echo "firefox: /usr/lib/firefox/firefox is missing after install" >&2
		exit 1
	fi
	local want="x86-64"
	if [ "$ARCH" = arm64 ]; then
		want="aarch64"
	fi
	if ! file "$ROOT/usr/lib/firefox/firefox" | grep -q "$want"; then
		echo "firefox: binary is not $want" >&2
		file "$ROOT/usr/lib/firefox/firefox" >&2
		exit 1
	fi
	if chroot "$ROOT" ldd /usr/lib/firefox/firefox | grep -q "not found"; then
		chroot "$ROOT" ldd /usr/lib/firefox/firefox | grep "not found" >&2
		echo "firefox: missing libraries" >&2
		exit 1
	fi
	# The package's /usr/bin/firefox stays available for http handlers. The
	# dock starts firefox-launch, which runs this ELF as a normal user.
	if ! chroot "$ROOT" id -u olympium >/dev/null 2>&1; then
		chroot "$ROOT" useradd -m -s /bin/bash -u 1000 olympium
	fi
	# install -o looks up the host passwd. The account exists only in the image.
	local uid gid
	uid=$(chroot "$ROOT" id -u olympium)
	gid=$(chroot "$ROOT" id -g olympium)
	install -d \
		"$ROOT/home/olympium/.mozilla/firefox/olympium.default" \
		"$ROOT/home/olympium/.config/gtk-3.0" \
		"$ROOT/home/olympium/.config/gtk-4.0"
	cat > "$ROOT/home/olympium/.mozilla/firefox/profiles.ini" <<'EOF'
[Profile0]
Name=olympium
IsRelative=1
Path=olympium.default
Default=1

[General]
StartWithLastProfile=1
Version=2
EOF
	install -m 644 "$REPO/image/firefox-user.js" \
		"$ROOT/home/olympium/.mozilla/firefox/olympium.default/user.js"
	cat > "$ROOT/home/olympium/.mozilla/firefox/olympium.default/xulstore.json" <<'EOF'
{"chrome://browser/content/browser.xhtml":{"main-window":{"width":"760","height":"560","screenX":"470","screenY":"36","sizemode":"normal"}}}
EOF
	install -d "$ROOT/etc/firefox/policies" "$ROOT/usr/lib/firefox/distribution"
	install -m 644 "$REPO/image/firefox-policies.json" "$ROOT/etc/firefox/policies/policies.json"
	install -m 644 "$REPO/image/firefox-policies.json" "$ROOT/usr/lib/firefox/distribution/policies.json"
	install -m 644 "$ROOT/etc/gtk-3.0/settings.ini" "$ROOT/home/olympium/.config/gtk-3.0/settings.ini"
	install -m 644 "$ROOT/etc/gtk-4.0/settings.ini" "$ROOT/home/olympium/.config/gtk-4.0/settings.ini"
	chown -R "$uid:$gid" "$ROOT/home/olympium"
	cat > "$ROOT/etc/xdg/mimeapps.list" <<'EOF'
[Default Applications]
text/html=firefox.desktop
application/xhtml+xml=firefox.desktop
application/vnd.debian.binary-package=dev-install.desktop
application/x-deb=dev-install.desktop
application/x-rpm=dev-install.desktop
application/x-apple-diskimage=dev-install.desktop
application/x-xar=dev-install.desktop
application/x-olympium-hap=dev-install.desktop
application/vnd.android.package-archive=dev-install.desktop
application/x-msi=olympium-wine-exec.desktop
application/x-ms-dos-executable=olympium-wine-exec.desktop
application/x-dosexec=olympium-wine-exec.desktop
application/vnd.microsoft.portable-executable=olympium-wine-exec.desktop
application/x-msdos-program=olympium-wine-exec.desktop
x-scheme-handler/http=firefox.desktop
x-scheme-handler/https=firefox.desktop
x-scheme-handler/ftp=firefox.desktop

[Added Associations]
text/html=firefox.desktop;
application/xhtml+xml=firefox.desktop;
x-scheme-handler/http=firefox.desktop;
x-scheme-handler/https=firefox.desktop;
EOF
	install -D -m 644 "$ROOT/etc/xdg/mimeapps.list" \
		"$ROOT/usr/share/applications/mimeapps.list"
	if [ -x "$ROOT/usr/bin/firefox" ]; then
		chroot "$ROOT" update-alternatives --install /usr/bin/x-www-browser x-www-browser /usr/bin/firefox 200
		chroot "$ROOT" update-alternatives --install /usr/bin/gnome-www-browser gnome-www-browser /usr/bin/firefox 200
	fi
	if [ -f "$ROOT/etc/environment" ]; then
		grep -v '^BROWSER=' "$ROOT/etc/environment" > "$ROOT/etc/environment.tmp" || true
		printf 'BROWSER=/usr/bin/firefox\n' >> "$ROOT/etc/environment.tmp"
		mv "$ROOT/etc/environment.tmp" "$ROOT/etc/environment"
	else
		printf 'PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"\nBROWSER=/usr/bin/firefox\n' \
			> "$ROOT/etc/environment"
	fi
	printf 'Mozilla Firefox %s\n' "$ver" > "$ROOT/usr/share/olympium/firefox-version.txt"
	chroot "$ROOT" fc-cache -f >/dev/null 2>&1 || true
	# The build chroot often cannot create a user namespace, so the sandbox
	# prints EPERM before any version line. Ask for the version with that
	# sandbox off. The live image still tries the sandbox first.
	local shown
	shown=$(chroot "$ROOT" runuser -u olympium -- env MOZ_DISABLE_CONTENT_SANDBOX=1 \
		/usr/lib/firefox/firefox --version 2>&1 || true)
	echo "firefox: package $ver binary [$want]"
	printf '%s\n' "$shown" | head -5
	if ! printf '%s\n' "$shown" | grep -q 'Mozilla Firefox'; then
		echo "firefox: --version did not identify Mozilla Firefox" >&2
		exit 1
	fi
	printf 'kernel.apparmor_restrict_unprivileged_userns = 0\n' \
		> "$ROOT/etc/sysctl.d/60-olympium-userns.conf"
}

# The Olympium runtime is a separate program with its own repository and its
# own license. This tree never holds its source. When a prebuilt copy for this
# architecture is on the build machine, it goes into the image together with
# that repository's LICENSE and NOTICE. Without one, the dock entry opens an
# explanation instead, and the build says so.
RUNTIME_COMMIT=517aaaa5409f227de42444cf16612d546c29251b
stage_runtime() {
	local dir
	if [ "$ARCH" = amd64 ]; then
		dir=${OLYMPIUM_RUNTIME_AMD64:-/var/tmp/aaa-out}
	else
		dir=${OLYMPIUM_RUNTIME_ARM64:-/var/tmp/aaa-out-arm64}
	fi
	local want="x86-64"
	if [ "$ARCH" = arm64 ]; then
		want="aarch64"
	fi
	rm -f "$ROOT/usr/bin/olympium-linux" "$ROOT/usr/bin/linkspan-linux" \
		"$ROOT/usr/bin/olympium" "$ROOT/usr/bin/linkspan"
	rm -rf "$ROOT/usr/share/doc/olympium-runtime"
	if [ ! -x "$dir/olympium-linux" ] || ! file "$dir/olympium-linux" | grep -q "$want"; then
		echo "runtime: no $ARCH build at $dir; the image ships without the Olympium runtime"
		return
	fi
	if [ ! -f "$dir/LICENSE" ] || [ ! -f "$dir/NOTICE" ]; then
		echo "runtime: $dir has no LICENSE and NOTICE, so the binary is not installed" >&2
		exit 1
	fi
	mount_chroot
	DEBIAN_FRONTEND=noninteractive chroot "$ROOT" apt-get install -y --no-install-recommends \
		libadwaita-1-0 libgtk-4-1 curl
	for name in olympium-linux linkspan-linux olympium linkspan; do
		if [ -x "$dir/$name" ]; then
			install -m 755 "$dir/$name" "$ROOT/usr/bin/$name"
		fi
	done
	if [ -d "$dir/share/icons/hicolor" ]; then
		mkdir -p "$ROOT/usr/share/icons/hicolor"
		cp -a "$dir/share/icons/hicolor/." "$ROOT/usr/share/icons/hicolor/"
	fi
	install -d "$ROOT/usr/share/doc/olympium-runtime"
	install -m 644 "$dir/LICENSE" "$dir/NOTICE" "$ROOT/usr/share/doc/olympium-runtime/"
	if [ -f "$dir/LICENSE.zh.txt" ]; then
		install -m 644 "$dir/LICENSE.zh.txt" "$ROOT/usr/share/doc/olympium-runtime/"
	fi
	{
		echo "The Olympium runtime programs in /usr/bin (olympium-linux, linkspan-linux,"
		echo "olympium, linkspan) were built without source changes from commit"
		echo "$RUNTIME_COMMIT of the separate Olympium repository."
		echo "Their license and notice are the LICENSE and NOTICE files beside this one."
		echo "They are that project's files, copied as they are."
		echo
		(cd "$ROOT/usr/bin" && sha256sum olympium-linux linkspan-linux olympium linkspan 2>/dev/null)
	} > "$ROOT/usr/share/doc/olympium-runtime/SOURCE"
	if ! chroot "$ROOT" sh -c 'ldd /usr/bin/olympium-linux | grep -q "not found"'; then
		echo "runtime: olympium-linux installed, all libraries resolve"
	else
		chroot "$ROOT" ldd /usr/bin/olympium-linux | grep "not found" >&2
		echo "runtime: olympium-linux has missing libraries" >&2
		exit 1
	fi
}

# grub-mkrescue already runs "xorriso -as mkisofs": extra arguments go to it as
# mkisofs options (-volid, -iso-level). A "--" would switch to native xorriso
# commands, where -iso-level is unknown (xorriso 1.5.6). Do not add "--".
MKRESCUE_OPTS=(-volid OLYMPIUM -iso-level 3)

# Stage boot files and squashfs layers into $WORK (slow: mksquashfs).
pack_stage() {
	# A previous arm64 grub-mkrescue leaves the ISO and a squashfs copy here.
	# ISO9660 cannot hold a file over 4 GiB, so those copies must not be packed.
	rm -rf "$ROOT/tmp/iso" "$ROOT/tmp/desktop" "$ROOT/tmp/dev-live-arm64.iso"
	umount_chroot
	rm -rf "$WORK"
	mkdir -p "$WORK/boot/grub" "$WORK/live"
	local kimg initrd kver
	kimg=$(ls -1 "$ROOT"/boot/vmlinuz-* | sort -V | tail -n 1)
	kver=${kimg##*/vmlinuz-}
	initrd="$ROOT/boot/initrd.img-$kver"
	cp -L "$kimg" "$WORK/boot/vmlinuz"
	cp -L "$initrd" "$WORK/boot/initrd.img"
	if [ -f "$REPO/desktop/splash.png" ]; then
		cp "$REPO/desktop/splash.png" "$WORK/boot/grub/splash.png"
	fi
	bash "$REPO/image/slim-rootfs.sh" "$ROOT"
	local bcj=x86
	if [ "$ARCH" = arm64 ]; then
		bcj=arm
	fi
	mksquashfs "$ROOT" "$WORK/live/filesystem.squashfs" -comp xz -b 1M -Xbcj "$bcj" -noappend \
		-e var/cache/apt/archives var/lib/apt/lists
	# Android and OpenHarmony runtime layers. live-boot stacks every live/*.squashfs.
	pack_mobile_layers "$ARCH" "$WORK/live"
}

# Write grub.cfg and make the ISO from an already staged $WORK (fast).
# OLYMPIUM_PACK_ONLY=1 runs only this, reusing $WORK as it is.
pack_finish() {
	cat > "$WORK/boot/grub/grub.cfg" <<'EOF'
set timeout=4
set default=0
if loadfont unicode ; then
	set gfxmode=1280x800,auto
	terminal_output gfxterm
fi
insmod png
background_image /boot/grub/splash.png
set menu_color_normal=white/black
set menu_color_highlight=black/light-gray
menuentry "Olympium" {
	linux /boot/vmlinuz boot=live quiet console=ttyS0,115200 console=tty0
	initrd /boot/initrd.img
}
menuentry "Olympium, contrast" {
	linux /boot/vmlinuz boot=live quiet console=ttyS0,115200 console=tty0 olympium.contrast=1
	initrd /boot/initrd.img
}
menuentry "Olympium, no KVM (Android runs, very slowly)" {
	linux /boot/vmlinuz boot=live quiet console=ttyS0,115200 console=tty0 olympium.androidtcg=1
	initrd /boot/initrd.img
}
EOF
	local out="$REPO/build/dev-live-${ARCH}.iso"
	mkdir -p "$REPO/build"
	if [ "$ARCH" = amd64 ]; then
		grub-mkrescue -o "$out" "$WORK" "${MKRESCUE_OPTS[@]}"
	else
		# grub-mkrescue inside the arm64 chroot emits an arm64 EFI image.
		mount_chroot
		rm -rf "$ROOT/tmp/iso"
		mkdir -p "$ROOT/tmp/iso"
		cp -a "$WORK/." "$ROOT/tmp/iso/"
		chroot "$ROOT" grub-mkrescue -o /tmp/dev-live-arm64.iso /tmp/iso "${MKRESCUE_OPTS[@]}"
		cp "$ROOT/tmp/dev-live-arm64.iso" "$out"
		umount_chroot
	fi
	sha256sum "$out" | tee "$REPO/build/dev-live-${ARCH}.iso.sha256"
	ls -lh "$out" "$WORK"/live/*.squashfs
}

pack_iso() {
	pack_stage
	pack_finish
}

if [ "${OLYMPIUM_PACK_ONLY:-0}" = 1 ]; then
	# Finish the ISO from the existing work tree; never rebuild or delete it.
	for f in boot/vmlinuz boot/initrd.img live/filesystem.squashfs; do
		[ -s "$WORK/$f" ] || { echo "pack-only: missing $WORK/$f" >&2; exit 1; }
	done
	if [ "$ARCH" != amd64 ]; then
		echo "pack-only is amd64 only" >&2; exit 1
	fi
	pack_finish
	exit 0
fi

# OLYMPIUM_REFRESH_FS=1 refreshes the parts of the root that change when only the
# first-party tools change (the VB.NET assembly and its shims, the Darling prefix
# helper and wrapper, olympium-storage), repacks filesystem.squashfs and rebuilds the
# ISO. Nothing is downloaded or restaged: boot/, the kernel, and live/olympium-*.squashfs
# (Android, OpenHarmony) in $WORK are reused as they are. The old filesystem.squashfs is
# replaced only after the new one has been written completely.
refresh_fs() {
	if [ "$ARCH" != amd64 ]; then
		echo "refresh-fs is amd64 only" >&2
		exit 1
	fi
	for f in boot/vmlinuz boot/initrd.img live/filesystem.squashfs; do
		[ -s "$WORK/$f" ] || { echo "refresh-fs: missing $WORK/$f (run a full build first)" >&2; exit 1; }
	done
	[ -x "$ROOT/usr/bin/dotnet" ] || { echo "refresh-fs: $ROOT is not a built root" >&2; exit 1; }
	[ -f "$REPO/vbnet/out/Olympium.dll" ] || { echo "refresh-fs: $REPO/vbnet/out/Olympium.dll is missing" >&2; exit 1; }
	install_storage "$ROOT"
	bash "$REPO/vbnet/install-shims.sh" "$ROOT" "$REPO/vbnet/out"
	bash "$REPO/image/install-darling-prefix.sh" "$ROOT"
	install -m 755 "$REPO/image/startup.sh" "$ROOT/usr/libexec/dev-desktop/startup.sh"
	rm -rf "$ROOT/tmp/iso" "$ROOT/tmp/desktop" "$ROOT/tmp/dev-live-arm64.iso"
	umount_chroot
	bash "$REPO/image/slim-rootfs.sh" "$ROOT"
	rm -f "$WORK/live/filesystem.squashfs.new"
	mksquashfs "$ROOT" "$WORK/live/filesystem.squashfs.new" -comp xz -b 1M -Xbcj x86 -noappend \
		-e var/cache/apt/archives var/lib/apt/lists
	mv -f "$WORK/live/filesystem.squashfs.new" "$WORK/live/filesystem.squashfs"
	pack_finish
	echo "REFRESH_FS_OK amd64"
}

if [ "${OLYMPIUM_REFRESH_FS:-0}" = 1 ]; then
	refresh_fs
	exit 0
fi

bootstrap
if [ ! -e "$ROOT/usr/bin/foot" ]; then
	install_packages
fi
install_drivers
verify_drivers
mkdir -p "$WORK"
stage_runtime
stage_desktop
if [ "$ARCH" = arm64 ]; then
	# Rebuild the desktop and native image tools against the arm64 sysroot.
	mount_chroot
	rm -rf "$ROOT/tmp/desktop" "$ROOT/tmp/image"
	cp -a "$REPO/desktop" "$ROOT/tmp/desktop"
	mkdir -p "$ROOT/tmp/image"
	cp -a "$REPO/image/Makefile" "$REPO/image/src" "$ROOT/tmp/image/"
	chroot "$ROOT" make -C /tmp/desktop clean all
	chroot "$ROOT" make -C /tmp/image clean all
	install -m 755 "$ROOT/tmp/desktop/dev-compositor" "$ROOT/tmp/desktop/dev-files" \
		"$ROOT/tmp/desktop/dev-settings" "$ROOT/tmp/desktop/dev-swatch" \
		"$ROOT/tmp/desktop/dev-compat" "$ROOT/tmp/desktop/dev-install" "$ROOT/usr/bin/"
	if [ -x "$ROOT/tmp/desktop/dev-clip-helper" ]; then
		install -m 755 "$ROOT/tmp/desktop/dev-clip-helper" "$ROOT/usr/libexec/dev-desktop/"
	fi
	install -m 755 "$ROOT/tmp/image/run-session" "$ROOT/tmp/image/olympium-launch" \
		"$ROOT/tmp/image/install-to-disk" "$ROOT/tmp/image/olympium-mac-run" \
		"$ROOT/tmp/image/guest-fetch" "$ROOT/tmp/image/driver-report" \
		"$ROOT/tmp/image/driver-install" "$ROOT/tmp/image/firefox-launch" \
		"$ROOT/tmp/image/olympium-android" "$ROOT/tmp/image/olympium-openharmony" \
		"$ROOT/tmp/image/Xwayland-software" "$ROOT/usr/libexec/dev-desktop/"
	if [ -x "$ROOT/tmp/image/openharmony-window" ]; then
		install -m 755 "$ROOT/tmp/image/openharmony-window" "$ROOT/usr/libexec/dev-desktop/"
	fi
	install -m 755 "$ROOT/tmp/image/driver-install" "$ROOT/usr/bin/driver-install"
	install -m 755 "$ROOT/tmp/image/driver-report" "$ROOT/usr/bin/driver-report"
	install -m 755 "$ROOT/tmp/image/olympium-activate" "$ROOT/usr/bin/olympium-activate"
	install -m 755 "$ROOT/tmp/image/install-to-disk" "$ROOT/usr/bin/install-to-disk"
	file "$ROOT/usr/bin/dev-compositor"
fi
# shellcheck source=image/stage-bitness.sh
. "$REPO/image/stage-bitness.sh"
if [ "$ARCH" = arm64 ]; then
	DESKTOP_BINS=$ROOT/tmp/desktop
	IMAGE_BINS=$ROOT/tmp/image
fi
stage_bitness
if [ "${OLYMPIUM_ROOTFS_ONLY:-0}" = 1 ]; then
	echo "staged rootfs $ROOT ($ARCH)"
	exit 0
fi
stage_mobile_layers "$ARCH"
stage_oh_samples "$ROOT" "$ARCH"
mount_chroot
check_mobile_libs "$ROOT" "$ARCH"
umount_chroot
pack_iso
echo "built $REPO/build/dev-live-${ARCH}.iso"
