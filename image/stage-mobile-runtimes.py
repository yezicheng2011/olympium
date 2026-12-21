#!/usr/bin/env python3
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
"""Stage the Android 17 + microG and OpenHarmony runtimes for a live image.

The runtimes are several GB, so they are not copied into the root file system.
This tool unpacks them into *layer directories* that the image build packs as
separate squashfs files next to filesystem.squashfs. live-boot stacks every
``live/*.squashfs`` it finds, so the guest sees the files at their normal paths
(/opt/olympium/android, /opt/olympium/openharmony) and each squashfs stays far
below the 4 GiB ISO 9660 file limit.

  stage-mobile-runtimes.py --out DIR [--android] [--openharmony] [--cache DIR]

  DIR/android/opt/olympium/android/        emulator, platform-tools, scrcpy,
                                           system-images/android-37.0/..., microg/
  DIR/openharmony/opt/olympium/openharmony/ sdk/toolchains/hdc, oniro/images/*

Every download is pinned (URL, size, checksum). Archives are cached and are
checked again on every run; a mismatch aborts the build.
"""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tarfile
import zipfile

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from android_runtime import download, extract  # noqa: E402  (pinned, verified helpers)

ANDROID_PINS = HERE / 'android-runtime-pins.json'
RUNTIME_ARTIFACTS = HERE.parent / 'validation' / 'runtime-artifacts.json'

# The files the OpenHarmony slim session boots from. Everything else in the
# publisher archive is left out.
OH_IMAGE_FILES = ('bzImage', 'ramdisk.img', 'system.img', 'vendor.img',
                  'updater.img', 'userdata.img')


def log(msg):
    print('stage-mobile-runtimes: ' + msg, file=sys.stderr, flush=True)


def require(path, what):
    if not Path(path).exists():
        raise SystemExit(f'stage-mobile-runtimes: {what} is missing after staging: {path}')


# --------------------------------------------------------------------- Android

def stage_android(out, cache):
    root = out / 'android' / 'opt' / 'olympium' / 'android'
    pins = ANDROID_PINS.read_bytes()
    marker = root / 'runtime-version.json'
    if (marker.is_file() and marker.read_bytes() == pins
            and (root / 'emulator' / 'emulator').is_file()
            and (root / 'system-images/android-37.0/default/x86_64/system.img').is_file()):
        log('android layer is current; reusing it')
        return root
    shutil.rmtree(out / 'android', ignore_errors=True)
    root.mkdir(parents=True)
    for record in json.loads(pins)['artifacts']:
        archive = download(record, cache)
        if record.get('format') == 'apk':
            dest = root / record['destination']
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(archive, dest)
            dest.chmod(0o644)
        else:
            log('unpacking ' + record['path'])
            extract(archive, record, root)
    for rel in ('emulator/emulator', 'platform-tools/adb', 'scrcpy/scrcpy'):
        require(root / rel, rel)
        (root / rel).chmod(0o755)
    require(root / 'system-images/android-37.0/default/x86_64/system.img', 'Android system image')
    require(root / 'microg/com.google.android.gms.apk', 'microG Services')
    # The emulator is started with -no-window, which uses the headless qemu
    # binary. Only then are the Qt GUI libraries and device skins dead weight.
    emu = root / 'emulator'
    headless = list((emu / 'qemu' / 'linux-x86_64').glob('qemu-system-x86_64-headless*'))
    if headless:
        shutil.rmtree(emu / 'lib64' / 'qt', ignore_errors=True)
    shutil.rmtree(emu / 'skins', ignore_errors=True)
    shutil.rmtree(emu / 'tests', ignore_errors=True)
    # The AVD is x86_64. The other targets' QEMU builds are never started.
    for pattern in ('qemu-system-aarch64*', 'qemu-system-armel*', 'qemu-system-i386*'):
        for old in (emu / 'qemu' / 'linux-x86_64').glob(pattern):
            old.unlink()
    marker.write_bytes(pins)
    log('android layer staged at ' + str(root))
    return root


# ---------------------------------------------------------------- OpenHarmony

class ChainReader(io.RawIOBase):
    """Reads several files back to back and hashes what it returns."""

    def __init__(self, paths):
        self._paths = [Path(p) for p in paths]
        self._index = 0
        self._current = None
        self.digest = hashlib.sha256()

    def readable(self):
        return True

    def readinto(self, buf):
        while True:
            if self._current is None:
                if self._index >= len(self._paths):
                    return 0
                self._current = self._paths[self._index].open('rb')
                self._index += 1
            n = self._current.readinto(buf)
            if n:
                self.digest.update(memoryview(buf)[:n])
                return n
            self._current.close()
            self._current = None


def find_pin(pins, suffix=None, exact=None):
    for p in pins:
        if exact is not None and p['path'] == exact:
            return p
        if suffix is not None and p['path'].endswith(suffix):
            return p
    raise SystemExit('stage-mobile-runtimes: pin not found in runtime-artifacts.json: ' + str(exact or suffix))


