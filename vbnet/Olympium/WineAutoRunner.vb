' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' Transparent automatic Wine execution engine (olympium-wine-exec) in VB.NET.
' Registered with Linux binfmt_misc for MZ/PE binaries and called directly by
' Files and olympium-run so clicking or executing any Windows .exe works just
' like a native application without "Exec format error" or manual Wine setup.

Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.IO
Imports System.Linq
Imports System.Text

Namespace Olympium

    Public Module WineAutoRunner

        Public Function WinePrefixPath() As String
            Dim env = Environment.GetEnvironmentVariable("OLYMPIUM_WINE_PREFIX")
            If Not String.IsNullOrEmpty(env) AndAlso env.StartsWith("/") Then Return env
            Return Path.Combine(DeskRoot(), "wine")
        End Function

        Public Function CanRunMachine(machine As UShort, ByRef why As String) As Boolean
            Dim host = UnameMachine()
            Dim hostX64 = (host = "x86_64" OrElse host = "x64")
            Dim hostX86 = (host = "i386" OrElse host = "i686" OrElse host = "x86")
            Dim hostArm64 = (host = "aarch64" OrElse host = "arm64")
            Dim what = PeMachineName(machine)

            If machine = &H8664US Then
                If hostX64 Then Return True
                If hostArm64 AndAlso (Not String.IsNullOrEmpty(FindInPath("box64")) OrElse IsExecutable("/usr/bin/qemu-x86_64-static")) Then
                    Return True
                End If
                why = If(hostArm64,
                    $"Windows program for {what}. Install box64 or qemu-x86_64-static to run x86_64 Windows programs on ARM64.",
                    $"Windows program for {what}. This system is 32-bit and cannot run it.")
                Return False
            End If
            If machine = &H14CUS Then
                If hostX86 Then Return True
                If hostX64 Then
                    Dim forced = Environment.GetEnvironmentVariable("OLYMPIUM_WINE32")
                    Dim hasWine32 = If(forced IsNot Nothing,
                        forced = "1",
                        IsExecutable("/usr/lib/wine/wine") OrElse IsExecutable("/usr/lib/i386-linux-gnu/wine/wine") OrElse IsExecutable("/usr/bin/wine32"))
                    If hasWine32 Then Return True
                    why = $"Windows program for {what}. The 32-bit half of Wine (wine32) is not installed on this image, so it was not started."
                    Return False
                End If
                If hostArm64 AndAlso (Not String.IsNullOrEmpty(FindInPath("box86")) OrElse Not String.IsNullOrEmpty(FindInPath("box64")) OrElse IsExecutable("/usr/bin/qemu-i386-static")) Then
                    Return True
                End If
                why = $"Windows program for {what}. Install box86/qemu-i386-static to run 32-bit x86 Windows programs on ARM64."
                Return False
            End If
            If machine = &HAA64US Then
                If hostArm64 Then Return True
                If hostX64 AndAlso IsExecutable("/usr/bin/qemu-aarch64-static") Then Return True
                why = $"Windows program for {what}. This computer is not ARM and qemu-aarch64-static is not available."
                Return False
            End If
            why = $"Windows program for {what}. Wine on this system cannot run it."
            Return False
        End Function

        Private Function EnvInt(name As String, fallback As Integer) As Integer
            Dim v = Environment.GetEnvironmentVariable(name)
            Dim n As Integer
            If Not String.IsNullOrEmpty(v) AndAlso Integer.TryParse(v, n) Then Return Math.Clamp(n, 0, 86400)
            Return fallback
        End Function

        Public Function WineBinary() As String
            Dim forced = Environment.GetEnvironmentVariable("OLYMPIUM_WINE_BIN")
            If Not String.IsNullOrEmpty(forced) AndAlso IsExecutable(forced) Then Return forced
            Return If(IsExecutable("/usr/bin/wine"), "/usr/bin/wine", FindInPath("wine"))
        End Function

        Private Function WineserverBinary() As String
            Dim forced = Environment.GetEnvironmentVariable("OLYMPIUM_WINESERVER_BIN")
            If Not String.IsNullOrEmpty(forced) AndAlso IsExecutable(forced) Then Return forced
            Return If(IsExecutable("/usr/bin/wineserver"), "/usr/bin/wineserver", FindInPath("wineserver"))
        End Function

        ' A prefix Wine can start a program in: its registry and the Windows
        ' directory tree exist. "wine: could not open working directory
        ' C:\windows\system32\" is what a program in an empty or half-built prefix
        ' prints, because that is the directory Wine starts it in.
        Public Function PrefixReady(prefix As String) As Boolean
            Return File.Exists(Path.Combine(prefix, "system.reg")) AndAlso
                   File.Exists(Path.Combine(prefix, "user.reg")) AndAlso
                   Directory.Exists(Path.Combine(prefix, "drive_c", "windows", "system32"))
        End Function

        Public Function PreparePrefix(prefix As String, ByRef elapsedMs As Long) As String
            Dim sw = Stopwatch.StartNew()
            elapsedMs = 0
            If PrefixReady(prefix) Then
                Return "existing"
            End If
            Dim tpl = EnvOr("OLYMPIUM_WINE_TEMPLATE", "/usr/lib/olympium/wine-prefix")
            Dim prefixNonEmpty = Directory.Exists(prefix) AndAlso Directory.GetFileSystemEntries(prefix).Length > 0
            If Not PrefixReady(tpl) OrElse prefixNonEmpty Then
                ' No template, or a half-built prefix that wineboot will repair.
                Directory.CreateDirectory(prefix)
                Return "fresh"
            End If

            Dim tmp = $"{prefix}.seed-{Environment.ProcessId}"
            Dim parent = Path.GetDirectoryName(prefix)
            If Not String.IsNullOrEmpty(parent) Then Directory.CreateDirectory(parent)
            Directory.CreateDirectory(tmp)
            Dim cp = RunCmd({"/bin/cp", "-a", "--reflink=auto", tpl & "/.", tmp}, 600)
            If cp.ExitCode = 0 Then
                Try
                    If Directory.Exists(prefix) Then Directory.Delete(prefix, False)
                    Directory.Move(tmp, prefix)
                    elapsedMs = sw.ElapsedMilliseconds
                    Return "seeded"
                Catch
                End Try
            End If
            Try : Directory.Delete(tmp, True) : Catch : End Try
            Directory.CreateDirectory(prefix)
            elapsedMs = sw.ElapsedMilliseconds
            Return "fresh"
        End Function

        ' Runs a command with stdout and stderr in a log file and no pipe to this
        ' process. Wine's server daemonizes and keeps inherited descriptors open; a
        ' pipe would then never reach end-of-file and the caller would hang.
        Private Function RunLogged(argv As IList(Of String), timeoutSec As Integer,
                                   env As IDictionary(Of String, String), logPath As String) As CmdResult
            Dim words As New List(Of String) From {"/bin/sh", "-c", "log=$1; shift; exec ""$@"" </dev/null >>""$log"" 2>&1", "olympium-wine", logPath}
            words.AddRange(argv)
            Return RunCmd(words, timeoutSec, env, "/")
        End Function

        Public Function WineLogPath(name As String) As String
            Dim dir = DeskRoot()
            Try
                Directory.CreateDirectory(dir)
                If FreeBytes(dir) >= 0 AndAlso FreeBytes(dir) < 1024 * 1024 Then dir = "/tmp"
            Catch
                dir = "/tmp"
            End Try
            Return Path.Combine(dir, name)
        End Function

        ' Builds or repairs the prefix with wineboot and waits for the server to
        ' finish writing it. Returns False when no usable prefix exists after that.
        Public Function EnsurePrefixInitialised(prefix As String, env As IDictionary(Of String, String), ByRef detail As String) As Boolean
            detail = ""
            If PrefixReady(prefix) Then Return True
            Dim wine = WineBinary()
            If String.IsNullOrEmpty(wine) Then
                detail = "Wine is not installed"
                Return False
            End If
            Dim log = WineLogPath("wine-init.log")
            Dim boot = RunLogged({wine, "wineboot", "--init"}, EnvInt("OLYMPIUM_WINE_INIT_TIMEOUT", 300), env, log)
            Dim ws = WineserverBinary()
            If Not String.IsNullOrEmpty(ws) Then
                RunLogged({ws, "-w"}, 120, env, log)
            End If
            If PrefixReady(prefix) Then Return True
            detail = If(boot.TimedOut, "wineboot timed out", $"wineboot exited {boot.ExitCode}") & $" and {prefix} has no usable Windows directory. Log: {log}"
            Return False
        End Function

        Public Sub KeepWineServer(prefix As String, seconds As Integer)
            Dim ws = WineserverBinary()
            If seconds <= 0 OrElse String.IsNullOrEmpty(ws) Then Return
            Dim env As New Dictionary(Of String, String) From {
                {"WINEPREFIX", prefix},
                {"WINEDLLOVERRIDES", "mscoree,mshtml="},
                {"WINEDEBUG", "-all"}
            }
            RunLogged({ws, $"-p{seconds}"}, 20, env, "/dev/null")
        End Sub

        Public Sub EnsureExchangeDrive(prefix As String, state As String)
            If state = "fresh" Then Return
            Try
                Dim sharedDir = Path.Combine(DeskRoot(), "exchange")
                Directory.CreateDirectory(sharedDir)
                Dim dosDev = Path.Combine(prefix, "dosdevices")
                Dim driveS = Path.Combine(dosDev, "s:")
                If Directory.Exists(dosDev) AndAlso Not File.Exists(driveS) AndAlso Not Directory.Exists(driveS) Then
                    File.CreateSymbolicLink(driveS, sharedDir)
                End If
            Catch
            End Try
        End Sub

        ' Registers binfmt_misc rules for Windows PE (.exe), macOS Mach-O (Intel &
        ' M-series), and all foreign Linux ELF architectures (x86/x86_64/arm32/arm64).
        Public Sub EnsureBinfmtRegistered()
            EnsureAllBinfmtRegistered()
        End Sub

        Public Sub EnsureAllBinfmtRegistered()
            Try
                Const regPath As String = "/proc/sys/fs/binfmt_misc/register"
                If Not File.Exists(regPath) Then
                    If NativeBridge.geteuid() = 0 AndAlso Directory.Exists("/proc/sys/fs/binfmt_misc") Then
                        RunCmd({"mount", "-t", "binfmt_misc", "binfmt_misc", "/proc/sys/fs/binfmt_misc"}, 5)
                    End If
                End If
                If Not File.Exists(regPath) Then Return

                Dim regRule = Sub(entryName As String, handler As String, rule As String)
                                  Try
                                      If File.Exists("/proc/sys/fs/binfmt_misc/" & entryName) Then Return
                                      If Not IsExecutable(handler) Then Return
                                      File.WriteAllText(regPath, rule)
                                  Catch
                                  End Try
                              End Sub

                Dim wineExec = "/usr/libexec/dev-desktop/olympium-wine-exec"
                regRule("olympium-wine", wineExec, $":olympium-wine:M::MZ::{wineExec}:")

                Dim macExec = "/usr/libexec/dev-desktop/olympium-mac-run"
                regRule("olympium-macho64", macExec, $":olympium-macho64:M::\xcf\xfa\xed\xfe::{macExec}:")
                regRule("olympium-machofat", macExec, $":olympium-machofat:M::\xca\xfe\xba\xbe::{macExec}:")

                Dim host = UnameMachine()
                Dim isX64 = (host = "x86_64" OrElse host = "x64")
                Dim isX86 = (host = "i386" OrElse host = "i686")
                Dim isArm64 = (host = "aarch64" OrElse host = "arm64")
                Dim isArm32 = host.StartsWith("arm") AndAlso Not isArm64

                If Not isArm64 Then
                    regRule("olympium-aarch64", "/usr/bin/qemu-aarch64-static",
                            ":olympium-aarch64:M::\x7fELF\x02\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\xb7\x00:\xff\xff\xff\xff\xff\xff\xff\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/usr/bin/qemu-aarch64-static:OCF")
                End If
                If Not isArm32 AndAlso Not isArm64 Then
                    regRule("olympium-arm", "/usr/bin/qemu-arm-static",
                            ":olympium-arm:M::\x7fELF\x01\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\x28\x00:\xff\xff\xff\xff\xff\xff\xff\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/usr/bin/qemu-arm-static:OCF")
                End If
                If Not isX64 Then
                    regRule("olympium-x86_64", "/usr/bin/qemu-x86_64-static",
                            ":olympium-x86_64:M::\x7fELF\x02\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\x3e\x00:\xff\xff\xff\xff\xff\xff\xff\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/usr/bin/qemu-x86_64-static:OCF")
                End If
                If Not isX86 AndAlso Not isX64 Then
                    regRule("olympium-i386", "/usr/bin/qemu-i386-static",
                            ":olympium-i386:M::\x7fELF\x01\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\x03\x00:\xff\xff\xff\xff\xff\xff\xff\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/usr/bin/qemu-i386-static:OCF")
                End If
            Catch
            End Try
        End Sub

        ' Scans Wine's Program Files for newly installed notable apps (e.g. Chrome)
        ' and ensures a Launchpad .desktop launcher exists pointing to olympium-wine-exec.
        Public Sub SyncInstalledShortcuts(prefix As String)
            Try
                Dim wineExec = "/usr/libexec/dev-desktop/olympium-wine-exec"
                If Not IsExecutable(wineExec) Then Return
                Dim apps = AppsDir()
                Directory.CreateDirectory(apps)
                Dim knownTargets As (Name As String, RelPath As String)() = {
                    ("Google Chrome (Windows)", "drive_c/Program Files/Google/Chrome/Application/chrome.exe"),
                    ("Google Chrome (Windows)", "drive_c/Program Files (x86)/Google/Chrome/Application/chrome.exe")
                }
                For Each item In knownTargets
                    Dim exe = Path.Combine(prefix, item.RelPath)
                    If File.Exists(exe) Then
                        Dim id = "wine-auto-" & BytesDigestSha256(exe).Substring(0, 8)
                        Dim desktopFile = Path.Combine(apps, $"olympium-{id}.desktop")
                        Dim content =
                            "[Desktop Entry]" & vbLf &
                            "Type=Application" & vbLf &
                            $"Name={item.Name}" & vbLf &
                            $"Exec={wineExec} {ShQuote(exe)}" & vbLf &
                            "Icon=olympium" & vbLf &
                            "Terminal=false" & vbLf &
                            "Categories=Network;WebBrowser;Utility;" & vbLf
                        AtomicWriteText(desktopFile, content)
                    End If
                Next
            Catch
            End Try
        End Sub

        ' True when this Wine can draw through Wayland (winewayland.drv) itself.
        Public Function HasWineWayland() As Boolean
            Dim forced = Environment.GetEnvironmentVariable("OLYMPIUM_WINE_WAYLAND")
            If forced = "0" Then Return False
            If forced = "1" Then Return True
            For Each root In {"/usr/lib/x86_64-linux-gnu/wine", "/usr/lib/aarch64-linux-gnu/wine", "/usr/lib/wine", "/usr/lib/i386-linux-gnu/wine"}
                Try
                    If Directory.Exists(root) AndAlso Directory.EnumerateFiles(root, "winewayland.*", SearchOption.AllDirectories).Any() Then Return True
                Catch
                End Try
            Next
            Return False
        End Function

        ' Wine starts a program in the caller's directory. A caller whose directory
        ' is gone or unreadable (a binfmt_misc exec from a deleted folder, a
        ' service with no cwd) must not decide where the program starts.
        Public Function ChooseWorkDir(exePath As String) As String
            Dim forced = Environment.GetEnvironmentVariable("OLYMPIUM_WINE_CWD")
            If Not String.IsNullOrEmpty(forced) AndAlso forced.StartsWith("/") AndAlso Directory.Exists(forced) Then Return forced
            Try
                Dim cwd = Directory.GetCurrentDirectory()
                If forced <> "exe" AndAlso cwd <> "/" AndAlso Directory.Exists(cwd) AndAlso NativeBridge.access(cwd, NativeBridge.X_OK Or NativeBridge.R_OK) = 0 Then
                    Return cwd
                End If
            Catch
            End Try
            Try
                Dim d = Path.GetDirectoryName(Path.GetFullPath(exePath))
                If Not String.IsNullOrEmpty(d) AndAlso Directory.Exists(d) AndAlso NativeBridge.access(d, NativeBridge.X_OK Or NativeBridge.R_OK) = 0 Then Return d
            Catch
            End Try
            Return "/"
        End Function

        Public Function LaunchExe(exePath As String, extraArgs As String(), Optional emitMarks As Boolean = False) As Integer
            If String.IsNullOrEmpty(exePath) OrElse Not File.Exists(exePath) Then
                Console.Error.WriteLine($"olympium-wine-exec: file not found: {exePath}")
                Return 1
            End If
            exePath = Path.GetFullPath(exePath)
            Dim wineBin = WineBinary()
            If String.IsNullOrEmpty(wineBin) Then
                Console.Error.WriteLine("olympium-wine-exec: Wine is not installed on this system.")
                Return 3
            End If

            Dim machine = ReadPeMachine(exePath)
            If machine <> 0 Then
                Dim why = ""
                If Not CanRunMachine(machine, why) Then
                    Console.Error.WriteLine($"olympium-wine-exec: {why}")
                    Return 3
                End If
            End If

            ' --- display: Xwayland through the compositor, else Wine's own Wayland driver ---
            Dim isGui = exePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) OrElse ReadPeSubsystem(exePath) <> 3
            Dim wlDir = "", wlName = ""
            Dim haveWayland = FindWaylandSocket(wlDir, wlName)
            Dim xwait = EnvInt("OLYMPIUM_WINE_XWAIT", If(haveWayland, 20, 0))
            Dim xdisplay = WaitForXDisplay(xwait)
            Dim useWineWayland = False
            If String.IsNullOrEmpty(xdisplay) AndAlso haveWayland AndAlso HasWineWayland() Then useWineWayland = True
            If String.IsNullOrEmpty(xdisplay) AndAlso Not useWineWayland AndAlso isGui Then
                Console.Error.WriteLine($"olympium-wine-exec: {exePath} was not started. No Xwayland display is running and this Wine has no Wayland driver.")
                Return 3
            End If

            Dim prefix = WinePrefixPath()
            Dim t0 = Environment.TickCount64
            Dim prefixMs As Long = 0
            Dim state = PreparePrefix(prefix, prefixMs)

            Dim env As New Dictionary(Of String, String) From {
                {"WINEPREFIX", prefix},
                {"WINEDLLOVERRIDES", If(useWineWayland, "mscoree,mshtml=;winex11.drv=d", "mscoree,mshtml=")},
                {"WINEDEBUG", EnvOr("WINEDEBUG", "-all")},
                {"WINEARCH", Nothing}
            }
            If String.IsNullOrEmpty(Environment.GetEnvironmentVariable("HOME")) Then
                env("HOME") = If(NativeBridge.geteuid() = 0, "/root", "/tmp")
            End If
            If Not String.IsNullOrEmpty(xdisplay) Then
                env("DISPLAY") = xdisplay
            Else
                env("DISPLAY") = Nothing
            End If
            If haveWayland Then
                env("WAYLAND_DISPLAY") = wlName
                env("XDG_RUNTIME_DIR") = wlDir
            End If

            ' The prefix must be complete before anything else uses it: a server
            ' started first in an empty prefix leaves Wine without a Windows directory.
            Dim initDetail = ""
            Dim initWatch = Stopwatch.StartNew()
            If Not EnsurePrefixInitialised(prefix, env, initDetail) Then
                Console.Error.WriteLine($"olympium-wine-exec: {exePath} was not started. The Wine prefix could not be built: {initDetail}")
                Return 4
            End If
            If state = "fresh" Then
                state = "built"
                prefixMs = initWatch.ElapsedMilliseconds
            End If
            EnsureExchangeDrive(prefix, state)

            Dim idleSec = EnvInt("OLYMPIUM_WINE_IDLE", 60)
            Dim t1 = Environment.TickCount64
            KeepWineServer(prefix, idleSec)
            Dim t2 = Environment.TickCount64

            If emitMarks Then
                Console.WriteLine("engine wine")
                Console.WriteLine($"wine_prefix {state}")
                Console.WriteLine($"wine_prefix_ms {prefixMs}")
                Console.WriteLine($"wine_server_ms {t2 - t1}")
                Console.WriteLine($"launch_start_ms {t0}")
                Console.Out.Flush()
                Try
                    Dim markPath = Path.Combine(DeskRoot(), "wine-launch-marks")
                    Directory.CreateDirectory(DeskRoot())
                    File.WriteAllText(markPath,
                        $"launch_start_ms {t0}" & vbLf &
                        $"wine_prefix {state}" & vbLf &
                        $"wine_prefix_ms {prefixMs}" & vbLf &
                        $"wine_server_ms {t2 - t1}" & vbLf)
                Catch
                End Try
            End If

            Dim argv As New List(Of String)()
            Dim host = UnameMachine()
            If (host = "aarch64" OrElse host = "arm64") AndAlso (machine = &H8664US OrElse machine = &H14CUS) Then
                Dim box64 = FindInPath("box64")
                If Not String.IsNullOrEmpty(box64) Then
                    argv.Add(box64)
                ElseIf IsExecutable("/usr/bin/qemu-x86_64-static") Then
                    argv.Add("/usr/bin/qemu-x86_64-static")
                End If
            End If
            argv.Add(wineBin)
            If exePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) Then
                argv.Add("msiexec")
                argv.Add("/i")
            End If
            argv.Add(exePath)
            If extraArgs IsNot Nothing Then
                For Each a In extraArgs
                    If a.StartsWith("/") AndAlso File.Exists(a) Then
                        argv.Add("Z:" & a.Replace("/"c, "\"c))
                    Else
                        argv.Add(a)
                    End If
                Next
            End If

            Dim rc = RunPassthrough(argv, env, ChooseWorkDir(exePath))
            SyncInstalledShortcuts(prefix)
            Return rc
        End Function

        Public Function Run(args As String()) As Integer
            If args.Length >= 1 AndAlso args(0) = "--register-binfmt" Then
                EnsureBinfmtRegistered()
                Return 0
            End If
            If args.Length = 0 Then
                Console.Error.WriteLine("Usage: olympium-wine-exec PROGRAM.exe [ARG...]")
                Return 2
            End If
            Dim rest As String() = If(args.Length > 1, args.Skip(1).ToArray(), Array.Empty(Of String)())
            Return LaunchExe(args(0), rest, emitMarks:=False)
        End Function

    End Module

End Namespace
