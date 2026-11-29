# Guest system images

Guest images are not stored in git and are not placed in the ISO unless the exact artifact's redistribution license allows it. An unknown license means the artifact stays out.

| Artifact | Bundled | Why |
| --- | --- | --- |
| macOS recovery, installer, or IPSW | No | Apple's license does not allow this redistribution. |
| iOS firmware or App Store packages | No | iOS is not part of this system. |
| Windows installation media | No | Proprietary. A wrapper license does not cover it. |
| Google Play or GMS | No | Not redistributable here. |
| OpenHarmony runtime (`hdc`, Oniro 6.1 emulator images) | Optional layer, on by default for amd64 test builds | `image/stage-mobile-runtimes.py` fetches the pinned, checksummed publisher archives (Apache-2.0 / Eclipse Oniro) into `live/olympium-openharmony.squashfs`. They are not in git and not part of the Apache-2.0 source. `OLYMPIUM_PACK_OPENHARMONY=0` leaves them out. |
| Android 17 emulator + `system-images;android-37.0` + microG | Optional layer, on by default for amd64 test builds | Pinned, checksummed downloads from Google and the microG project go into `live/olympium-android.squashfs`. The emulator and system image are under the Android SDK License: use the layer for testing, build with `OLYMPIUM_PACK_ANDROID=0` to publish, and the runtime downloads on first use onto the data disk instead. See `docs/runtime-layers-and-storage.md`. |
| microG Services Core, microG Companion | Yes, in the Android layer | Apache-2.0. Not the proprietary Google Play Store. |
| Android Cuttlefish images | No | Not used. |
| Ubuntu 24.04 packages used as the Linux base | Yes, inside the squashfs | Ubuntu publishes those packages for redistribution. Their copyright files stay in `/usr/share/doc`. Versions are listed in `sbom.tsv`. The desktop title is not Ubuntu. |

The Android runtime also has a first-use download (`olympium-android ensure-runtime`, used automatically when the layer is absent): pinned URL, size and checksum, HTTPS only, onto the data disk. It does not substitute a mirror and does not get around a license.
