' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' OpenHarmony HAP manager (olympium-openharmony) in VB.NET (.NET 8).
' Automatically discovers or configures & boots a minimal local OpenHarmony SDK
' session (hdc + headless QEMU + QMP bridge + private mode-0600 session.json)
' so users never need manual SDK setup.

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

    Public Module OpenHarmonyManager
        Private ReadOnly BundleRe As New Regex("^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.Compiled)
        Private ReadOnly IdentRe As New Regex("^[A-Za-z_][A-Za-z0-9_.]*$", RegexOptions.Compiled)
        Private ReadOnly TargetRe As New Regex("^127\.0\.0\.1:([1-9][0-9]{0,4})$", RegexOptions.Compiled)
        Private Const DefaultRuntimeDir As String = "/opt/olympium/openharmony"

        Public Function IsValidBundle(s As String) As Boolean
            Return Not String.IsNullOrEmpty(s) AndAlso s.Length <= 128 AndAlso BundleRe.IsMatch(s)
        End Function

        Public Function IsValidIdentifier(s As String) As Boolean
            Return Not String.IsNullOrEmpty(s) AndAlso s.Length <= 128 AndAlso IdentRe.IsMatch(s)
        End Function

        Private Function SanitizeLabel(raw As String, fallback As String) As String
            If String.IsNullOrWhiteSpace(raw) Then Return fallback
            Dim words = raw.Split({" "c, vbTab(0), vbCr(0), vbLf(0)}, StringSplitOptions.RemoveEmptyEntries)
            Dim joined = String.Join(" ", words)
            Dim sb As New StringBuilder()
            For Each ch In joined
                Dim code = AscW(ch)
                If code >= &H20 AndAlso code <> &H7F Then sb.Append(ch)
            Next
            Dim res = sb.ToString()
            If res.Length > 120 Then res = res.Substring(0, 120)
            Return If(String.IsNullOrEmpty(res), fallback, res)
        End Function

        Public Function PackageInfo(hapPath As String, rootDir As String) As Dictionary(Of String, Object)
            If Not File.Exists(hapPath) Then Throw New InvalidOperationException("Expected a regular HAP file.")
            Dim bundle = ""
            Dim ability = ""
            Dim label = ""
            Dim iconRef = ""
            Dim iconPath = ""
            Dim sha = FileDigest(hapPath, "sha256")

            Using zip = ZipFile.OpenRead(hapPath)
                Dim modEnt = zip.GetEntry("module.json")
                If modEnt Is Nothing Then Throw New InvalidOperationException("HAP is missing module.json.")
                If modEnt.Length > 512 * 1024 Then Throw New InvalidOperationException("HAP module.json exceeds limit.")
                Dim jsonText As String
                Using sr As New StreamReader(modEnt.Open(), Encoding.UTF8)
                    jsonText = sr.ReadToEnd()
                End Using
                Using doc = JsonDocument.Parse(jsonText)
                    Dim root = doc.RootElement
                    Dim app = root.GetProperty("app")
                    Dim [mod] = root.GetProperty("module")
                    bundle = app.GetProperty("bundleName").GetString()
                    ability = [mod].GetProperty("mainElement").GetString()
                    Dim modType = If([mod].TryGetProperty("type", Nothing), [mod].GetProperty("type").GetString(), "")
                    Dim exportedMain = False
                    Dim abilEl As JsonElement
                    If [mod].TryGetProperty("abilities", abilEl) AndAlso abilEl.ValueKind = JsonValueKind.Array Then
                        For Each a In abilEl.EnumerateArray()
                            Dim nm = If(a.TryGetProperty("name", Nothing), a.GetProperty("name").GetString(), "")
                            Dim exp = a.TryGetProperty("exported", Nothing) AndAlso a.GetProperty("exported").ValueKind = JsonValueKind.True
                            If nm = ability AndAlso exp Then
                                exportedMain = True
                                Exit For
                            End If
                        Next
                    End If
                    If Not IsValidBundle(bundle) OrElse Not IsValidIdentifier(ability) OrElse modType <> "entry" OrElse Not exportedMain Then
                        Throw New InvalidOperationException("Expected an entry HAP with an exported main ability.")
                    End If
                    If app.TryGetProperty("label", Nothing) Then label = app.GetProperty("label").GetString()
                    If app.TryGetProperty("icon", Nothing) Then iconRef = app.GetProperty("icon").GetString()
                End Using

                If String.IsNullOrEmpty(label) OrElse label.StartsWith("$") Then
                    Dim stem = Path.GetFileNameWithoutExtension(hapPath)
                    label = If(Not String.IsNullOrEmpty(stem) AndAlso stem <> bundle, stem, bundle)
                End If
                label = SanitizeLabel(label, bundle)
                Dim identifier = "oh-" & BytesDigestSha256(bundle).Substring(0, 16)

                Dim mediaMatch = Regex.Match(If(iconRef, ""), "^\$media:([A-Za-z0-9_]+)$")
                If mediaMatch.Success Then
                    Dim memberName = $"resources/base/media/{mediaMatch.Groups(1).Value}.png"
                    Dim ient = zip.GetEntry(memberName)
                    If ient IsNot Nothing AndAlso ient.Length <= 1024 * 1024 Then
                        Using ms As New MemoryStream()
                            ient.Open().CopyTo(ms)
                            Dim data = ms.ToArray()
                            If data.Length >= 24 AndAlso data(0) = &H89 AndAlso data(1) = AscW("P"c) AndAlso
                               data(2) = AscW("N"c) AndAlso data(3) = AscW("G"c) Then
                                Dim iconsDir = Path.Combine(rootDir, "icons")
                                Directory.CreateDirectory(iconsDir)
                                NativeBridge.chmod(iconsDir, &H1C0UI) ' 0700
                                iconPath = Path.Combine(iconsDir, $"{identifier}-{sha.Substring(0, 16)}.png")
                                File.WriteAllBytes(iconPath, data)
                            End If
                        End Using
                    End If
                End If

                Return New Dictionary(Of String, Object) From {
                    {"ok", True},
                    {"id", identifier},
                    {"package", bundle},
                    {"ability", ability},
                    {"name", label},
                    {"path", hapPath},
                    {"sha", sha},
                    {"icon", iconPath}
                }
            End Using
        End Function

        Private Class OhSession
            Public ConfigPath As String
            Public HdcPath As String
            Public QmpPath As String
            Public Target As String

            Public Function Command(words As IList(Of String), Optional timeoutSec As Integer = 30, Optional withTarget As Boolean = True) As String
                Dim argv As New List(Of String) From {HdcPath}
                If withTarget Then
                    argv.Add("-t") : argv.Add(Target)
                End If
                argv.AddRange(words)
                Dim res = RunCmd(argv, timeoutSec)
                If res.ExitCode <> 0 Then
                    Dim msg = res.Output.Trim()
                    If msg.Length > 240 Then msg = msg.Substring(0, 240)
                    Throw New InvalidOperationException("SDK command failed: " & msg)
                End If
                Return res.Output
            End Function

            ' Like Shell, but a failing or timed-out command is returned, not thrown:
            ' while the guest boots, hdc answers with errors that are worth retrying.
            Public Function ShellRaw(words As IList(Of String), Optional timeoutSec As Integer = 30) As CmdResult
                Dim argv As New List(Of String) From {HdcPath, "-t", Target, "shell"}
                argv.AddRange(words)
                Return RunCmd(argv, timeoutSec)
            End Function

            Public Function Shell(words As IList(Of String), Optional timeoutSec As Integer = 30) As String
                Dim argv As New List(Of String) From {"shell"}
                argv.AddRange(words)
                Return Command(argv, timeoutSec, withTarget:=True)
            End Function

            Public Sub Connect()
                StartHdcServer(HdcPath)
                Command({"tconn", Target}, 15, withTarget:=False)
                Dim targets = Command({"list", "targets"}, 15, withTarget:=False).Split({" "c, vbTab(0), vbCr(0), vbLf(0)}, StringSplitOptions.RemoveEmptyEntries)
                If Not targets.Contains(Target) Then
                    Throw New InvalidOperationException("The OpenHarmony SDK guest is not connected.")
                End If
            End Sub

            Public Function FindBounds(bundle As String) As Integer()
                Dim remote = $"/data/local/tmp/olympium-{RandomHex(8)}.json"
                Dim localDir = Path.Combine(Path.GetTempPath(), "olympium-oh-layout-" & RandomHex(6))
                Directory.CreateDirectory(localDir)
                Dim localFile = Path.Combine(localDir, "layout.json")
                Try
                    Shell({"uitest", "dumpLayout", "-p", remote}, 25)
                    Command({"file", "recv", remote, localFile}, 25)
                    Using doc = JsonDocument.Parse(File.ReadAllText(localFile))
                        Dim stack As New Stack(Of JsonElement)()
                        stack.Push(doc.RootElement)
                        While stack.Count > 0
                            Dim node = stack.Pop()
                            Dim attrs As JsonElement
                            If node.TryGetProperty("attributes", attrs) AndAlso attrs.ValueKind = JsonValueKind.Object Then
                                Dim bn = If(attrs.TryGetProperty("bundleName", Nothing), attrs.GetProperty("bundleName").GetString(), "")
                                Dim tp = If(attrs.TryGetProperty("type", Nothing), attrs.GetProperty("type").GetString(), "")
                                Dim vis = If(attrs.TryGetProperty("visible", Nothing), attrs.GetProperty("visible").GetString(), "")
                                If bn = bundle AndAlso tp = "root" AndAlso vis = "true" Then
                                    Dim bs = If(attrs.TryGetProperty("bounds", Nothing), attrs.GetProperty("bounds").GetString(), "")
                                    Dim matches = Regex.Matches(bs, "-?\d+")
                                    If matches.Count = 4 Then
                                        Dim c = matches.Select(Function(m) Integer.Parse(m.Value)).ToArray()
                                        If 0 <= c(0) AndAlso c(0) < c(2) AndAlso c(2) <= 360 AndAlso
                                           0 <= c(1) AndAlso c(1) < c(3) AndAlso c(3) <= 720 Then
                                            Return c
                                        End If
                                    End If
                                End If
                            End If
                            Dim children As JsonElement
                            If node.TryGetProperty("children", children) AndAlso children.ValueKind = JsonValueKind.Array Then
                                Dim arr = children.EnumerateArray().ToList()
                                For i As Integer = arr.Count - 1 To 0 Step -1
                                    stack.Push(arr(i))
                                Next
                            End If
                        End While
                    End Using
                Finally
                    Try : Shell({"rm", "-f", remote}, 5) : Catch : End Try
                    Try : Directory.Delete(localDir, True) : Catch : End Try
                End Try
                Return Nothing
            End Function
        End Class

        ' hdc runs a background server. Started from a command that reads its
        ' output through a pipe, the server would keep the pipe open and the caller
        ' would never see end-of-file, so it is started once with no pipe at all.
        Public Sub StartHdcServer(hdc As String)
            Try
                RunCmd({"/bin/sh", "-c", "exec ""$@"" </dev/null >/dev/null 2>&1", "olympium-hdc", hdc, "start"}, 20)
            Catch
            End Try
        End Sub

        Public Function FindHdc(runtimeDir As String) As String
            For Each cand In {
                Environment.GetEnvironmentVariable("OLYMPIUM_OPENHARMONY_HDC"),
                Path.Combine(runtimeDir, "sdk", "toolchains", "hdc"),
                Path.Combine(runtimeDir, "toolchains", "hdc"),
                Path.Combine(runtimeDir, "hdc"),
                "/usr/local/bin/hdc",
                "/usr/bin/hdc",
                FindInPath("hdc")
            }
                If Not String.IsNullOrEmpty(cand) AndAlso IsExecutable(cand) Then Return cand
            Next
            Return ""
        End Function

        Private Function SessionConfigPath() As String
            Dim envCfg = Environment.GetEnvironmentVariable("OLYMPIUM_OPENHARMONY_SESSION")
            If Not String.IsNullOrEmpty(envCfg) Then Return envCfg
            Dim xdg = EnvOr("XDG_RUNTIME_DIR", $"/run/user/{NativeBridge.getuid()}")
            Return Path.Combine(xdg, "olympium-openharmony", "session.json")
        End Function

        ' Where a session.json may be. install and launch are often run from different
        ' shells (the desktop session has XDG_RUNTIME_DIR=/run/dev-desktop, a console or
        ' ssh login does not). Looking only under the current shell's XDG_RUNTIME_DIR made
        ' launch miss the running guest and start a second one on the same hdc port,
        ' then wait for it in silence.
        Private Function SessionConfigCandidates() As List(Of String)
            Dim list As New List(Of String)()
            list.Add(SessionConfigPath())
            If String.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLYMPIUM_OPENHARMONY_SESSION")) Then
                For Each runDir In {EnvOr("OLYMPIUM_RUN_DIR", "/run/dev-desktop"), $"/run/user/{NativeBridge.getuid()}"}
                    Dim cand = Path.Combine(runDir, "olympium-openharmony", "session.json")
                    If Not list.Contains(cand) Then list.Add(cand)
                Next
            End If
            Return list
        End Function

        Private Function FindSession() As OhSession
            For Each cfg In SessionConfigCandidates()
                Try
                    Dim sess = TryLoadSession(cfg)
                    If sess IsNot Nothing Then Return sess
                Catch
                End Try
            Next
            Return Nothing
        End Function

        Private Sub Note(msg As String)
            Console.Error.WriteLine("OpenHarmony: " & msg)
            Console.Error.Flush()
        End Sub

        ' hdc and the guest answer with these while Bundle Manager or Ability Manager
        ' is still coming up (the guest answers hdc well before its services are ready).
        Private Function IsTransientGuestError(text As String) As Boolean
            Dim l = If(text, "").ToLowerInvariant()
            For Each marker In {"failed to execute your command", "not ready", "service not", "no such service",
                                "connect failed", "[fail]", "device not found", "err_appexecfwk_service_not_ready",
                                "failed to connect"}
                If l.Contains(marker) Then Return True
            Next
            Return IsUserNotReadyError(text)
        End Function

        Private ReadOnly BmCode301Re As New Regex("(^|[\s:])code\s*:\s*301(?!\d)", RegexOptions.Compiled Or RegexOptions.IgnoreCase)

        ' Right after boot Bundle Manager answers (`bm dump` works) before the guest's user
        ' account exists; `bm install` then fails with "code:301 / error: user not exist."
        ' That is a guest that is not finished starting, not a bad HAP: wait and retry.
        Private Function IsUserNotReadyError(text As String) As Boolean
            If String.IsNullOrEmpty(text) Then Return False
            Dim l = text.ToLowerInvariant()
            For Each marker In {"user not exist", "user does not exist", "user doesn't exist", "no such user",
                                "user not found", "user not logged in", "user is not logged in", "user not login",
                                "not logged in", "account not ready", "user not ready", "user is not ready",
                                "err_bundle_manager_invalid_user_id", "invalid user id"}
                If l.Contains(marker) Then Return True
            Next
            Return BmCode301Re.IsMatch(text)
        End Function

        Private Function ReadySeconds() As Integer
            Dim v As Integer
            If Integer.TryParse(EnvOr("OLYMPIUM_OPENHARMONY_READY_SEC"), v) AndAlso v >= 5 Then Return v
            Return 240
        End Function

        ' Waits until the guest's Bundle Manager answers a real query. It returns True
        ' when it does and False when maxSec passes first. Progress goes to stderr.
        Private Function WaitForBundleManager(sess As OhSession, maxSec As Integer) As Boolean
            Dim sw = Stopwatch.StartNew()
            Dim lastNote = -100.0
            While sw.Elapsed.TotalSeconds < maxSec
                Dim r = sess.ShellRaw({"bm", "dump", "-a"}, 20)
                Dim out = r.Output.Trim()
                If Not r.TimedOut AndAlso r.ExitCode = 0 AndAlso out.Length > 0 AndAlso Not IsUserNotReadyError(out) AndAlso (out.Length > 400 OrElse Not IsTransientGuestError(out)) Then Return True
                If sw.Elapsed.TotalSeconds - lastNote >= 10 Then
                    Note($"waiting for the guest's Bundle Manager ({CInt(sw.Elapsed.TotalSeconds)}s of {maxSec}s)...")
                    lastNote = sw.Elapsed.TotalSeconds
                End If
                Try : sess.Command({"tconn", sess.Target}, 10, withTarget:=False) : Catch : End Try
                Thread.Sleep(3000)
            End While
            Return False
        End Function

        Private Function TryLoadSession(cfgPath As String) As OhSession
            If Not File.Exists(cfgPath) Then Return Nothing
            Using doc = JsonDocument.Parse(File.ReadAllText(cfgPath))
                Dim root = doc.RootElement
                Dim hdc = root.GetProperty("hdc").GetString()
                Dim qmp = root.GetProperty("qmp").GetString()
                Dim target = root.GetProperty("target").GetString()
                Dim tm = TargetRe.Match(target)
                If Not Path.IsPathRooted(hdc) OrElse Not IsExecutable(hdc) OrElse
                   Not Path.IsPathRooted(qmp) OrElse Not File.Exists(qmp) OrElse
                   Not tm.Success OrElse Integer.Parse(tm.Groups(1).Value) > 65535 Then
                    Return Nothing
                End If
                Return New OhSession With {
                    .ConfigPath = RealPath(cfgPath),
                    .HdcPath = hdc,
                    .QmpPath = qmp,
                    .Target = target
                }
            End Using
        End Function

        ' Directory holding bzImage, ramdisk.img and the *.img files. The packed
        ' runtime keeps them in oniro/images (the publisher's layout); an older
        ' staging put them straight under oniro/.
        Public Function ImageDir(runtimeDir As String) As String
            For Each cand In {Path.Combine(runtimeDir, "oniro", "images"), Path.Combine(runtimeDir, "oniro")}
                If File.Exists(Path.Combine(cand, "bzImage")) AndAlso File.Exists(Path.Combine(cand, "system.img")) Then Return cand
            Next
            Return ""
        End Function

        ' The acceptance test gives the guest 4096 MB. A smaller machine gets what
        ' it can spare, so QEMU is not killed for memory before the guest boots.
        Private Function GuestMemoryMb() As Integer
            Dim forced As Integer
            If Integer.TryParse(EnvOr("OLYMPIUM_OPENHARMONY_MEM_MB"), forced) AndAlso forced >= 1024 Then Return forced
            Try
                For Each line In File.ReadLines("/proc/meminfo")
                    If line.StartsWith("MemAvailable:") Then
                        Dim kb = Long.Parse(line.Split({" "c}, StringSplitOptions.RemoveEmptyEntries)(1))
                        Return CInt(Math.Max(1536L, Math.Min(4096L, kb * 6L \ 10240L)))
                    End If
                Next
            Catch
            End Try
            Return 4096
        End Function

        Private Function CmdlineHas(flag As String) As Boolean
            Try
                Return File.Exists("/proc/cmdline") AndAlso File.ReadAllText("/proc/cmdline").Contains(flag)
            Catch
                Return False
            End Try
        End Function

        ' Automatically configures & boots a minimal local OpenHarmony SDK session
        ' when no session.json exists yet, eliminating manual SDK setup. The QEMU
        ' command is the one the KVM acceptance test (validation/openharmony/
        ' managed-gui.py) boots the public Oniro image with.
        Private Function AutoConfigureAndStartSession(rootDir As String) As OhSession
            Dim runtimeDir = EnvOr("OLYMPIUM_OPENHARMONY_ROOT", DefaultRuntimeDir)
            Dim hdc = FindHdc(runtimeDir)
            If String.IsNullOrEmpty(hdc) Then
                Throw New InvalidOperationException(
                    $"OpenHarmony local SDK tool 'hdc' is not installed under {runtimeDir}. This image was built without the OpenHarmony runtime layer; rebuild with OLYMPIUM_PACK_OPENHARMONY=1 (the default) or set OLYMPIUM_OPENHARMONY_HDC.")
            End If

            Dim imgDir = ImageDir(runtimeDir)
            If String.IsNullOrEmpty(imgDir) Then
                Throw New InvalidOperationException(
                    $"Minimal OpenHarmony runtime images are not staged under {Path.Combine(runtimeDir, "oniro")}. Rebuild the image with OLYMPIUM_PACK_OPENHARMONY=1 (image/stage-mobile-runtimes.py --openharmony).")
            End If
            Dim kernel = Path.Combine(imgDir, "bzImage")
            Dim systemImg = Path.Combine(imgDir, "system.img")
            Dim vendorImg = Path.Combine(imgDir, "vendor.img")
            Dim updaterImg = Path.Combine(imgDir, "updater.img")
            Dim ramdisk = Path.Combine(imgDir, "ramdisk.img")
            Dim baseUserdata = Path.Combine(imgDir, "userdata.img")
            For Each need In {vendorImg, updaterImg, ramdisk, baseUserdata}
                If Not File.Exists(need) Then
                    Throw New InvalidOperationException($"OpenHarmony runtime image is incomplete: {need} is missing.")
                End If
            Next

            Dim qemu = EnvOr("OLYMPIUM_OPENHARMONY_QEMU", If(IsExecutable("/usr/bin/qemu-system-x86_64"), "/usr/bin/qemu-system-x86_64", FindInPath("qemu-system-x86_64")))
            If String.IsNullOrEmpty(qemu) Then
                Throw New InvalidOperationException("qemu-system-x86_64 is required to start the local OpenHarmony session.")
            End If

            Dim cfgPath = SessionConfigPath()
            Dim adopted = TryAdoptRunningGuest(hdc, cfgPath)
            If adopted IsNot Nothing Then Return adopted
            Dim sessionDir = Path.GetDirectoryName(cfgPath)
            Directory.CreateDirectory(sessionDir)
            NativeBridge.chmod(sessionDir, &H1C0UI) ' 0700

            Dim stateDir = Path.Combine(rootDir, "openharmony", "session")
            Directory.CreateDirectory(stateDir)
            NativeBridge.chmod(stateDir, &H1C0UI)

            Dim userDataCopy = Path.Combine(stateDir, "userdata.img")
            If Not File.Exists(userDataCopy) Then
                ' A private copy of the guest's data partition (about 1.4 GB, sparse). It
                ' must not land on the RAM overlay.
                Dim needBytes As Long = New FileInfo(baseUserdata).Length + 512L * 1024 * 1024
                Dim free = FreeBytes(stateDir)
                If free >= 0 AndAlso free < needBytes Then
                    Throw New InvalidOperationException($"Only {free \ 1048576} MB is free under {stateDir}; the OpenHarmony guest needs {needBytes \ 1048576} MB. " & NoSpaceHint())
                End If
                Dim cp = RunCmd({"cp", "--sparse=always", baseUserdata, userDataCopy & ".part"}, 900)
                If cp.ExitCode <> 0 Then
                    Try : File.Delete(userDataCopy & ".part") : Catch : End Try
                    Throw New InvalidOperationException("Could not copy the OpenHarmony user data image: " & cp.Output.Trim())
                End If
                ' The published image is not always clean; the acceptance test repairs it.
                Dim fsck = FindInPath("e2fsck")
                If Not String.IsNullOrEmpty(fsck) Then
                    RunCmd({fsck, "-fy", userDataCopy & ".part"}, 300)
                End If
                File.Move(userDataCopy & ".part", userDataCopy, True)
            End If

            Dim qmpSock = Path.Combine(sessionDir, "qmp.sock")
            If File.Exists(qmpSock) Then File.Delete(qmpSock)
            Const hdcPort As Integer = 55555
            Dim target = $"127.0.0.1:{hdcPort}"

            Dim kvmOk = (NativeBridge.access("/dev/kvm", NativeBridge.R_OK Or NativeBridge.W_OK) = 0)
            Dim tmpDir = Path.Combine(stateDir, "tmp")
            Directory.CreateDirectory(tmpDir)
            Dim logPath = Path.Combine(stateDir, "qemu-serial.log")
            Dim kernelArgs = "ip=dhcp loglevel=4 console=ttyS0,115200 init=init root=/dev/ram0 rw " &
                "ohos.boot.hardware=x86_general " &
                "ohos.required_mount.system=/dev/block/vdb@/usr@ext4@ro,barrier=1@wait,required " &
                "ohos.required_mount.vendor=/dev/block/vdc@/vendor@ext4@ro,barrier=1@wait,required " &
                "ohos.required_mount.misc=/dev/block/vda@/misc@none@none=@wait,required"
            Dim argv As New List(Of String) From {qemu, "-machine", "q35"}
            If kvmOk Then
                argv.AddRange({"-accel", "kvm", "-cpu", "host"})
            Else
                argv.AddRange({"-accel", "tcg", "-cpu", "max"})
            End If
            argv.AddRange({
                "-global", "ICH9-LPC.disable_s3=1", "-global", "ICH9-LPC.disable_s4=1",
                "-smp", "2", "-m", GuestMemoryMb().ToString(), "-vga", "none", "-display", "none",
                "-device", "virtio-gpu-pci,xres=360,yres=720,max_outputs=1,addr=08.0",
                "-audiodev", "driver=none,id=audio0", "-device", "ES1370,audiodev=audio0",
                "-kernel", kernel, "-initrd", ramdisk, "-append", kernelArgs,
                "-netdev", $"user,id=net0,hostfwd=tcp:127.0.0.1:{hdcPort}-:55555",
                "-device", "virtio-net-pci,netdev=net0",
                "-object", "rng-random,id=rng0,filename=/dev/urandom", "-device", "virtio-rng-pci,rng=rng0",
                "-qmp", $"unix:{qmpSock},server=on,wait=off",
                "-serial", "file:" & logPath
            })
            ' Drive order matters: updater is vda (misc), system vdb, vendor vdc, userdata vdd.
            Dim idx = 0
            For Each img In {updaterImg, systemImg, vendorImg}
                argv.AddRange({"-drive", $"file={img},if=virtio,format=raw,snapshot=on,index={idx}"})
                idx += 1
            Next
            argv.AddRange({"-drive", $"file={userDataCopy},if=virtio,format=raw,index=3"})

            ' qemu is detached from this process's pipes; snapshot=on temp files go on the data disk.
            Dim script = "exec setsid ""$@"" </dev/null >/dev/null 2>&1 &"
            Dim words As New List(Of String) From {"/bin/sh", "-c", script, "olympium-openharmony"}
            words.AddRange(argv)
            If Not SpawnDetached(words, New Dictionary(Of String, String) From {{"TMPDIR", tmpDir}}) Then
                Throw New InvalidOperationException("Could not start " & qemu)
            End If

            ' Wait for QMP socket and HDC readiness
            Note($"starting the OpenHarmony guest ({If(kvmOk, "KVM", "no KVM, this is slow")}); serial log: {logPath}")
            StartHdcServer(hdc)
            Dim bootWatch = Stopwatch.StartNew()
            Dim lastBootNote = 0.0
            Dim deadline = DateTime.UtcNow.AddSeconds(If(kvmOk, 240, 1800))
            Dim ready = False
            While DateTime.UtcNow < deadline
                If bootWatch.Elapsed.TotalSeconds - lastBootNote >= 20 Then
                    Note($"waiting for the guest to answer hdc ({CInt(bootWatch.Elapsed.TotalSeconds)}s)...")
                    lastBootNote = bootWatch.Elapsed.TotalSeconds
                End If
                If File.Exists(qmpSock) Then
                    Dim conn = RunCmd({hdc, "tconn", target}, 10)
                    If conn.ExitCode = 0 Then
                        Dim listed = RunCmd({hdc, "list", "targets"}, 10).Output
                        If listed.Contains(target) Then
                            ready = True
                            Exit While
                        End If
                    End If
                End If
                Thread.Sleep(2000)
            End While
            If Not File.Exists(qmpSock) Then
                Throw New InvalidOperationException("Local OpenHarmony emulator failed to create its QMP socket. See " & logPath)
            End If
            If Not ready Then
                Throw New InvalidOperationException("The OpenHarmony guest did not answer HDC before the timeout. See " & logPath)
            End If

            Dim desc = New Dictionary(Of String, Object) From {
                {"hdc", hdc},
                {"qmp", qmpSock},
                {"target", target},
                {"auto_configured", True}
            }
            AtomicWriteText(cfgPath, JsonSerializer.Serialize(desc, New JsonSerializerOptions With {.WriteIndented = True}) & vbLf, &H180UI) ' 0600
            Dim sess = New OhSession With {
                .ConfigPath = RealPath(cfgPath),
                .HdcPath = hdc,
                .QmpPath = qmpSock,
                .Target = target
            }
            WakeAndUnlock(sess)
            Return sess
        End Function

        ' A guest started earlier (from another shell, so another XDG_RUNTIME_DIR) is
        ' reused instead of starting a second qemu that cannot get the hdc port.
        Private Function TryAdoptRunningGuest(hdc As String, cfgPath As String) As OhSession
            Const probe As String = "127.0.0.1:55555"
            Dim qmp As String = Nothing
            For Each cand In SessionConfigCandidates()
                Dim q = Path.Combine(Path.GetDirectoryName(cand), "qmp.sock")
                If File.Exists(q) Then
                    qmp = q
                    Exit For
                End If
            Next
            StartHdcServer(hdc)
            Dim conn = RunCmd({hdc, "tconn", probe}, 10)
            Dim alive = conn.ExitCode = 0 AndAlso RunCmd({hdc, "list", "targets"}, 10).Output.Contains(probe)
            If Not alive Then Return Nothing
            If qmp Is Nothing Then
                Throw New InvalidOperationException($"An OpenHarmony guest already answers on {probe}, but its QMP socket was not found next to any session.json. " &
                    "Set OLYMPIUM_OPENHARMONY_SESSION to its session.json, or stop that guest.")
            End If
            Note("using the OpenHarmony guest that is already running")
            Dim desc = New Dictionary(Of String, Object) From {
                {"hdc", hdc}, {"qmp", qmp}, {"target", probe}, {"auto_configured", True}
            }
            AtomicWriteText(cfgPath, JsonSerializer.Serialize(desc, New JsonSerializerOptions With {.WriteIndented = True}) & vbLf, &H180UI)
            Return New OhSession With {.ConfigPath = RealPath(cfgPath), .HdcPath = hdc, .QmpPath = qmp, .Target = probe}
        End Function

        ' Best effort: wake the screen and swipe past the unprotected lock screen so
        ' the first ability start has somewhere to draw. Failures are ignored.
        Private Sub WakeAndUnlock(sess As OhSession)
            Try
                sess.Command({"tconn", sess.Target}, 10, withTarget:=False)
                Dim steps As New List(Of String()) From {
                    New String() {"power-shell", "wakeup"},
                    New String() {"uitest", "uiInput", "swipe", "180", "650", "180", "120", "300"}
                }
                For Each cmdline In steps
                    Try
                        sess.Shell(cmdline, 15)
                    Catch
                    End Try
                    Thread.Sleep(1000)
                Next
            Catch
            End Try
        End Sub

        ' ---- Screen lock (error 10106102) ---------------------------------------------
        ' `aa start` from hdc fails with 10106102 when the guest screen is locked: Ability
        ' Manager tries to unlock it itself, and in developer mode it may not ("the screen
        ' cannot be unlocked automatically"). The guest has no password, so the lock screen
        ' (com.ohos.systemui.screenlock) is passed with the same swipe a user makes. That
        ' swipe, the lock screen's ability name and the 360x720 display come from the
        ' validated recipe in validation/openharmony/managed-gui.py.

        Private Function IsScreenLockedError(text As String) As Boolean
            Dim l = If(text, "").ToLowerInvariant()
            Return l.Contains("10106102") OrElse l.Contains("screen is locked") OrElse l.Contains("screen locked")
        End Function

        ' Runs `hdc -t TARGET shell WORDS`, never throws, and appends what was run and what
        ' came back to `trace`, so a failure can show the exact commands that were tried.
        Private Function TraceShell(sess As OhSession, trace As List(Of String), words As String(), Optional timeoutSec As Integer = 20) As String
            Dim raw = sess.ShellRaw(words, timeoutSec)
            Dim text = raw.Output.Trim()
            If text.Length > 220 Then text = text.Substring(0, 220) & "..."
            Dim rc = If(raw.TimedOut, "timeout", raw.ExitCode.ToString())
            trace.Add($"hdc -t {sess.Target} shell {String.Join(" ", words)} => rc={rc}{If(text.Length > 0, ": " & text.Replace(vbCr(0), " ").Replace(vbLf(0), " "), "")}")
            Return raw.Output
        End Function

        ' The guest's accessibility tree (uitest dumpLayout) as JSON text, or "".
        Private Function ReadLayoutText(sess As OhSession, trace As List(Of String)) As String
            Dim remote = $"/data/local/tmp/olympium-{RandomHex(8)}.json"
            Dim localDir = Path.Combine(Path.GetTempPath(), "olympium-oh-lock-" & RandomHex(6))
            Try
                Directory.CreateDirectory(localDir)
                Dim localFile = Path.Combine(localDir, "layout.json")
                Dim dump = sess.ShellRaw({"uitest", "dumpLayout", "-p", remote}, 30)
                If dump.TimedOut OrElse dump.ExitCode <> 0 Then
                    trace.Add($"hdc -t {sess.Target} shell uitest dumpLayout -p {remote} => rc={If(dump.TimedOut, "timeout", dump.ExitCode.ToString())}: {dump.Output.Trim()}")
                End If
                Dim recv = RunCmd({sess.HdcPath, "-t", sess.Target, "file", "recv", remote, localFile}, 25)
                If recv.ExitCode <> 0 OrElse Not File.Exists(localFile) Then
                    trace.Add($"hdc -t {sess.Target} file recv {remote} => rc={recv.ExitCode}: {recv.Output.Trim()}")
                    Return ""
                End If
                Return File.ReadAllText(localFile)
            Catch ex As Exception
                trace.Add("reading the guest layout failed: " & ex.Message)
                Return ""
            Finally
                Try : sess.ShellRaw({"rm", "-f", remote}, 5) : Catch : End Try
                Try : Directory.Delete(localDir, True) : Catch : End Try
            End Try
        End Function

        Private Function LayoutHasLockScreen(layoutText As String) As Boolean
            Return layoutText.IndexOf("systemui.screenlock", StringComparison.OrdinalIgnoreCase) >= 0
        End Function

        ' Wakes the screen and swipes the lock screen away until the guest's tree no longer
        ' shows it (or maxSec passes). Returns True once the lock screen is gone.
        Private Function EnsureUnlocked(sess As OhSession, trace As List(Of String), maxSec As Integer) As Boolean
            Try : sess.Command({"tconn", sess.Target}, 10, withTarget:=False) : Catch : End Try
            TraceShell(sess, trace, {"power-shell", "wakeup"}, 15)
            ' Best effort: keep the display on while the app starts (ten minutes).
            TraceShell(sess, trace, {"power-shell", "timeout", "-o", "600000"}, 15)
            Dim swipes As String()() = {
                New String() {"uitest", "uiInput", "swipe", "180", "600", "180", "120", "600"},
                New String() {"uitest", "uiInput", "swipe", "180", "690", "180", "60", "300"},
                New String() {"uinput", "-T", "-m", "180", "650", "180", "120", "400"}
            }
            Dim sw = Stopwatch.StartNew()
            Dim n = 0
            Dim emptyReads = 0
            While sw.Elapsed.TotalSeconds < maxSec
                Dim text = ReadLayoutText(sess, trace)
                If text.Length > 0 AndAlso Not LayoutHasLockScreen(text) Then Return True
                ' No tree at all (uitest not answering): swipe blind a few times, then stop.
                If text.Length = 0 Then
                    emptyReads += 1
                    If emptyReads > 3 Then Return False
                End If
                TraceShell(sess, trace, swipes(n Mod swipes.Length), 20)
                n += 1
                Thread.Sleep(2500)
            End While
            Dim last = ReadLayoutText(sess, trace)
            Return last.Length > 0 AndAlso Not LayoutHasLockScreen(last)
        End Function

        ' Last resort when `aa start` keeps answering 10106102: do what a user does and tap the
        ' application's icon on the launcher (the validated recipe's ordinary launch path).
        Private Function StartThroughLauncher(sess As OhSession, label As String, trace As List(Of String)) As Boolean
            If String.IsNullOrWhiteSpace(label) Then Return False
            Dim text = ReadLayoutText(sess, trace)
            If text.Length = 0 Then Return False
            Try
                Using doc = JsonDocument.Parse(text)
                    Dim stack As New Stack(Of JsonElement)()
                    stack.Push(doc.RootElement)
                    While stack.Count > 0
                        Dim node = stack.Pop()
                        Dim attrs As JsonElement
                        If node.TryGetProperty("attributes", attrs) AndAlso attrs.ValueKind = JsonValueKind.Object Then
                            Dim nodeText = If(attrs.TryGetProperty("text", Nothing), attrs.GetProperty("text").GetString(), "")
                            Dim bs = If(attrs.TryGetProperty("bounds", Nothing), attrs.GetProperty("bounds").GetString(), "")
                            If String.Equals(nodeText, label, StringComparison.OrdinalIgnoreCase) Then
                                Dim m = Regex.Matches(bs, "-?\d+")
                                If m.Count = 4 Then
                                    Dim c = m.Select(Function(x) Integer.Parse(x.Value)).ToArray()
                                    Dim cx = (c(0) + c(2)) \ 2
                                    Dim cy = (c(1) + c(3)) \ 2
                                    TraceShell(sess, trace, {"uitest", "uiInput", "click", cx.ToString(), cy.ToString()}, 20)
                                    Return True
                                End If
                            End If
                        End If
                        Dim children As JsonElement
                        If node.TryGetProperty("children", children) AndAlso children.ValueKind = JsonValueKind.Array Then
                            For Each ch In children.EnumerateArray()
                                stack.Push(ch)
                            Next
                        End If
                    End While
                End Using
            Catch ex As Exception
                trace.Add("launcher layout could not be read: " & ex.Message)
            End Try
            trace.Add($"no launcher icon labelled '{label}' on the current screen")
            Return False
        End Function

        Private Function EnsureSession(rootDir As String, allowAutoStart As Boolean) As OhSession
            Dim existing = FindSession()
            If existing IsNot Nothing Then Return existing
            If Not allowAutoStart Then
                Throw New InvalidOperationException("Start and configure a local OpenHarmony SDK session first.")
            End If
            Return AutoConfigureAndStartSession(rootDir)
        End Function

        Private Function FindWindowHelper() As String
            For Each cand In {
                "/usr/libexec/dev-desktop/openharmony-window",
                Path.Combine(AppContext.BaseDirectory, "openharmony-window"),
                Path.Combine(Directory.GetCurrentDirectory(), "image", "openharmony-window")
            }
                If IsExecutable(cand) Then Return cand
            Next
            Throw New InvalidOperationException("openharmony-window binary is not installed.")
        End Function

        ' Sends the HAP and asks Bundle Manager to install it. Right after boot the guest
        ' answers hdc while Bundle Manager is not up: "error: failed to execute your
        ' command." is that, not a bad HAP. It waits for Bundle Manager and retries it.
        Private Sub InstallIntoGuest(session As OhSession, hapPath As String)
            Dim budget = ReadySeconds()
            Dim sw = Stopwatch.StartNew()
            If Not WaitForBundleManager(session, budget) Then
                Note($"Bundle Manager has not answered after {budget}s; trying the install anyway")
            End If
            Dim remote = $"/data/local/tmp/olympium-{RandomHex(8)}.hap"
            Try
                Dim sent = False
                Dim sendError = ""
                For attempt As Integer = 1 To 6
                    Try
                        session.Command({"file", "send", hapPath, remote}, 120)
                        sent = True
                        Exit For
                    Catch ex As InvalidOperationException
                        sendError = ex.Message
                        Note($"sending the HAP failed ({sendError}); retrying")
                        Thread.Sleep(4000)
                        Try : session.Command({"tconn", session.Target}, 10, withTarget:=False) : Catch : End Try
                    End Try
                Next
                If Not sent Then Throw New InvalidOperationException("Could not send the HAP to the guest: " & sendError)

                Dim res = ""
                ' Transient answers (Bundle Manager not up, or code 301 "user not exist" while the
                ' guest's account is still being created) are retried until the budget is spent.
                For attempt As Integer = 1 To 120
                    Dim raw = session.ShellRaw({"bm", "install", "-p", remote}, 120)
                    res = raw.Output
                    If raw.TimedOut Then res = "timed out waiting for Bundle Manager. " & res
                    Dim lowered = res.ToLowerInvariant()
                    If lowered.Contains("install bundle successfully") Then Return
                    If lowered.Contains("already") OrElse lowered.Contains("same version") OrElse lowered.Contains("version") Then
                        ' The bundle is already in the guest (an image app, or an earlier
                        ' install): update it in place instead of failing.
                        res = session.Shell({"bm", "install", "-r", "-p", remote}, 120)
                        If res.ToLowerInvariant().Contains("install bundle successfully") Then Return
                        Exit For
                    End If
                    If (IsTransientGuestError(res) OrElse raw.TimedOut) AndAlso sw.Elapsed.TotalSeconds < budget Then
                        If IsUserNotReadyError(res) Then
                            Note($"the guest's user account does not exist yet (Bundle Manager code 301, attempt {attempt}); retrying in 5s")
                        Else
                            Note($"Bundle Manager is not ready yet (attempt {attempt}); retrying in 5s")
                        End If
                        Thread.Sleep(5000)
                        WaitForBundleManager(session, 30)
                        Continue For
                    End If
                    Exit For
                Next
                Throw New InvalidOperationException("Bundle Manager rejected the HAP: " & res.Trim())
            Finally
                Try : session.Shell({"rm", "-f", remote}, 5) : Catch : End Try
            End Try
        End Sub

        Private Function DoInstall(session As OhSession, source As String, rootDir As String) As Dictionary(Of String, Object)
            If Not File.Exists(source) Then Throw New InvalidOperationException("Expected a regular HAP file.")
            Dim ohDir = Path.Combine(rootDir, "openharmony")
            Directory.CreateDirectory(ohDir)
            NativeBridge.chmod(ohDir, &H1C0UI)

            Dim info = PackageInfo(source, rootDir)
            Dim bundle = CStr(info("package"))
            Dim saved = Path.Combine(ohDir, bundle & ".hap")
            If File.Exists(saved) AndAlso FileDigest(saved, "sha256") <> CStr(info("sha")) Then
                Throw New InvalidOperationException("This bundle is already in the library with different contents.")
            End If

            InstallIntoGuest(session, source)

            File.Copy(source, saved, True)
            info("path") = saved
            Return info
        End Function

        ' Can a window be drawn on this session? Sets the Wayland/X variables the window
        ' helper needs when the caller (ssh, a console, a service) has none.
        Private Function WindowEnvironment(env As Dictionary(Of String, String)) As Boolean
            Dim rtd = ""
            Dim name = ""
            If FindWaylandSocket(rtd, name) Then
                env("XDG_RUNTIME_DIR") = rtd
                env("WAYLAND_DISPLAY") = name
                env("GDK_BACKEND") = "wayland"
                Return True
            End If
            Dim xd = FindXDisplay()
            If Not String.IsNullOrEmpty(xd) Then
                env("DISPLAY") = xd
                Return True
            End If
            Return False
        End Function

        ' Looks for the bundle in the guest's ability/mission dumps and process list. Returns the
        ' command that showed it, or "" when none did within maxSec. Needs no window.
        Private Function ConfirmAppRunning(sess As OhSession, bundle As String, maxSec As Integer) As String
            Dim sw = Stopwatch.StartNew()
            Dim probes As New List(Of String()) From {
                New String() {"aa", "dump", "-a"},
                New String() {"aa", "dump", "-l"},
                New String() {"ps", "-ef"},
                New String() {"pidof", bundle}
            }
            Do
                For Each words In probes
                    Dim r As CmdResult
                    Try
                        r = sess.ShellRaw(words, 15)
                    Catch
                        Continue For
                    End Try
                    If Not r.TimedOut AndAlso r.Output IsNot Nothing Then
                        Dim o = r.Output
                        If words(0) = "pidof" Then
                            If r.ExitCode = 0 AndAlso Regex.IsMatch(o, "^\s*\d+") Then Return "pidof"
                        ElseIf o.Contains(bundle) Then
                            Return String.Join(" ", words)
                        End If
                    End If
                Next
                If sw.Elapsed.TotalSeconds >= maxSec Then Exit Do
                Thread.Sleep(2000)
            Loop
            Return ""
        End Function

        Private Sub DoLaunch(session As OhSession, bundle As String, rootDir As String, title As String, noWindow As Boolean)
            Dim saved = Path.Combine(rootDir, "openharmony", bundle & ".hap")
            If Not File.Exists(saved) Then
                Throw New InvalidOperationException($"{bundle} is not in the library ({saved} is missing). Install its HAP first: olympium-openharmony install FILE.hap")
            End If
            Dim info = PackageInfo(saved, rootDir)

            Dim winEnv As New Dictionary(Of String, String)()
            If Not noWindow AndAlso Not WindowEnvironment(winEnv) Then
                noWindow = True
                Note("no Wayland or X display found for this shell; starting the app in the guest without a host window (see --no-window)")
            End If

            ' The guest answers hdc before Bundle Manager and Ability Manager are up.
            Dim ready = ReadySeconds()
            If Not WaitForBundleManager(session, ready) Then
                Throw New InvalidOperationException($"The guest's Bundle Manager did not answer within {ready}s. See {Path.Combine(rootDir, "openharmony", "session", "qemu-serial.log")}")
            End If
            ' A guest whose data partition was reset no longer has the bundle.
            Dim listed = session.ShellRaw({"bm", "dump", "-n", bundle}, 20)
            Dim listedText = listed.Output
            If listed.TimedOut OrElse Not listedText.Contains(bundle) OrElse listedText.TrimStart().ToLowerInvariant().StartsWith("error") Then
                Note($"{bundle} is not installed in the guest; installing it from the library")
                InstallIntoGuest(session, saved)
            End If

            Dim started = False
            Dim startText = ""
            Dim argvStart = {"aa", "start", "-a", CStr(info("ability")), "-b", bundle}
            Dim trace As New List(Of String)()
            Dim lockedRounds = 0
            Dim launchWatch = Stopwatch.StartNew()
            ' Unlock before the first try: a freshly booted or idle guest shows its lock screen.
            Note("making sure the guest screen is awake and unlocked")
            If Not EnsureUnlocked(session, trace, 30) Then
                Note("the lock screen is still showing; trying the launch anyway")
            End If
            For attempt As Integer = 1 To 10
                Note($"starting {bundle}/{info("ability")} (attempt {attempt})")
                Dim raw = session.ShellRaw(argvStart, 30)
                startText = If(raw.TimedOut, "timed out after 30s. ", "") & raw.Output
                If startText.ToLowerInvariant().Contains("start ability successfully") Then
                    started = True
                    Exit For
                End If
                If IsScreenLockedError(startText) Then
                    ' Error 10106102: the screen is locked and developer mode stops Ability
                    ' Manager from unlocking it. Unlock it the way a user does and retry.
                    lockedRounds += 1
                    trace.Add($"hdc -t {session.Target} shell {String.Join(" ", argvStart)} => {startText.Trim().Replace(vbCr(0), " ").Replace(vbLf(0), " ")}")
                    If lockedRounds > 3 OrElse launchWatch.Elapsed.TotalSeconds > 110 Then Exit For
                    Note($"the guest screen is locked (error 10106102); unlocking it (round {lockedRounds} of 3)")
                    If lockedRounds >= 2 Then
                        ' Turn the display off and on again so the lock screen restarts clean.
                        TraceShell(session, trace, {"power-shell", "suspend"}, 15)
                        Thread.Sleep(1500)
                    End If
                    EnsureUnlocked(session, trace, 25)
                    If lockedRounds >= 2 AndAlso StartThroughLauncher(session, CStr(info("name")), trace) Then
                        Note("tapped the application's launcher icon instead of aa start")
                        started = True
                        Exit For
                    End If
                    Continue For
                End If
                If raw.TimedOut OrElse IsTransientGuestError(startText) Then
                    Thread.Sleep(4000)
                    Continue For
                End If
                Exit For
            Next
            If Not started Then
                Dim detail = ""
                If lockedRounds > 0 Then
                    TraceShell(session, trace, {"param", "get", "const.security.developermode.state"}, 10)
                    TraceShell(session, trace, {"hidumper", "-s", "3704"}, 15)
                    Dim tail = trace.Skip(Math.Max(0, trace.Count - 16))
                    detail = vbLf & $"The guest screen stayed locked after {lockedRounds} unlock rounds. Commands tried (hdc, newest last):" & vbLf & String.Join(vbLf, tail)
                End If
                Throw New InvalidOperationException("Ability Manager could not open the application: " & startText.Trim() & detail)
            End If

            Dim keepRunning = False
            Try
                Dim sw = Stopwatch.StartNew()
                Dim lastNote = 0.0
                Dim bounds As Integer() = Nothing
                If noWindow Then
                    ' --no-window: `aa start` already answered "start ability successfully". Confirm
                    ' with an ability/process dump, which needs no visible window and no uitest.
                    ' The app is left running either way; a missing window is not a failure.
                    keepRunning = True
                    Dim evidence = ConfirmAppRunning(session, bundle, 30)
                    If String.IsNullOrEmpty(evidence) Then
                        Note("aa start succeeded but no ability/process dump listed the application yet; leaving it running")
                    End If
                    Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {
                        {"ok", True}, {"launched", True}, {"window", False},
                        {"confirmed", Not String.IsNullOrEmpty(evidence)}, {"evidence", evidence},
                        {"package", bundle}, {"ability", CStr(info("ability"))}, {"name", CStr(info("name"))}
                    }))
                    Return
                End If
                While sw.Elapsed.TotalSeconds < 75
                    Try : bounds = session.FindBounds(bundle) : Catch : bounds = Nothing : End Try
                    If bounds IsNot Nothing Then Exit While
                    If sw.Elapsed.TotalSeconds - lastNote >= 10 Then
                        Note($"waiting for the application's window in the guest ({CInt(sw.Elapsed.TotalSeconds)}s)...")
                        lastNote = sw.Elapsed.TotalSeconds
                    End If
                    Thread.Sleep(1000)
                End While
                If bounds Is Nothing Then Throw New InvalidOperationException("The guest did not show an application-owned window.")

                Dim winBin = FindWindowHelper()
                Note("window open; close it to stop the application")
                Dim rc = RunPassthrough({
                    winBin,
                    "--qmp", session.QmpPath,
                    "--hdc", session.HdcPath,
                    "--target", session.Target,
                    "--title", If(String.IsNullOrEmpty(title), CStr(info("name")), title),
                    "--bounds", bounds(0).ToString(), bounds(1).ToString(), bounds(2).ToString(), bounds(3).ToString()
                }, winEnv)
                If rc <> 0 Then Throw New InvalidOperationException($"OpenHarmony window exited with status {rc}")
            Finally
                If Not keepRunning Then
                    Try : session.Shell({"aa", "force-stop", bundle}, 5) : Catch : End Try
                    Console.WriteLine("OpenHarmony app stopped")
                    Console.Out.Flush()
                End If
            End Try
        End Sub

        Public Function Run(args As String()) As Integer
            Dim cmd = ""
            Dim val = ""
            Dim rootDir = DeskRoot()
            Dim title = ""
            Dim noWindow = (EnvOr("OLYMPIUM_OPENHARMONY_NO_WINDOW") = "1")
            Dim i = 0
            While i < args.Length
                Select Case args(i)
                    Case "--root" : i += 1 : If i < args.Length Then rootDir = args(i)
                    Case "--title" : i += 1 : If i < args.Length Then title = args(i)
                    Case "--no-window", "--detach", "--headless" : noWindow = True
                    Case Else
                        If String.IsNullOrEmpty(cmd) Then cmd = args(i) Else If String.IsNullOrEmpty(val) Then val = args(i)
                End Select
                i += 1
            End While

            Try
                If cmd = "status" Then
                    Dim runtimeDir = EnvOr("OLYMPIUM_OPENHARMONY_ROOT", DefaultRuntimeDir)
                    Dim cfg = SessionConfigPath()
                    Dim found As OhSession = Nothing
                    Try : found = FindSession() : Catch : End Try
                    Dim st = New Dictionary(Of String, Object) From {
                        {"ok", True},
                        {"runtime_dir", runtimeDir},
                        {"hdc", FindHdc(runtimeDir)},
                        {"session_config", If(found IsNot Nothing, found.ConfigPath, cfg)},
                        {"session_active", found IsNot Nothing},
                        {"minimal_images_ready", Not String.IsNullOrEmpty(ImageDir(runtimeDir))},
                        {"image_dir", ImageDir(runtimeDir)},
                        {"kvm", NativeBridge.access("/dev/kvm", NativeBridge.R_OK Or NativeBridge.W_OK) = 0},
                        {"free_bytes_desk", FreeBytes(rootDir)}
                    }
                    Console.WriteLine(JsonSerializer.Serialize(st, New JsonSerializerOptions With {.WriteIndented = True}))
                    Return 0
                End If
                If cmd = "inspect" Then
                    ' Inspect never requires a running emulator or manual SDK session!
                    Console.WriteLine(JsonSerializer.Serialize(PackageInfo(val, rootDir)))
                    Return 0
                End If
                If (cmd = "launch" OrElse cmd = "remove") AndAlso Not IsValidBundle(val) Then
                    Throw New InvalidOperationException("Invalid OpenHarmony bundle name.")
                End If
                Dim allowAuto = String.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLYMPIUM_OPENHARMONY_NO_AUTO"))
                Dim session = EnsureSession(rootDir, allowAuto)
                session.Connect()
                Select Case cmd
                    Case "install"
                        Console.WriteLine(JsonSerializer.Serialize(DoInstall(session, val, rootDir)))
                    Case "launch"
                        DoLaunch(session, val, rootDir, title, noWindow)
                    Case "wait"
                        ' wait [SECONDS]: returns once the guest's Bundle Manager answers.
                        Dim secs As Integer
                        If Not Integer.TryParse(val, secs) OrElse secs < 5 Then secs = ReadySeconds()
                        Dim up = WaitForBundleManager(session, secs)
                        Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", up}, {"ready", up}, {"waited_max_sec", secs}}))
                        If Not up Then Return 3
                    Case "unlock"
                        ' unlock: wake the guest screen and swipe the lock screen away (what launch does
                        ' before aa start). Prints the hdc commands it ran.
                        Dim utrace As New List(Of String)()
                        Dim ok = EnsureUnlocked(session, utrace, 40)
                        Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", ok}, {"unlocked", ok}, {"commands", utrace}}))
                        If Not ok Then Return 3
                    Case "remove"
                        Dim res = session.Shell({"bm", "uninstall", "-n", val}, 60)
                        If Not res.ToLowerInvariant().Contains("uninstall bundle successfully") Then
                            Throw New InvalidOperationException("Bundle Manager could not remove the application: " & res.Trim())
                        End If
                        Dim saved = Path.Combine(rootDir, "openharmony", val & ".hap")
                        If File.Exists(saved) Then File.Delete(saved)
                        Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", True}, {"package", val}}))
                    Case Else
                        Console.Error.WriteLine("Usage: olympium-openharmony {status|inspect|install|launch|wait|unlock|remove} VALUE --root DIR [--title TITLE] [--no-window]")
                        Return 2
                End Select
                Return 0
            Catch ex As Exception
                Dim msg = If(IsNoSpace(ex) AndAlso Not ex.Message.Contains("Attach a blank"), ex.Message & " " & NoSpaceHint(), ex.Message)
                Console.WriteLine(JsonSerializer.Serialize(New Dictionary(Of String, Object) From {{"ok", False}, {"message", msg}}))
                Console.Error.WriteLine("OpenHarmony: " & msg)
                Return 3
            End Try
        End Function

    End Module

End Namespace
