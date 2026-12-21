/*
 * Copyright 2026 Development Desktop contributors
 * SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
 *
 * A Windows console program built with mingw. Wine runs it. The boot test uses
 * it to prove that executing a PE directly (binfmt_misc, olympium-wine-exec)
 * starts it in a valid working directory. It is not a Microsoft program.
 */
#include <windows.h>
#include <stdio.h>

int main(int argc, char **argv) {
	char cwd[MAX_PATH];
	DWORD n = GetCurrentDirectoryA(sizeof cwd, cwd);
	printf("hello-win bits=%d cwd=%s args=%d\n", (int)(sizeof(void *) * 8), n ? cwd : "(none)", argc - 1);
	for (int i = 1; i < argc; i++) {
		printf("arg%d=%s\n", i, argv[i]);
	}
	fflush(stdout);
	return n ? 0 : 1;
}
