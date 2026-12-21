/*
 * Copyright 2026 Development Desktop contributors
 * SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
 */
#include <unistd.h>

int main() {
    execl("/usr/libexec/dev-desktop/olympium-run", "olympium-run", "--hold",
          "/usr/share/olympium/samples/hello32", static_cast<char *>(nullptr));
    return 127;
}
