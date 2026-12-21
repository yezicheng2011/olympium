#!/bin/bash
# Copyright 2026 Development Desktop contributors
# SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
#
# install-darling-prefix.sh ROOT: put the Darling prefix helper into an image
# root and make a plain `darling` command use it.
#
#   /usr/libexec/dev-desktop/olympium-darling-prefix   prints the DPREFIX to use
#   /usr/libexec/dev-desktop/olympium-darling-init     starts/checks the container with progress, a
#                                                      time limit and diagnostics (never hangs)
#   /usr/local/bin/darling                             wrapper: sets DPREFIX/HOME, runs the init
#                                                      check, execs /usr/bin/darling
#
# The wrapper is installed only when the real binary is /usr/bin/darling (the
# official .deb). A source-staged Darling lives at /usr/local/bin/darling
# itself; that one is left alone (olympium-mac-run and binfmt still set DPREFIX).
set -euo pipefail
ROOT=${1:?root file system}
SCRIPT_DIR=$(cd "$(dirname "$0")" && pwd)

install -d "$ROOT/usr/libexec/dev-desktop" "$ROOT/usr/local/bin"
install -m 755 "$SCRIPT_DIR/olympium-darling-prefix" "$ROOT/usr/libexec/dev-desktop/olympium-darling-prefix"
install -m 755 "$SCRIPT_DIR/olympium-darling-init" "$ROOT/usr/libexec/dev-desktop/olympium-darling-init"

target=$ROOT/usr/local/bin/darling
if [ ! -x "$ROOT/usr/bin/darling" ]; then
	echo "install-darling-prefix: no $ROOT/usr/bin/darling; helper installed, no wrapper"
	exit 0
fi
if [ -e "$target" ] && [ ! -L "$target" ] && ! grep -q 'olympium-darling-prefix' "$target" 2>/dev/null; then
	echo "install-darling-prefix: $target is a real program; leaving it alone"
	exit 0
fi
rm -f "$target"
install -m 755 "$SCRIPT_DIR/olympium-darling" "$target"
echo "install-darling-prefix: /usr/local/bin/darling now sets DPREFIX (data disk, never an overlay) and runs olympium-darling-init first"