def extract_hdc(parts, assembled_sha256, cache, root):
    """Streams the verified SDK archive once and keeps only the host toolchains zip."""
    chain = ChainReader(parts)
    toolzip = cache / 'oh-sdk-toolchains-linux-x64.zip'
    found = False
    tmp = toolzip.with_suffix('.part')
    with tarfile.open(fileobj=io.BufferedReader(chain, 1024 * 1024), mode='r|gz') as sdk:
        for entry in sdk:
            name = entry.name.removeprefix('./')
            if re.fullmatch(r'linux/toolchains-linux-x64-[0-9.]+-Release\.zip', name):
                if not entry.isfile():
                    raise SystemExit('stage-mobile-runtimes: unexpected SDK toolchains member type')
                with sdk.extractfile(entry) as source, tmp.open('wb') as dest:
                    shutil.copyfileobj(source, dest, 1024 * 1024)
                tmp.replace(toolzip)
                found = True
    while chain.read(1024 * 1024):
        pass
    if chain.digest.hexdigest() != assembled_sha256:
        toolzip.unlink(missing_ok=True)
        raise SystemExit('stage-mobile-runtimes: assembled OpenHarmony SDK checksum mismatch')
    if not found:
        raise SystemExit('stage-mobile-runtimes: toolchains zip not found in the OpenHarmony SDK')
    tools = root / 'sdk' / 'toolchains'
    scratch = cache / 'oh-toolchains-unpacked'
    shutil.rmtree(scratch, ignore_errors=True)
    scratch.mkdir(parents=True)
    extract(toolzip, dict(destination='.', strip=1), scratch)
    tools.mkdir(parents=True, exist_ok=True)
    # hdc and the shared libraries it loads. The compilers, signers and other
    # build tools are not needed to install and launch a .hap.
    kept = []
    for item in sorted(scratch.iterdir()):
        if item.is_file() and (item.name == 'hdc' or re.search(r'\.so(\.|$)', item.name)):
            shutil.copy2(item, tools / item.name)
            kept.append(item.name)
    shutil.rmtree(scratch, ignore_errors=True)
    if 'hdc' not in kept:
        raise SystemExit('stage-mobile-runtimes: hdc is not in the OpenHarmony toolchains archive')
    (tools / 'hdc').chmod(0o755)
    log('kept from SDK toolchains: ' + ', '.join(kept))


def stage_openharmony(out, cache):
    root = out / 'openharmony' / 'opt' / 'olympium' / 'openharmony'
    pins = json.loads(RUNTIME_ARTIFACTS.read_text())['artifacts']
    frag_a = find_pin(pins, suffix='tar.gz.aa')
    frag_b = find_pin(pins, suffix='tar.gz.ab')
    assembled = find_pin(pins, exact='OpenHarmony SDK 6.1 assembled archive')
    image = find_pin(pins, exact='Oniro/OpenHarmony 6.1 emulator')
    stamp = hashlib.sha256((assembled['checksum'] + image['checksum']).encode()).hexdigest()
    marker = root / 'runtime-version.json'
    if (marker.is_file() and json.loads(marker.read_text()).get('stamp') == stamp
            and (root / 'sdk/toolchains/hdc').is_file()
            and (root / 'oniro/images/system.img').is_file()):
        log('openharmony layer is current; reusing it')
        return root
    shutil.rmtree(out / 'openharmony', ignore_errors=True)
    root.mkdir(parents=True)

    log('downloading the OpenHarmony SDK archive (only hdc is kept)')
    parts = [download(frag_a, cache), download(frag_b, cache)]
    extract_hdc(parts, assembled['checksum'], cache, root)

    log('downloading the Oniro / OpenHarmony 6.1 emulator images')
    archive = download(image, cache)
    images = root / 'oniro' / 'images'
    images.mkdir(parents=True)
    # Reuse the pinned, symlink-safe extractor for each wanted member only.
    with zipfile.ZipFile(archive) as bundle:
        names = {Path(e.filename).name: e for e in bundle.infolist()
                 if not e.is_dir() and Path(e.filename).name in OH_IMAGE_FILES}
    missing = [n for n in OH_IMAGE_FILES if n not in names]
    if missing:
        raise SystemExit('stage-mobile-runtimes: image archive lacks ' + ', '.join(missing))
    from android_runtime import sparse_copy
    with zipfile.ZipFile(archive) as bundle:
        for name, entry in names.items():
            log('unpacking ' + name)
            with bundle.open(entry) as source, (images / name).open('wb') as dest:
                sparse_copy(source, dest)
            (images / name).chmod(0o644)
    marker.write_text(json.dumps({'stamp': stamp, 'sdk': assembled['checksum'],
                                  'image': image['checksum']}, indent=2) + '\n')
    log('openharmony layer staged at ' + str(root))
    return root


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--out', type=Path, required=True, help='layer output directory')
    ap.add_argument('--cache', type=Path, default=None, help='download cache (default OUT/../mobile-cache)')
    ap.add_argument('--android', action='store_true')
    ap.add_argument('--openharmony', action='store_true')
    args = ap.parse_args()
    if not (args.android or args.openharmony):
        ap.error('choose --android and/or --openharmony')
    out = args.out.resolve()
    cache = (args.cache or out.parent / 'mobile-cache').resolve()
    out.mkdir(parents=True, exist_ok=True)
    cache.mkdir(parents=True, exist_ok=True)
    if args.android:
        stage_android(out, cache)
    if args.openharmony:
        stage_openharmony(out, cache)


if __name__ == '__main__':
    main()
