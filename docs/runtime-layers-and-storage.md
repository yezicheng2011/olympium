# Runtime layers and the data disk

A live boot keeps every write in a RAM overlay (live-boot: half of the RAM, 2 GB
on a 4 GB machine) and the Android and OpenHarmony runtimes are several GB. Two
mechanisms make both usable in a boot test.

## Runtime layers (Android 17 + microG, OpenHarmony)

`image/stage-mobile-runtimes.py` downloads the pinned artifacts (URL, size and
checksum from `image/android-runtime-pins.json` and `validation/runtime-artifacts.json`),
verifies them, and unpacks them into layer directories. `image/stage-layers.sh`
packs each layer as its own squashfs next to `filesystem.squashfs`:

| File on the ISO | Appears in the guest at | Contents |
| --- | --- | --- |
| `live/olympium-android.squashfs` | `/opt/olympium/android` | emulator (headless), platform-tools, scrcpy, `system-images/android-37.0/default/x86_64`, `microg/` (microG Services Core, microG Companion) |
| `live/olympium-openharmony.squashfs` | `/opt/olympium/openharmony` | `sdk/toolchains/hdc` and its libraries, `oniro/images/` (bzImage, ramdisk, updater, system, vendor, userdata) |

live-boot mounts and stacks every `live/*.squashfs`, so nothing needs to be
copied at boot and each file stays under the 4 GiB ISO 9660 limit. About 1 GB
and 1.2 GB packed.

`OLYMPIUM_PACK_ANDROID=0` / `OLYMPIUM_PACK_OPENHARMONY=0` leave a layer out.
Without the Android layer `olympium-android` downloads the same pinned runtime
on first use into `/var/lib/olympium/android-runtime` (needs about 6 GiB free,
so a data disk). `olympium-android ensure-runtime` does that on demand.
OpenHarmony has no first-use download: without its layer `hdc` is missing and
`olympium-openharmony` says so.

> The emulator and system image come from Google under the Android SDK License.
> An ISO with the Android layer is for testing. Before publishing an ISO, build it
> with `OLYMPIUM_PACK_ANDROID=0` and let each user download the runtime.

Hardware: the Android 17 emulator needs `/dev/kvm` in the guest (give the test VM
a host-passthrough CPU with nested virtualization). Without it `olympium-android`
refuses to start unless `olympium.androidtcg=1` is on the kernel command line (the
grub entry "no KVM") or `OLYMPIUM_ANDROID_ALLOW_TCG=1` is set; that boots, but
takes tens of minutes. OpenHarmony falls back to QEMU TCG by itself and is also slow.

## The data disk (`olympium-storage`)

`olympium-storage.service` runs before the desktop. It looks for

1. a file system labelled `OLYMPIUM-DATA` (disk or partition), else
2. `olympium.data=/dev/XXX` on the kernel command line, else
3. the first whole disk, at least 2 GiB, with no partition table and no file
   system signature. A blank disk is formatted ext4 (`OLYMPIUM-DATA`).

A disk that holds anything is never touched, nor is the disk the ISO is read from.
`olympium.data=none` turns it off; `olympium.datafmt=1` allows erasing the device
named by `olympium.data=`. It only acts on a live boot (`/run/live`).

The disk is mounted at `/var/lib/olympium-data`, then:

* `/var/lib/olympium` becomes an overlay: the image's copy (the prebuilt Wine
  prefix at `desk/wine`) is the read-only lower layer, writes go to the disk. Wine,
  Android's AVD, interop (`desk/exchange`, widgets), OpenHarmony session state and
  downloads all live under it.
* `/var/tmp` is a bind mount from the disk.
* Darling keeps its prefix at `/var/lib/olympium-data/darling` (it cannot use an overlay).

Result is in `/run/olympium/storage.status`, copied to the session log by
`startup.sh` (`storage: mode=disk ...`). `olympium-storage status` prints it.
With no disk, `mode=none reason=no-disk` and the RAM overlay is all the space
there is; the Android and interop tools then say so instead of failing with a
stack trace.

## Wine and the X display

* `wine-prefix.sh` tested `-x $ROOT/usr/bin/wineboot`, an absolute symlink into
  the build machine's `/etc/alternatives`, so the prefix was silently never built.
  It now asks the chroot, checks the registry hives and `drive_c/windows/system32`,
  and runs `wine cmd /c echo` as a smoke test (`OLYMPIUM_WINE_SMOKE=0` skips it).
* `olympium-wine-exec` finishes the prefix (`wineboot --init`, wait for the server)
  before it starts the program or the persistent wineserver. A program started in
  an empty prefix printed `wine: could not open working directory C:\windows\system32\`.
* It starts the program in the caller's directory, or the program's own directory
  when the caller's is gone, never in an unreadable one.
* The display is found without `DISPLAY`: the compositor's
  `$XDG_RUNTIME_DIR/olympium-xdisplay`, then `/tmp/.X11-unix`. During boot it
  waits up to 20 s for Xwayland. With no Xwayland it uses Wine's own Wayland
  driver (`WAYLAND_DISPLAY`, `winex11.drv` disabled); a console program needs no display.
* The state directory defaults to `/var/lib/olympium/desk` on an Olympium system
  even when `OLYMPIUM_DESK_HOME` is not exported (console, ssh, binfmt).

## Self-test

`image/test-boot-fixes.sh` checks the disk selection with stubbed disk tools and
`olympium-wine-exec` with a fake wine. It formats and mounts nothing.
