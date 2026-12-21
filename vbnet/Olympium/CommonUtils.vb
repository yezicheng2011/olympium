' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' Shared utilities for Olympium VB.NET tools and desktop apps: process running,
' hashing, atomic JSON/file helpers, path discovery, and PE/ELF inspection.

Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Text
Imports System.Text.Json
Imports System.Threading

Namespace Olympium

    Public Structure CmdResult
        Public ExitCode As Integer
        Public Output As String
        Public TimedOut As Boolean
    End Structure

    Public Module CommonUtils

        Public Function EnvOr(name As String, Optional fallback As String = "") As String
            Dim v = Environment.GetEnvironmentVariable(name)
            Return If(String.IsNullOrEmpty(v), fallback, v)
        End Function

        ' The live session (run-session) exports OLYMPIUM_DESK_HOME, but a program
        ' started from a console, over ssh, or by binfmt_misc does not inherit it.
        ' On an Olympium system the session's state directory is the one every
        ' tool must use, otherwise a second, empty Wine prefix is created under
        ' /root and the program starts in a half-built one.
        Public Const SessionDeskRoot As String = "/var/lib/olympium/desk"

        Private Function SessionDeskUsable() As Boolean
            Try
                Return Directory.Exists(SessionDeskRoot) AndAlso NativeBridge.access(SessionDeskRoot, NativeBridge.W_OK) = 0
            Catch
                Return False
            End Try
        End Function

        Public Function DeskRoot() As String
            Dim env = Environment.GetEnvironmentVariable("OLYMPIUM_DESK_HOME")
            If Not String.IsNullOrEmpty(env) Then Return env
            If SessionDeskUsable() Then Return SessionDeskRoot
            Dim home = EnvOr("HOME", "/tmp")
            Return Path.Combine(home, ".local", "share", "olympium-desk")
        End Function

        Public Function AppsDir() As String
            Dim env = Environment.GetEnvironmentVariable("OLYMPIUM_DESK_HOME")
            If Not String.IsNullOrEmpty(env) Then Return Path.Combine(env, "applications")
            If SessionDeskUsable() Then Return Path.Combine(SessionDeskRoot, "applications")
            Dim home = EnvOr("HOME", "/tmp")
            Return Path.Combine(home, ".local", "share", "applications")
        End Function

        ' Mount point of the data disk set up by olympium-storage, or "" when the
        ' system has none and everything lives in the RAM overlay.
        Public Function DataDir() As String
            Try
                Dim note = EnvOr("OLYMPIUM_STORAGE_STATE", "/run/olympium") & "/data-dir"
                If File.Exists(note) Then
                    Dim d = File.ReadAllText(note).Trim()
                    If d.StartsWith("/") AndAlso Directory.Exists(d) Then Return d
                End If
            Catch
            End Try
            Return ""
        End Function

        Public Function HomeDirFromPasswd() As String
            Try
                Dim uid = NativeBridge.getuid().ToString()
                For Each line In File.ReadLines("/etc/passwd")
                    Dim f = line.Split(":"c)
                    If f.Length >= 6 AndAlso f(2) = uid AndAlso f(5).StartsWith("/") Then Return f(5)
                Next
            Catch
            End Try
            Return ""
        End Function

        ' The Darling prefix (DPREFIX) to use, from /usr/libexec/dev-desktop/olympium-darling-prefix
        ' (the one place that decides it; the /usr/local/bin/darling wrapper uses it too).
        ' Darling's upper directory must not be on an overlay, and /root and /var/lib/olympium
        ' are on overlays in a live boot. The fallback applies the same rule for a source tree
        ' without the helper. Returns "" to leave Darling's own default (~/.darling).
        Public Function DarlingPrefix() As String
            Dim helper = EnvOr("OLYMPIUM_DARLING_PREFIX_HELPER", "/usr/libexec/dev-desktop/olympium-darling-prefix")
            If IsExecutable(helper) Then
                Dim r = RunCmd({helper}, 15)
                Dim lines = r.Output.Split({vbLf(0), vbCr(0)}, StringSplitOptions.RemoveEmptyEntries)
                If r.ExitCode = 0 AndAlso lines.Length > 0 AndAlso lines(lines.Length - 1).StartsWith("/") Then
                    Return lines(lines.Length - 1).Trim()
                End If
            End If
            Dim data = DataDir()
            If Not String.IsNullOrEmpty(data) Then
                Try
                    Dim baseDir = Path.Combine(data, "darling")
                    Directory.CreateDirectory(baseDir)
                    Dim dir = Path.Combine(baseDir, "u" & NativeBridge.getuid().ToString())
                    Directory.CreateDirectory(dir)
                    NativeBridge.chmod(dir, &H1C0UI)
                    Return Path.Combine(dir, "prefix")
                Catch
                End Try
            End If
            Return ""
        End Function

        ' Free bytes on the file system holding a path, or -1 when unknown.
        Public Function FreeBytes(path As String) As Long
            Try
                Dim p = path
                While Not String.IsNullOrEmpty(p) AndAlso Not Directory.Exists(p)
                    p = System.IO.Path.GetDirectoryName(p)
                End While
                If String.IsNullOrEmpty(p) Then Return -1
                Return New DriveInfo(p).AvailableFreeSpace
            Catch
                Return -1
            End Try
        End Function

        Public Function IsNoSpace(ex As Exception) As Boolean
            Dim e = ex
            While e IsNot Nothing
                If e.Message.IndexOf("No space left on device", StringComparison.OrdinalIgnoreCase) >= 0 Then Return True
                e = e.InnerException
            End While
            Return False
        End Function

        Public Function NoSpaceHint() As String
            Return "No space left on device. The live system keeps its writes in RAM. Attach a blank virtual disk of at least 8 GiB " &
                   "(or one labelled OLYMPIUM-DATA) and reboot; olympium-storage then moves Wine, Android and interop state onto it."
        End Function

        Public Function IsExecutable(path As String) As Boolean
            If String.IsNullOrEmpty(path) Then Return False
            Return NativeBridge.access(path, NativeBridge.X_OK) = 0
        End Function

        Public Function FindInPath(name As String) As String
            If String.IsNullOrEmpty(name) Then Return ""
            If name.Contains("/"c) Then
                Return If(IsExecutable(name), name, "")
            End If
            Dim pathEnv = EnvOr("PATH", "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin")
            For Each dirPath In pathEnv.Split(":"c, StringSplitOptions.RemoveEmptyEntries)
                Dim cand = Path.Combine(dirPath, name)
                If IsExecutable(cand) Then Return cand
            Next
            Return ""
        End Function

        Public Function ShQuote(s As String) As String
            If s Is Nothing Then Return "''"
            Return "'" & s.Replace("'", "'""'""'") & "'"
        End Function

        Public Function RunCmd(argv As IList(Of String), Optional timeoutSec As Integer = 60,
                               Optional extraEnv As IDictionary(Of String, String) = Nothing,
                               Optional workDir As String = Nothing,
                               Optional monitor As Action = Nothing) As CmdResult
            Dim res As New CmdResult With {.ExitCode = -1, .Output = "", .TimedOut = False}
            If argv Is Nothing OrElse argv.Count = 0 Then Return res
            Dim psi As New ProcessStartInfo With {
                .FileName = argv(0),
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }
            If Not String.IsNullOrEmpty(workDir) Then psi.WorkingDirectory = workDir
            For i As Integer = 1 To argv.Count - 1
                psi.ArgumentList.Add(argv(i))
            Next
            If extraEnv IsNot Nothing Then
                For Each kv In extraEnv
                    If kv.Value Is Nothing Then
                        psi.Environment.Remove(kv.Key)
                    Else
                        psi.Environment(kv.Key) = kv.Value
                    End If
                Next
            End If
            Using p As New Process With {.StartInfo = psi}
                Dim sb As New StringBuilder()
                Dim syncLockObj As New Object()
                AddHandler p.OutputDataReceived, Sub(s, e)
                                                     If e.Data IsNot Nothing Then
                                                         SyncLock syncLockObj
                                                             sb.AppendLine(e.Data)
                                                         End SyncLock
                                                     End If
                                                 End Sub
                AddHandler p.ErrorDataReceived, Sub(s, e)
                                                    If e.Data IsNot Nothing Then
                                                        SyncLock syncLockObj
                                                            sb.AppendLine(e.Data)
                                                        End SyncLock
                                                    End If
                                                End Sub
                Try
                    p.Start()
                Catch ex As Exception
                    res.ExitCode = 127
                    res.Output = ex.Message
                    Return res
                End Try
                p.BeginOutputReadLine()
                p.BeginErrorReadLine()
                Dim sw = Stopwatch.StartNew()
                Dim timeoutMs = If(timeoutSec > 0, CLng(timeoutSec) * 1000L, Long.MaxValue)
                While Not p.WaitForExit(200)
                    If monitor IsNot Nothing Then
                        Try
                            monitor()
                        Catch
                            Try : p.Kill(True) : Catch : End Try
                            Throw
                        End Try
                    End If
                    If sw.ElapsedMilliseconds >= timeoutMs Then
                        res.TimedOut = True
                        Try : p.Kill(True) : Catch : End Try
                        Exit While
                    End If
                End While
                If Not res.TimedOut Then
                    ' WaitForExit() with no argument also waits for end-of-file on the
                    ' redirected pipes. A background daemon the command started (darling's
                    ' darlingserver, hdc's server) inherits them and keeps them open for
                    ' good, which hung every caller. Collect the rest of the output for a
                    ' moment, then go on.
                    Dim drain = Threading.Tasks.Task.Run(Sub() p.WaitForExit())
                    drain.Wait(1500)
                    res.ExitCode = p.ExitCode
                End If
                SyncLock syncLockObj
                    res.Output = sb.ToString()
                End SyncLock
            End Using
            Return res
        End Function

        Public Function RunPassthrough(argv As IList(Of String),
                                       Optional extraEnv As IDictionary(Of String, String) = Nothing,
                                       Optional workDir As String = Nothing) As Integer
            If argv Is Nothing OrElse argv.Count = 0 Then Return 127
            Dim psi As New ProcessStartInfo With {
                .FileName = argv(0),
                .UseShellExecute = False
            }
            If Not String.IsNullOrEmpty(workDir) Then psi.WorkingDirectory = workDir
            For i As Integer = 1 To argv.Count - 1
                psi.ArgumentList.Add(argv(i))
            Next
            If extraEnv IsNot Nothing Then
                For Each kv In extraEnv
                    If kv.Value Is Nothing Then
                        psi.Environment.Remove(kv.Key)
                    Else
                        psi.Environment(kv.Key) = kv.Value
                    End If
                Next
            End If
            Try
                Using p = Process.Start(psi)
                    If p Is Nothing Then Return 127
                    p.WaitForExit()
                    Return p.ExitCode
                End Using
            Catch
                Return 127
            End Try
        End Function

        Public Function SpawnDetached(argv As IList(Of String),
                                      Optional extraEnv As IDictionary(Of String, String) = Nothing) As Boolean
            If argv Is Nothing OrElse argv.Count = 0 Then Return False
            Dim psi As New ProcessStartInfo With {
                .FileName = argv(0),
                .UseShellExecute = False
            }
            For i As Integer = 1 To argv.Count - 1
                psi.ArgumentList.Add(argv(i))
            Next
            If extraEnv IsNot Nothing Then
                For Each kv In extraEnv
                    If kv.Value Is Nothing Then
                        psi.Environment.Remove(kv.Key)
                    Else
                        psi.Environment(kv.Key) = kv.Value
                    End If
                Next
            End If
            Try
                Process.Start(psi)
                Return True
            Catch
                Return False
            End Try
        End Function

        Public Function FileDigest(filePath As String, algorithm As String) As String
            Using fs = File.OpenRead(filePath)
                Dim hashBytes As Byte()
                Select Case algorithm.ToLowerInvariant()
                    Case "sha1"
                        Using h = SHA1.Create()
                            hashBytes = h.ComputeHash(fs)
                        End Using
                    Case Else
                        Using h = SHA256.Create()
                            hashBytes = h.ComputeHash(fs)
                        End Using
                End Select
                Return Convert.ToHexString(hashBytes).ToLowerInvariant()
            End Using
        End Function

        Public Function BytesDigestSha256(text As String) As String
            Dim data = Encoding.UTF8.GetBytes(text)
            Return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()
        End Function

        Public Function RandomHex(numBytes As Integer) As String
            Dim buf(numBytes - 1) As Byte
            RandomNumberGenerator.Fill(buf)
            Return Convert.ToHexString(buf).ToLowerInvariant()
        End Function

        Public Sub AtomicWriteText(path As String, content As String, Optional mode As UInteger = &H1A4UI)
            Dim dir = System.IO.Path.GetDirectoryName(path)
            If Not String.IsNullOrEmpty(dir) Then Directory.CreateDirectory(dir)
            Dim tmp = path & ".tmp-" & RandomHex(6)
            File.WriteAllText(tmp, content, New UTF8Encoding(False))
            NativeBridge.chmod(tmp, mode)
            File.Move(tmp, path, True)
        End Sub

        Public Function UnameMachine() As String
            Dim env = Environment.GetEnvironmentVariable("OLYMPIUM_HOST_MACHINE")
            If Not String.IsNullOrEmpty(env) Then Return env
            Dim r = RunCmd({"uname", "-m"}, 5)
            If r.ExitCode = 0 Then Return r.Output.Trim()
            Return RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        End Function

        Public Function UnameRelease() As String
            Dim r = RunCmd({"uname", "-r"}, 5)
            If r.ExitCode = 0 Then Return r.Output.Trim()
            Return Environment.OSVersion.VersionString
        End Function

        Public Function ReadPeMachine(path As String) As UShort
            Try
                Using fs = File.OpenRead(path)
                    Dim hdr(63) As Byte
                    If fs.Read(hdr, 0, 64) <> 64 Then Return 0
                    If hdr(0) <> AscW("M"c) OrElse hdr(1) <> AscW("Z"c) Then Return 0
                    Dim lfanew As Long = CLng(hdr(&H3C)) Or (CLng(hdr(&H3D)) << 8) Or (CLng(hdr(&H3E)) << 16) Or (CLng(hdr(&H3F)) << 24)
                    If lfanew < 64 OrElse lfanew > 1024 * 1024 Then Return 0
                    fs.Seek(lfanew, SeekOrigin.Begin)
                    Dim pe(5) As Byte
                    If fs.Read(pe, 0, 6) <> 6 Then Return 0
                    If pe(0) <> AscW("P"c) OrElse pe(1) <> AscW("E"c) OrElse pe(2) <> 0 OrElse pe(3) <> 0 Then Return 0
                    Return CUShort(CInt(pe(4)) Or (CInt(pe(5)) << 8))
                End Using
            Catch
                Return 0
            End Try
        End Function

        Public Function IsRealPe(path As String) As Boolean
            Return ReadPeMachine(path) <> 0
        End Function

        Public Function PeMachineName(machine As UShort) As String
            Select Case machine
                Case &H14CUS : Return "32-bit x86"
                Case &H8664US : Return "64-bit x86"
                Case &HAA64US : Return "64-bit ARM"
                Case &H1C0US, &H1C4US : Return "32-bit ARM"
                Case Else : Return "an unknown CPU"
            End Select
        End Function

        Private Function X11SocketExists(num As String) As Boolean
            Dim dir = EnvOr("OLYMPIUM_X11_DIR", "/tmp/.X11-unix")
            Return File.Exists(dir & "/X" & num)
        End Function

        ' The compositor writes the X display it started to
        ' $XDG_RUNTIME_DIR/olympium-xdisplay (":1", or "none" when this session
        ' has no Xwayland). Returns "" while the file is absent.
        Public Function XDisplayNote() As String
            Dim dirs As New List(Of String)()
            Dim xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            If Not String.IsNullOrEmpty(xdg) Then dirs.Add(xdg)
            dirs.Add(EnvOr("OLYMPIUM_RUN_DIR", "/run/dev-desktop"))
            For Each d In dirs
                For Each fileName In {"olympium-xdisplay", "xwayland-display"}
                    Try
                        Dim f = Path.Combine(d, fileName)
                        If File.Exists(f) Then
                            Dim v = File.ReadAllText(f).Trim()
                            If v.Length > 0 Then Return v
                        End If
                    Catch
                    End Try
                Next
            Next
            Return ""
        End Function

        Public Function FindXDisplay() As String
            Dim env = Environment.GetEnvironmentVariable("DISPLAY")
            If Not String.IsNullOrEmpty(env) AndAlso env.StartsWith(":") Then
                Dim num = env.Substring(1).Split("."c)(0)
                If X11SocketExists(num) Then Return env
            End If
            Dim d = XDisplayNote()
            If d.StartsWith(":") Then
                Dim num = d.Substring(1).Split("."c)(0)
                If X11SocketExists(num) Then Return d
            End If
            For i As Integer = 0 To 9
                If X11SocketExists(i.ToString()) Then
                    Return ":" & i.ToString()
                End If
            Next
            Return ""
        End Function

        ' Waits for the session's Xwayland. A program started by binfmt_misc during
        ' boot can run before the compositor has finished starting it. Returns ""
        ' on timeout, or at once when the session says it has no X display.
        Public Function WaitForXDisplay(seconds As Integer) As String
            Dim deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, seconds))
            Do
                Dim d = FindXDisplay()
                If Not String.IsNullOrEmpty(d) Then Return d
                If XDisplayNote() = "none" Then Return ""
                If DateTime.UtcNow >= deadline Then Return ""
                Thread.Sleep(250)
            Loop
        End Function

        ' The compositor's Wayland socket: WAYLAND_DISPLAY and XDG_RUNTIME_DIR when
        ' they point at a socket, otherwise the session's default location.
        Public Function FindWaylandSocket(ByRef runtimeDir As String, ByRef name As String) As Boolean
            Dim xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            Dim wl = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")
            Dim dirs As New List(Of String)()
            If Not String.IsNullOrEmpty(xdg) Then dirs.Add(xdg)
            dirs.Add(EnvOr("OLYMPIUM_RUN_DIR", "/run/dev-desktop"))
            Dim names As New List(Of String)()
            If Not String.IsNullOrEmpty(wl) Then names.Add(wl)
            names.Add("wayland-0")
            names.Add("wayland-1")
            For Each d In dirs
                For Each n In names
                    If File.Exists(Path.Combine(d, n)) Then
                        runtimeDir = d
                        name = n
                        Return True
                    End If
                Next
            Next
            Return False
        End Function

        ' PE optional-header Subsystem: 2 = Windows GUI, 3 = Windows console, 0 = unknown.
        Public Function ReadPeSubsystem(path As String) As UShort
            Try
                Using fs = File.OpenRead(path)
                    Dim hdr(63) As Byte
                    If fs.Read(hdr, 0, 64) <> 64 Then Return 0
                    Dim lfanew As Long = CLng(hdr(&H3C)) Or (CLng(hdr(&H3D)) << 8) Or (CLng(hdr(&H3E)) << 16) Or (CLng(hdr(&H3F)) << 24)
                    If lfanew < 64 OrElse lfanew > 1024 * 1024 Then Return 0
                    ' PE signature (4) + COFF header (20) + optional header; Subsystem is at +68.
                    fs.Seek(lfanew + 24 + 68, SeekOrigin.Begin)
                    Dim sub2(1) As Byte
                    If fs.Read(sub2, 0, 2) <> 2 Then Return 0
                    Return CUShort(CInt(sub2(0)) Or (CInt(sub2(1)) << 8))
                End Using
            Catch
                Return 0
            End Try
        End Function

        Public Function RealPath(p As String) As String
            If String.IsNullOrEmpty(p) Then Return ""
            Try
                Dim full = Path.GetFullPath(p)
                Dim info As FileSystemInfo = If(Directory.Exists(full), CType(New DirectoryInfo(full), FileSystemInfo), New FileInfo(full))
                Dim resolved = info.ResolveLinkTarget(True)
                If resolved IsNot Nothing Then Return resolved.FullName
                Return full
            Catch
                Return p
            End Try
        End Function

        Public Function ResolveDragonIconPng() As String
            Dim candidates = {
                "/usr/share/olympium/olympium-transparent-1024.png",
                "/usr/share/icons/hicolor/256x256/apps/olympium.png",
                "branding/icons/olympium-transparent-1024.png",
                "../branding/icons/olympium-transparent-1024.png"
            }
            For Each c In candidates
                If File.Exists(c) Then Return c
            Next
            Return ""
        End Function

    End Module

End Namespace
