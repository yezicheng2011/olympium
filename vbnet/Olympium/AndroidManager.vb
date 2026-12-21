' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' Managed Android 17 + microG + scrcpy runtime controller (olympium-android) in VB.NET (.NET 8).
' Uses the offline bundled /opt/olympium/android runtime (emulator, platform-tools/adb,
' system-images/android-37.0, scrcpy, microG) with automatic fallback to system tools.

Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.IO
Imports System.IO.Compression
Imports System.Linq
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading

Namespace Olympium

    Public Module AndroidManager
        Private ReadOnly PackageRegex As New Regex("^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled)
        ' "" means choose: the packed layer, else the first-use download on the data disk.
        Private _runtimeDir As String = ""
        Private _pinsPath As String = "/usr/libexec/dev-desktop/android-runtime-pins.json"
        Public Const PackedRuntimeDir As String = "/opt/olympium/android"
        Public Const ProvisionedRuntimeDir As String = "/var/lib/olympium/android-runtime"

        Public Function ProvisionDir() As String
            Return EnvOr("OLYMPIUM_ANDROID_PROVISION_DIR", ProvisionedRuntimeDir)
        End Function
        Private Const RuntimeNeedBytes As Long = 6L * 1024 * 1024 * 1024
        Private Const AvdMinFreeBytes As Long = 3L * 1024 * 1024 * 1024

        Private Function SystemImageDir(rt As String) As String
            Return Path.Combine(rt, "system-images", "android-37.0", "default", "x86_64")
        End Function

        Public Function RuntimeComplete(rt As String) As Boolean
            Return IsExecutable(Path.Combine(rt, "emulator", "emulator")) AndAlso
                   File.Exists(Path.Combine(SystemImageDir(rt), "system.img"))
        End Function

        ' The Android runtime in use: --runtime / OLYMPIUM_ANDROID_ROOT, else the one
        ' packed into the image (/opt/olympium/android), else the one downloaded on
        ' first use onto the data disk.
        Public Function Rt() As String
            If Not String.IsNullOrEmpty(_runtimeDir) Then Return _runtimeDir
            Dim forced = Environment.GetEnvironmentVariable("OLYMPIUM_ANDROID_ROOT")
            If Not String.IsNullOrEmpty(forced) Then Return forced
            If RuntimeComplete(PackedRuntimeDir) Then Return PackedRuntimeDir
            If RuntimeComplete(ProvisionDir()) Then Return ProvisionDir()
            Return PackedRuntimeDir
        End Function

        Private Function CmdlineHas(flag As String) As Boolean
            Try
                Return File.Exists("/proc/cmdline") AndAlso File.ReadAllText("/proc/cmdline").Contains(flag)
            Catch
                Return False
            End Try
        End Function

        Private Function TcgAllowed() As Boolean
            Return EnvOr("OLYMPIUM_ANDROID_ALLOW_TCG") = "1" OrElse CmdlineHas("olympium.androidtcg=1")
        End Function

        Public Function IsValidPackage(pkg As String) As Boolean
            Return Not String.IsNullOrEmpty(pkg) AndAlso PackageRegex.IsMatch(pkg)
        End Function

        Public Function FindTool(name As String) As String
            Dim envName = "OLYMPIUM_ANDROID_" & name.ToUpperInvariant()
            Dim env = Environment.GetEnvironmentVariable(envName)
            If Not String.IsNullOrEmpty(env) AndAlso IsExecutable(env) Then Return env
            If name = "adb" Then
                Dim bundled = Path.Combine(Rt(), "platform-tools", "adb")
                If IsExecutable(bundled) Then Return bundled
            ElseIf name = "scrcpy" Then
                For Each cand In {
                    Path.Combine(Rt(), "scrcpy", "scrcpy"),
                    "/usr/local/bin/scrcpy",
                    "/usr/bin/scrcpy"
                }
                    If IsExecutable(cand) Then Return cand
                Next
            End If
            Dim p = FindInPath(name)
            If String.IsNullOrEmpty(p) Then
                Throw New InvalidOperationException($"Android component is not installed: {name}")
            End If
            Return p
        End Function

        Private Function Adb(serial As String, args As IList(Of String), Optional timeoutSec As Integer = 60, Optional check As Boolean = True) As String
            Dim argv As New List(Of String) From {FindTool("adb"), "-s", serial}
            argv.AddRange(args)
            Dim res = RunCmd(argv, timeoutSec)
            If res.TimedOut Then Throw New InvalidOperationException($"Android tool timed out: adb {String.Join(" ", args)}")
            If check AndAlso res.ExitCode <> 0 Then
                Dim tail = If(res.Output.Length > 1500, res.Output.Substring(res.Output.Length - 1500), res.Output).Trim()
                Throw New InvalidOperationException(If(String.IsNullOrEmpty(tail), "adb command failed", tail))
            End If
            Return res.Output
        End Function

        Public Function InspectApk(apkPath As String, rootDir As String) As Dictionary(Of String, Object)
            Dim apk = RealPath(apkPath)
            If Not File.Exists(apk) OrElse New FileInfo(apk).Length > 1024L * 1024L * 1024L Then
                Throw New InvalidOperationException("Not a supported standalone APK")
            End If
            Dim abis As New SortedSet(Of String)(StringComparer.Ordinal)
            Using zip = ZipFile.OpenRead(apk)
                If zip.GetEntry("AndroidManifest.xml") Is Nothing Then
                    Throw New InvalidOperationException("APK has no Android manifest")
                End If
                Dim abiRe As New Regex("^lib/([A-Za-z0-9_-]+)/[^/]+\.so$")
                For Each e In zip.Entries
                    Dim m = abiRe.Match(e.FullName)
                    If m.Success Then abis.Add(m.Groups(1).Value)
                Next
            End Using

            Dim aapt = FindTool("aapt")
            Dim badging = RunCmd({aapt, "dump", "badging", apk}, 60)
            If badging.ExitCode <> 0 Then Throw New InvalidOperationException("aapt failed: " & badging.Output.Trim())

            Dim pkg = ""
            Dim verCode As Long = 0
            Dim verName = ""
            Dim label = ""
            Dim minSdk = 1
            Dim bestDensity = -1
            Dim iconMember = ""
            Dim pkgRe As New Regex("^package: name='([^']+)' versionCode='([^']*)' versionName='([^']*)'")
            Dim lblRe As New Regex("^application-label:'(.*)'$")
            Dim sdkRe As New Regex("^sdkVersion:'(\d+)'$")
            Dim iconRe As New Regex("^application-icon-(\d+):'([^']+)'$")

            For Each rawLine In badging.Output.Split(vbLf)
                Dim line = rawLine.TrimEnd(vbCr(0))
                Dim m = pkgRe.Match(line)
                If String.IsNullOrEmpty(pkg) AndAlso m.Success Then
                    pkg = m.Groups(1).Value
                    Long.TryParse(m.Groups(2).Value, verCode)
                    verName = m.Groups(3).Value
                ElseIf String.IsNullOrEmpty(label) Then
                    Dim lm = lblRe.Match(line)
                    If lm.Success Then label = lm.Groups(1).Value
                End If
                Dim sm = sdkRe.Match(line)
                If sm.Success Then Integer.TryParse(sm.Groups(1).Value, minSdk)
                Dim im = iconRe.Match(line)
                If im.Success Then
                    Dim d = Integer.Parse(im.Groups(1).Value)
                    If d > bestDensity Then
                        bestDensity = d
                        iconMember = im.Groups(2).Value
                    End If
                End If
            Next

            If Not IsValidPackage(pkg) Then Throw New InvalidOperationException("Invalid Android package identity")
            Dim cleanName = If(String.IsNullOrWhiteSpace(label), pkg, label.Trim())
            Dim sha = FileDigest(apk, "sha256")
            Dim iconOut = ""
            If Not String.IsNullOrEmpty(iconMember) AndAlso iconMember.EndsWith(".png", StringComparison.OrdinalIgnoreCase) Then
                Try
                    Dim previews = Path.Combine(rootDir, "android", "previews")
                    Directory.CreateDirectory(previews)
                    Using zip = ZipFile.OpenRead(apk)
                        Dim ent = zip.GetEntry(iconMember)
                        If ent IsNot Nothing AndAlso ent.Length <= 4 * 1024 * 1024 Then
                            iconOut = Path.Combine(previews, sha & ".png")
                            ent.ExtractToFile(iconOut, True)
                        End If
                    End Using
                Catch
                    iconOut = ""
                End Try
            End If

            Return New Dictionary(Of String, Object) From {
                {"ok", True},
                {"package", pkg},
                {"name", cleanName},
                {"version", verName},
                {"version_code", verCode},
                {"id", "android-" & BytesDigestSha256(pkg).Substring(0, 16)},
                {"sha", sha},
                {"icon", iconOut},
                {"min_sdk", minSdk},
                {"native_abis", abis.ToList()},
                {"scrcpy_ready", Not String.IsNullOrEmpty(FindToolSafe("scrcpy"))},
                {"runtime_present", RuntimeComplete(Rt())},
                {"runtime_dir", Rt()},
                {"needs_runtime_download", Not RuntimeComplete(Rt()) AndAlso
                                           String.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLYMPIUM_ANDROID_SERIAL"))}
            }
        End Function

        Private Function FindToolSafe(name As String) As String
            Try
                Return FindTool(name)
            Catch
                Return ""
            End Try
        End Function

        Public Function MicroGDir() As String
            Dim d = Path.Combine(Rt(), "microg")
            If File.Exists(Path.Combine(d, "com.google.android.gms.apk")) Then Return d
            Dim packed = Path.Combine(PackedRuntimeDir, "microg")
            If File.Exists(Path.Combine(packed, "com.google.android.gms.apk")) Then Return packed
            Return d
        End Function

        ' ---------------------------------------------------------------- first-use download

        Private Sub Progress(msg As String)
            Console.Error.WriteLine("olympium-android: " & msg)
            Console.Error.Flush()
        End Sub

        Private Function DownloadPinned(rec As JsonElement, cache As String) As String
            Dim url = rec.GetProperty("url").GetString()
            Dim size = rec.GetProperty("size").GetInt64()
            Dim algo = rec.GetProperty("algorithm").GetString()
            Dim sum = rec.GetProperty("checksum").GetString().ToLowerInvariant()
            If Not url.StartsWith("https://", StringComparison.Ordinal) Then
                Throw New InvalidOperationException("Refusing a non-HTTPS Android download: " & url)
            End If
            Dim target = Path.Combine(cache, sum)
            Dim part = target & ".part"
            If Not File.Exists(target) Then
                Progress("downloading " & rec.GetProperty("path").GetString() & $" ({size \ 1048576} MB)")
                Dim curl = FindInPath("curl")
                If String.IsNullOrEmpty(curl) Then Throw New InvalidOperationException("curl is required to download the Android runtime")
                Dim dl = RunCmd({curl, "-fL", "--proto", "=https", "--tlsv1.2", "--retry", "5", "--retry-delay", "3", "-C", "-", "-sS", "-o", part, url}, 7200)
                If dl.TimedOut OrElse dl.ExitCode <> 0 Then
                    Throw New InvalidOperationException("Android runtime download failed: " & dl.Output.Trim())
                End If
                If New FileInfo(part).Length <> size OrElse FileDigest(part, algo) <> sum Then
                    File.Delete(part)
                    Throw New InvalidOperationException("Android publisher checksum mismatch: " & rec.GetProperty("path").GetString())
                End If
                File.Move(part, target, True)
            ElseIf New FileInfo(target).Length <> size OrElse FileDigest(target, algo) <> sum Then
                File.Delete(target)
                Throw New InvalidOperationException("Android publisher checksum mismatch: " & rec.GetProperty("path").GetString())
            End If
            Return target
        End Function

        ' Copies a zip member and leaves all-zero blocks as holes, so a 3 GB
        ' system image of mostly zeros does not use 3 GB of disk.
        Private Sub SparseExtract(entry As ZipArchiveEntry, dest As String)
            Directory.CreateDirectory(Path.GetDirectoryName(dest))
            Using src = entry.Open()
                Using output As New FileStream(dest, FileMode.Create, FileAccess.Write)
                    Dim buf(1048575) As Byte
                    Dim total As Long = 0
                    While True
                        Dim n = src.Read(buf, 0, buf.Length)
                        If n <= 0 Then Exit While
                        Dim zero = True
                        For i As Integer = 0 To n - 1
                            If buf(i) <> 0 Then
                                zero = False
                                Exit For
                            End If
                        Next
                        If zero Then
                            output.Seek(n, SeekOrigin.Current)
                        Else
                            output.Write(buf, 0, n)
                        End If
                        total += n
                    End While
                    output.SetLength(total)
                End Using
            End Using
        End Sub

        Private Sub ExtractPinned(archive As String, rec As JsonElement, stage As String)
            Dim destRel = rec.GetProperty("destination").GetString()
            Dim strip As Integer = 0
            Dim stripEl As JsonElement
            If rec.TryGetProperty("strip", stripEl) Then strip = stripEl.GetInt32()
            Dim baseDir = Path.GetFullPath(Path.Combine(stage, destRel))
            Directory.CreateDirectory(baseDir)
            Dim isZip = False
            Using fs = File.OpenRead(archive)
                Dim magic(1) As Byte
                isZip = fs.Read(magic, 0, 2) = 2 AndAlso magic(0) = AscW("P"c) AndAlso magic(1) = AscW("K"c)
            End Using
            If Not isZip Then
                Dim r = RunCmd({"tar", "-xzf", archive, "--strip-components=" & strip.ToString(), "-C", baseDir, "--no-same-owner"}, 900)
                If r.ExitCode <> 0 Then Throw New InvalidOperationException("tar failed: " & r.Output.Trim())
                Return
            End If
            Using zip = ZipFile.OpenRead(archive)
                For Each e In zip.Entries
                    Dim parts = e.FullName.Split("/"c, StringSplitOptions.RemoveEmptyEntries)
                    If parts.Any(Function(x) x = "..") OrElse e.FullName.StartsWith("/") Then
                        Throw New InvalidOperationException("Unsafe Android archive member: " & e.FullName)
                    End If
                    If parts.Length <= strip Then Continue For
                    Dim rel = String.Join("/", parts.Skip(strip))
                    Dim dest = Path.GetFullPath(Path.Combine(baseDir, rel))
                    If Not dest.StartsWith(baseDir, StringComparison.Ordinal) Then
                        Throw New InvalidOperationException("Unsafe Android archive member: " & e.FullName)
                    End If
                    If e.FullName.EndsWith("/") Then
                        Directory.CreateDirectory(dest)
                        Continue For
                    End If
                    SparseExtract(e, dest)
                    Dim mode = (e.ExternalAttributes >> 16) And &H1FF
                    NativeBridge.chmod(dest, If((mode And &H49) <> 0, &H1EDUI, &H1A4UI))
                Next
            End Using
        End Sub

        ' Downloads and unpacks the pinned runtime (emulator, platform-tools,
        ' system image, scrcpy, microG) onto the data disk. Used only when the image
        ' was built without the runtime layer.
        Public Sub EnsureRuntime()
            If RuntimeComplete(Rt()) Then Return
            If EnvOr("OLYMPIUM_ANDROID_NO_DOWNLOAD") = "1" Then
                Throw New InvalidOperationException($"Android 17 emulator or system image missing under {Rt()} and downloads are disabled.")
            End If
            If Not File.Exists(_pinsPath) Then
                Throw New InvalidOperationException($"Android 17 emulator or system image missing under {Rt()}; pins file {_pinsPath} is not installed.")
            End If
            Dim target = ProvisionDir()
            Dim free = FreeBytes(target)
            If free >= 0 AndAlso free < RuntimeNeedBytes Then
                Throw New InvalidOperationException(
                    $"The Android runtime needs about {RuntimeNeedBytes \ 1073741824} GiB to download and unpack and only {free \ 1048576} MB is free under {target}. " & NoSpaceHint())
            End If
            Dim pinsBytes = File.ReadAllBytes(_pinsPath)
            Dim marker = Path.Combine(target, "runtime-version.json")
            Dim parent = Path.GetDirectoryName(target)
            Directory.CreateDirectory(parent)
            Dim cache = Path.Combine(parent, "android-downloads")
            Directory.CreateDirectory(cache)
            Dim stage = target & ".stage"
            If Directory.Exists(stage) Then Directory.Delete(stage, True)
            Directory.CreateDirectory(stage)
            Try
                Using doc = JsonDocument.Parse(pinsBytes)
                    For Each rec In doc.RootElement.GetProperty("artifacts").EnumerateArray()
                        Dim archive = DownloadPinned(rec, cache)
                        Dim fmtEl As JsonElement
                        If rec.TryGetProperty("format", fmtEl) AndAlso fmtEl.GetString() = "apk" Then
                            Dim dest = Path.Combine(stage, rec.GetProperty("destination").GetString())
                            Directory.CreateDirectory(Path.GetDirectoryName(dest))
                            File.Copy(archive, dest, True)
                        Else
                            Progress("unpacking " & rec.GetProperty("path").GetString())
                            ExtractPinned(archive, rec, stage)
                        End If
                    Next
                End Using
                File.WriteAllBytes(Path.Combine(stage, "runtime-version.json"), pinsBytes)
                If Not RuntimeComplete(stage) Then
                    Throw New InvalidOperationException("The downloaded Android runtime is incomplete.")
                End If
                If Directory.Exists(target) Then Directory.Delete(target, True)
                Directory.Move(stage, target)
            Catch ex As Exception
                Try
                    If Directory.Exists(stage) Then Directory.Delete(stage, True)
                Catch
                End Try
                Throw
            End Try
            ' The downloads are not needed again once unpacked, and the disk is not infinite.
            Try : Directory.Delete(cache, True) : Catch : End Try
            Progress("Android runtime ready under " & target)
        End Sub

        ' ---------------------------------------------------------------- emulator

        Private Sub StartBundledEmulator(rootDir As String)
            Dim kvmOk = (NativeBridge.access("/dev/kvm", NativeBridge.R_OK Or NativeBridge.W_OK) = 0)
            Dim accel = If(kvmOk, "on", "off")
            If Not kvmOk AndAlso Not TcgAllowed() Then
                Throw New InvalidOperationException("Android 17 needs hardware virtualization (/dev/kvm). Give the VM nested KVM (host-passthrough CPU), or accept a very slow start with OLYMPIUM_ANDROID_ALLOW_TCG=1 or olympium.androidtcg=1 on the kernel command line.")
            End If
            EnsureRuntime()
            Dim rtd = Rt()
            Dim emuBin = Path.Combine(rtd, "emulator", "emulator")
            Dim sysImgDir = SystemImageDir(rtd)
            If Not IsExecutable(emuBin) OrElse Not File.Exists(Path.Combine(sysImgDir, "system.img")) Then
                Throw New InvalidOperationException($"Bundled Android 17 emulator or system image missing under {rtd}")
            End If

            Dim avdHome = Path.Combine(rootDir, "android", "avd")
            Dim avdDir = Path.Combine(avdHome, "olympium-android17.avd")
            Directory.CreateDirectory(avdDir)
            Dim free = FreeBytes(avdDir)
            If free >= 0 AndAlso free < AvdMinFreeBytes Then
                Throw New InvalidOperationException($"Only {free \ 1048576} MB is free for the Android user data under {avdDir}. " & NoSpaceHint())
            End If
            ' The data partition is sparse, but size it to the room there is.
            Dim dataBytes As Long = 6442450944L
            If free >= 0 Then dataBytes = Math.Max(2147483648L, Math.Min(dataBytes, free - 1610612736L))
            File.WriteAllText(Path.Combine(avdHome, "olympium-android17.ini"),
                $"avd.ini.encoding=UTF-8{vbLf}path={avdDir}{vbLf}target=android-37.0{vbLf}")
            File.WriteAllText(Path.Combine(avdDir, "config.ini"),
                "avd.ini.encoding=UTF-8" & vbLf &
                "abi.type=x86_64" & vbLf &
                "hw.cpu.arch=x86_64" & vbLf &
                "hw.cpu.ncore=2" & vbLf &
                "hw.ramSize=2048" & vbLf &
                "hw.lcd.width=360" & vbLf &
                "hw.lcd.height=640" & vbLf &
                "hw.lcd.density=160" & vbLf &
                "hw.gpu.enabled=yes" & vbLf &
                "hw.gpu.mode=swiftshader_indirect" & vbLf &
                "hw.keyboard=yes" & vbLf &
                $"image.sysdir.1={sysImgDir}/{vbLf}" &
                $"disk.dataPartition.size={dataBytes}{vbLf}" &
                "showDeviceFrame=no" & vbLf)

            Dim emuArgs As New List(Of String) From {
                "-avd", "olympium-android17", "-port", "5560", "-no-window", "-no-audio",
                "-no-snapshot", "-no-boot-anim", "-no-metrics", "-gpu", "swiftshader_indirect",
                "-feature", "-Vulkan", "-accel", accel
            }
            If Not kvmOk Then
                emuArgs.AddRange({"-cores", "2", "-memory", "2048"})
            End If
            Dim stateHome = Path.Combine(rootDir, "android", "home")
            Directory.CreateDirectory(stateHome)
            Dim script = "log=$1; shift; setsid ""$@"" </dev/null >>""$log"" 2>&1 &"
            Dim words As New List(Of String) From {"/bin/sh", "-c", script, "olympium-android", Path.Combine(avdHome, "emulator.log"), emuBin}
            words.AddRange(emuArgs)
            Dim env As New Dictionary(Of String, String) From {
                {"ANDROID_AVD_HOME", avdHome},
                {"ANDROID_SDK_ROOT", rtd},
                {"ANDROID_USER_HOME", stateHome},
                {"ANDROID_EMULATOR_HOME", stateHome}
            }
            SpawnDetached(words, env)

            Dim adbBin = FindTool("adb")
            Dim bootSeconds = If(kvmOk, 300, 3600)
            Dim deadline = DateTime.UtcNow.AddSeconds(bootSeconds)
            While DateTime.UtcNow < deadline
                Dim devs = RunCmd({adbBin, "devices"}, 15).Output
                If Regex.IsMatch(devs, "emulator-5560\s+device") Then Return
                Thread.Sleep(1500)
            End While
            Throw New InvalidOperationException($"Android 17 emulator did not become ready before timeout. See {Path.Combine(avdHome, "emulator.log")}")
        End Sub

        Private Function EnsureDevice(rootDir As String) As String
            Dim serial = EnvOr("OLYMPIUM_ANDROID_SERIAL", "emulator-5560")
            Dim devs = RunCmd({FindTool("adb"), "devices"}, 15).Output
            If Not Regex.IsMatch(devs, Regex.Escape(serial) & "\s+(device|offline)") Then
                If serial <> "emulator-5560" Then
                    Throw New InvalidOperationException($"The configured Android runtime is not running: {serial}")
                End If
                StartBundledEmulator(rootDir)
            End If
            Dim kvmOk = (NativeBridge.access("/dev/kvm", NativeBridge.R_OK Or NativeBridge.W_OK) = 0)
            Dim deadline = DateTime.UtcNow.AddSeconds(If(kvmOk, 300, 3600))
            While DateTime.UtcNow < deadline
                Try
                    If Adb(serial, {"shell", "getprop", "sys.boot_completed"}, 15).Trim() = "1" Then
                        Return serial
                    End If
                Catch
                End Try
                Thread.Sleep(2000)
            End While
            Throw New InvalidOperationException("Android did not complete boot in time.")
        End Function

        Private Sub EnsureMicroGInstalled(serial As String)
            ' Open-source microG only: Services Core, the GsfProxy when present, and
            ' microG's own Companion (a FakeStore stub, not the proprietary Google Play).
            Dim microgPath = MicroGDir()
            If Not Directory.Exists(microgPath) Then Return
            For Each apkName In {"com.google.android.gms.apk", "com.google.android.gsf.apk", "com.android.vending.apk"}
                Dim apk = Path.Combine(microgPath, apkName)
                If Not File.Exists(apk) Then Continue For
                Dim pkg = Path.GetFileNameWithoutExtension(apkName)
                Dim present = Adb(serial, {"shell", "pm", "path", pkg}, 15, check:=False)
                If Not present.Contains("package:") Then
                    Dim r = Adb(serial, {"install", "--no-streaming", "-g", apk}, 600, check:=False)
                    If Not r.Contains("Success") Then Progress("microG " & apkName & " was not installed: " & r.Trim())
                End If
            Next
        End Sub

        Private Function DoInstall(apkPath As String, rootDir As String) As Dictionary(Of String, Object)
            Dim info = InspectApk(apkPath, rootDir)
            Dim pkg = CStr(info("package"))
            Dim serial = EnsureDevice(rootDir)
            EnsureMicroGInstalled(serial)

            Dim dest = Path.Combine(rootDir, "android", "packages", pkg)
            Directory.CreateDirectory(dest)
            Dim saved = Path.Combine(dest, CStr(info("sha")) & ".apk")
            File.Copy(apkPath, saved, True)
            Dim res = Adb(serial, {"install", "--no-streaming", "-r", saved}, 600)
            If Not res.Contains("Success") Then
                Throw New InvalidOperationException("Android package manager failed: " & res.Trim())
            End If
            info("path") = saved
            info("serial") = serial
            info("needs_runtime_download") = False
            AtomicWriteText(Path.Combine(dest, "installed.json"), JsonSerializer.Serialize(info, New JsonSerializerOptions With {.WriteIndented = True}))
            Return info
        End Function

        Private Sub DoLaunch(pkg As String, rootDir As String, title As String)
            If Not IsValidPackage(pkg) Then Throw New InvalidOperationException("Invalid Android package identifier")
            Dim serial = EnsureDevice(rootDir)
            Dim adbBin = FindTool("adb")
            Dim scrcpyBin = FindTool("scrcpy")

            Dim resolved = Adb(serial, {"shell", "cmd", "package", "resolve-activity", "--brief",
                                        "-a", "android.intent.action.MAIN",
                                        "-c", "android.intent.category.LAUNCHER", "-p", pkg}, 30)
            Dim compRe As New Regex("^" & Regex.Escape(pkg) & "/[A-Za-z0-9_.$]+$")
            Dim component = resolved.Split(vbLf).Select(Function(l) l.Trim()).FirstOrDefault(Function(l) compRe.IsMatch(l))
            If String.IsNullOrEmpty(component) Then Throw New InvalidOperationException("No unique launcher activity for " & pkg)

            ' Launch scrcpy with virtual display for this Android app and start the activity inside it.
            Dim env As New Dictionary(Of String, String) From {
                {"ADB", adbBin},
                {"SDL_APP_ID", pkg}
            }
            ' scrcpy is an SDL program: tell it where the session's displays are.
            Dim xd = FindXDisplay()
            If Not String.IsNullOrEmpty(xd) Then env("DISPLAY") = xd
            Dim wlDir = "", wlName = ""
            If FindWaylandSocket(wlDir, wlName) Then
                env("WAYLAND_DISPLAY") = wlName
                env("XDG_RUNTIME_DIR") = wlDir
            End If
            Dim scrcpyArgs As New List(Of String) From {
                scrcpyBin, "-s", serial,
                "--new-display=360x640/160",
                "--no-vd-system-decorations",
                "--window-title=" & If(String.IsNullOrEmpty(title), pkg, title),
                "--no-audio",
                "--max-fps=30",
                $"--start-app={pkg}"
            }
            Dim rc = RunPassthrough(scrcpyArgs, env)
            If rc <> 0 Then
                ' Fallback for scrcpy 1.x (Ubuntu apt version) which mirrors display 0 directly.
                Adb(serial, {"shell", "am", "start", "-W", "-n", component}, 60)
                rc = RunPassthrough({scrcpyBin, "-s", serial, "--window-title=" & If(String.IsNullOrEmpty(title), pkg, title), "--no-audio"}, env)
                If rc <> 0 Then Throw New InvalidOperationException($"scrcpy exited with status {rc}")
            End If
        End Sub

        Public Function Run(args As String()) As Integer
            Dim cmd = ""
            Dim val = ""
            Dim rootDir = DeskRoot()
            Dim title = ""
            Dim i = 0
            While i < args.Length
                Select Case args(i)
                    Case "--root" : i += 1 : If i < args.Length Then rootDir = args(i)
                    Case "--runtime" : i += 1 : If i < args.Length Then _runtimeDir = args(i)
                    Case "--pins" : i += 1 : If i < args.Length Then _pinsPath = args(i)
                    Case "--title" : i += 1 : If i < args.Length Then title = args(i)
                    Case Else
                        If String.IsNullOrEmpty(cmd) Then cmd = args(i) Else If String.IsNullOrEmpty(val) Then val = args(i)
                End Select
                i += 1
            End While

            Try
                Select Case cmd
                    Case "status"
                        Dim microgPath = MicroGDir()
                        Dim rtd = Rt()
                        Dim st = New Dictionary(Of String, Object) From {
                            {"ok", True},
                            {"runtime_dir", rtd},
                            {"runtime_packed", RuntimeComplete(PackedRuntimeDir)},
                            {"runtime_provisioned", RuntimeComplete(ProvisionDir())},
                            {"emulator_present", IsExecutable(Path.Combine(rtd, "emulator", "emulator"))},
                            {"system_image_present", File.Exists(Path.Combine(SystemImageDir(rtd), "system.img"))},
                            {"kvm", NativeBridge.access("/dev/kvm", NativeBridge.R_OK Or NativeBridge.W_OK) = 0},
                            {"data_dir", DataDir()},
                            {"free_bytes_desk", FreeBytes(rootDir)},
                            {"adb", FindToolSafe("adb")},
                            {"aapt", FindToolSafe("aapt")},
                            {"scrcpy", FindToolSafe("scrcpy")},
                            {"microg_core_bundled", File.Exists(Path.Combine(microgPath, "com.google.android.gms.apk"))},
                            {"microg_companion_bundled", File.Exists(Path.Combine(microgPath, "com.android.vending.apk"))},
                            {"google_play_store_bundled", False},
                            {"shared_clipboard_enabled", InteropHub.GetBoolSetting("clipboard_sync_enabled", True)},
                            {"widgets_bridge_enabled", InteropHub.GetBoolSetting("android_widgets_enabled", True)},
                            {"show_google_play_guide", InteropHub.GetBoolSetting("show_google_play_guide", True)}
                        }
                        Console.WriteLine(JsonSerializer.Serialize(st, New JsonSerializerOptions With {.WriteIndented = True}))
                        Return 0
                    Case "ensure-runtime", "provision"
                        EnsureRuntime()
                        Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", True}, {"runtime_dir", Rt()}}))
                        Return 0
                    Case "inspect"
                        Console.WriteLine(JsonSerializer.Serialize(InspectApk(val, rootDir)))
                        Return 0
                    Case "install", "update"
                        Console.WriteLine(JsonSerializer.Serialize(DoInstall(val, rootDir)))
                        Return 0
                    Case "launch"
                        DoLaunch(val, rootDir, title)
                        Return 0
                    Case "remove"
                        Dim serial = EnsureDevice(rootDir)
                        Adb(serial, {"uninstall", val}, 120, check:=False)
                        Dim pkgDir = Path.Combine(rootDir, "android", "packages", val)
                        If Directory.Exists(pkgDir) Then Directory.Delete(pkgDir, True)
                        Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", True}, {"package", val}}))
                        Return 0
                    Case Else
                        Console.Error.WriteLine("Usage: olympium-android {status|ensure-runtime|inspect|install|update|launch|remove} [VALUE] --root DIR")
                        Return 2
                End Select
            Catch ex As Exception
                Dim msg = If(IsNoSpace(ex) AndAlso Not ex.Message.Contains("Attach a blank"), ex.Message & " " & NoSpaceHint(), ex.Message)
                Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", False}, {"message", msg}}))
                Console.Error.WriteLine("Android: " & msg)
                Return 3
            End Try
        End Function

    End Module

End Namespace
