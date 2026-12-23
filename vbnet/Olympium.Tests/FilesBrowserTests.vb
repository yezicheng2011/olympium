' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' Automated regression tests for FilesBrowserCore (path resolution, navigation,
' history, filtering, hidden-file policy, error handling, symlinks, permissions,
' large directories, and stale/cancelled async results).

Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Threading
Imports Olympium

Namespace Olympium.Tests

    Public Module Program
        Private _passed As Integer
        Private _failed As Integer

        Private Sub RunTest(name As String, body As Action)
            Try
                body()
                _passed += 1
                Console.WriteLine($"  PASS  {name}")
            Catch ex As Exception
                _failed += 1
                Console.Error.WriteLine($"  FAIL  {name}: {ex.Message}")
            End Try
        End Sub

        Private Sub AssertTrue(cond As Boolean, msg As String)
            If Not cond Then Throw New Exception(msg)
        End Sub

        Private Sub AssertEqual(Of T)(expected As T, actual As T, msg As String)
            If Not EqualityComparer(Of T).Default.Equals(expected, actual) Then
                Throw New Exception($"{msg} (expected '{expected}', got '{actual}')")
            End If
        End Sub

        Private Function MakeTempDir() As String
            Dim p = Path.Combine(Path.GetTempPath(), "olympium-files-test-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(p)
            Return FilesCore.NormalizeDir(p)
        End Function

        Private Sub SafeDeleteDir(root As String)
            If String.IsNullOrEmpty(root) OrElse Not Directory.Exists(root) Then Return
            Try
                For Each d In Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                    Try
                        NativeBridge.chmod(d, &H1C0UI) ' 0700
                    Catch
                    End Try
                Next
                NativeBridge.chmod(root, &H1C0UI)
            Catch
            End Try
            Try
                Directory.Delete(root, True)
            Catch
            End Try
        End Sub

        Private Function MakeSyncController(home As String, Optional showHidden As Boolean = False) As FilesBrowserController
            Dim reader As New DirectoryReader With {.ShowHidden = showHidden}
            Return New FilesBrowserController(reader, Sub(a) a(), Sub(w) w()) With {.Home = home}
        End Function

        Public Function Main(args As String()) As Integer
            Console.WriteLine("Running Olympium Files regression tests...")

            RunTest("Root and parent helpers", AddressOf TestRootAndParents)
            RunTest("Path input resolution (spaces, Unicode, ~, relative, file://, invalid)", AddressOf TestPathInputResolution)
            RunTest("Navigation, Back/Forward/Up history, and error isolation", AddressOf TestNavigationAndHistory)
            RunTest("Removed folder in history and reload unavailability", AddressOf TestRemovedFolderHandling)
            RunTest("GoUp skips removed parent to nearest existing ancestor", AddressOf TestGoUpFallbackAncestor)
            RunTest("Initial invalid path falls back to Home", AddressOf TestInitialFallback)
            RunTest("Symlinks to directory, file, and broken links", AddressOf TestSymlinks)
            RunTest("Filter: empty vs hidden-only vs no-match vs clear & non-recursive", AddressOf TestFilteringAndHiddenPolicy)
            RunTest("Unicode NFC/NFD and spaces in real temp directory", AddressOf TestUnicodeAndSpacesDir)
            RunTest("Permissions: unreadable dir and non-traversable parent", AddressOf TestPermissions)
            RunTest("Large directory summary and icon tile limit", AddressOf TestLargeDirectory)
            RunTest("Stale out-of-order async results are discarded", AddressOf TestStaleResultsDiscarded)
            RunTest("Real background thread load and CancelPending", AddressOf TestBackgroundThreadAndCancel)
            RunTest("Filter typed during pending load is preserved", AddressOf TestFilterPreservedDuringLoad)
            RunTest("File open dispatch (folder, broken link, Wine, ELF, Mach-O, app bundle, dev-install)", AddressOf TestOpenActionDispatch)
            RunTest("Folders-first natural sort, column sort, and ToggleShowHidden", AddressOf TestSortingAndToggleHidden)
            RunTest("Path Tab-completion and size formatting (1 byte, GB)", AddressOf TestPathTabCompletionAndFormatSize)

            Console.WriteLine($"Completed: {_passed} passed, {_failed} failed.")
            Return If(_failed = 0, 0, 1)
        End Function

        Private Sub TestRootAndParents()
            AssertTrue(FilesCore.IsRoot("/"), "/ should be root")
            AssertEqual("/", FilesCore.NormalizeDir("///"), "NormalizeDir collapses trailing slashes")
            AssertEqual("/a/b", FilesCore.NormalizeDir("/a/b///"), "NormalizeDir strips trailing slashes")
            AssertTrue(FilesCore.ParentOf("/") Is Nothing, "Root has no parent")
            AssertEqual("/", FilesCore.ParentOf("/usr"), "Parent of /usr is /")
            AssertEqual("/a/b", FilesCore.ParentOf("/a/b/c"), "Parent of /a/b/c is /a/b")
            AssertEqual("Computer", FilesCore.DisplayName("/"), "Root display name")
            AssertEqual("docs", FilesCore.DisplayName("/home/u/docs/"), "Leaf display name")
            AssertEqual("/bin", FilesCore.JoinChild("/", "bin"), "JoinChild on root")
            AssertEqual("/a/b", FilesCore.JoinChild("/a", "b"), "JoinChild on subdir")
        End Sub

        Private Sub TestPathInputResolution()
            Dim home = "/home/tester"
            Dim cur = "/home/tester/work"

            Dim c1 = FilesCore.ResolveInputCandidates("~", cur, home)
            AssertEqual(1, c1.Count, "~ count")
            AssertEqual(home, c1(0), "~ resolves to home")

            Dim c2 = FilesCore.ResolveInputCandidates("~/My Docs/测试", cur, home)
            AssertEqual("/home/tester/My Docs/测试", c2(0), "~/ with spaces and Unicode")

            Dim c3 = FilesCore.ResolveInputCandidates("../other", cur, home)
            AssertEqual("/home/tester/other", c3(0), "relative .. resolves against current")

            Dim c4 = FilesCore.ResolveInputCandidates("file:///tmp/hello%20world/%E4%B8%AD%E6%96%87", cur, home)
            AssertEqual("/tmp/hello world/中文", c4(0), "file:// URI unescapes spaces and UTF-8")

            Dim cRemote = FilesCore.ResolveInputCandidates("file://remote.example/tmp", cur, home)
            AssertTrue(cRemote Is Nothing, "Remote file:// host must be rejected")

            Dim cLeadSpace = FilesCore.ResolveInputCandidates(" /tmp ", cur, home)
            AssertEqual(2, cLeadSpace.Count, "Leading/trailing spaces produce literal then trimmed candidate")
            AssertEqual("/home/tester/work/ /tmp ", cLeadSpace(0), "Literal candidate first")
            AssertEqual("/tmp", cLeadSpace(1), "Trimmed candidate second")

            Dim cBlank = FilesCore.ResolveInputCandidates("   ", cur, home)
            AssertEqual(0, cBlank.Count, "Blank input yields empty candidates")

            Dim cNul = FilesCore.ResolveInputCandidates("/tmp/bad" & ChrW(0) & "path", cur, home)
            AssertTrue(cNul Is Nothing, "NUL byte must be rejected")
        End Sub

        Private Sub TestNavigationAndHistory()
            Dim root = MakeTempDir()
            Try
                Dim dA = Path.Combine(root, "alpha")
                Dim dB = Path.Combine(dA, "beta")
                Dim dC = Path.Combine(root, "gamma")
                Dim f1 = Path.Combine(root, "plain.txt")
                Directory.CreateDirectory(dB)
                Directory.CreateDirectory(dC)
                File.WriteAllText(f1, "hello")

                Dim ctrl = MakeSyncController(root)
                Dim lastFail As NavigationFailure = Nothing
                ctrl.OnNavigationFailed = Sub(f) lastFail = f

                ctrl.NavigateInitial(root)
                AssertEqual(root, ctrl.Current, "Initial current")
                AssertTrue(Not ctrl.History.CanGoBack, "No back initially")
                AssertTrue(Not ctrl.History.CanGoForward, "No forward initially")
                AssertTrue(ctrl.CanGoUp, "Temp dir can go up")

                ' Navigate root -> dA -> dB
                ctrl.Navigate(dA)
                ctrl.Navigate(dB)
                AssertEqual(dB, ctrl.Current, "At dB")
                AssertTrue(ctrl.History.CanGoBack, "CanGoBack at dB")
                AssertEqual(dA, ctrl.History.BackTarget, "Back target is dA")

                ' Navigating to same path does not duplicate history
                Dim backCount = ctrl.History.BackList.Count
                ctrl.Navigate(dB)
                AssertEqual(backCount, ctrl.History.BackList.Count, "Same path must not add history")

                ' Failed navigations must not change Current or pollute history
                AssertTrue(Not ctrl.NavigateInput("   "), "Blank input rejected")
                AssertEqual(ListingStatus.InvalidPath, lastFail.Status, "Blank -> InvalidPath")
                AssertEqual(dB, ctrl.Current, "Current preserved after blank")

                ctrl.NavigateInput(Path.Combine(root, "does-not-exist"))
                AssertEqual(ListingStatus.NotFound, lastFail.Status, "Missing -> NotFound")
                AssertEqual(dB, lastFail.StillShowing, "StillShowing reports last successful dir")
                AssertEqual(dB, ctrl.Current, "Current preserved after NotFound")
                AssertEqual(backCount, ctrl.History.BackList.Count, "History unpolluted after NotFound")

                ctrl.NavigateInput(f1)
                AssertEqual(ListingStatus.NotADirectory, lastFail.Status, "File -> NotADirectory")
                AssertEqual(dB, ctrl.Current, "Current preserved after NotADirectory")

                ' Back -> dA, Forward -> dB, Back -> dA, new navigation dC clears Forward
                ctrl.GoBack()
                AssertEqual(dA, ctrl.Current, "Back to dA")
                AssertTrue(ctrl.History.CanGoForward, "CanGoForward after Back")
                ctrl.GoForward()
                AssertEqual(dB, ctrl.Current, "Forward to dB")
                ctrl.GoBack()
                AssertEqual(dA, ctrl.Current, "Back to dA again")
                ctrl.Navigate(dC)
                AssertEqual(dC, ctrl.Current, "Navigated to dC")
                AssertTrue(Not ctrl.History.CanGoForward, "Forward cleared on new navigation")

                ' GoUp from dC -> root, and at / CanGoUp is False
                ctrl.GoUp()
                AssertEqual(root, ctrl.Current, "GoUp to root temp")
                ctrl.Navigate("/")
                AssertEqual("/", ctrl.Current, "At filesystem root")
                AssertTrue(Not ctrl.CanGoUp, "CanGoUp is False at /")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestRemovedFolderHandling()
            Dim root = MakeTempDir()
            Try
                Dim d1 = Path.Combine(root, "one")
                Dim d2 = Path.Combine(root, "two")
                Directory.CreateDirectory(d1)
                Directory.CreateDirectory(d2)

                Dim ctrl = MakeSyncController(root)
                Dim lastFail As NavigationFailure = Nothing
                Dim lastDisplay As DisplayState = Nothing
                ctrl.OnNavigationFailed = Sub(f) lastFail = f
                ctrl.OnDisplay = Sub(s) lastDisplay = s

                ctrl.NavigateInitial(root)
                ctrl.Navigate(d1)
                ctrl.Navigate(d2)

                ' Remove d1, then go Back -> should fail, drop d1 from history, keep d2
                Directory.Delete(d1)
                ctrl.GoBack()
                AssertEqual(d2, ctrl.Current, "Stay on d2 when back target was deleted")
                AssertEqual(ListingStatus.NotFound, lastFail.Status, "Deleted back target reports NotFound")
                AssertTrue(lastFail.DroppedFromHistory, "Dead history entry dropped")
                AssertEqual(root, ctrl.History.BackTarget, "Next back target is root")

                ' Now delete current folder d2 and reload -> CurrentUnavailable
                Directory.Delete(d2)
                ctrl.Reload()
                AssertTrue(lastDisplay.CurrentUnavailable, "Reloading deleted current marks CurrentUnavailable")
                AssertTrue(Not String.IsNullOrEmpty(lastDisplay.Placeholder), "Placeholder explains unavailability")
                AssertTrue(lastDisplay.Placeholder.Contains("doesn't exist"), "Placeholder mentions missing folder")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestGoUpFallbackAncestor()
            Dim root = MakeTempDir()
            Try
                Dim mid = Path.Combine(root, "mid")
                Dim leaf = Path.Combine(mid, "leaf")
                Directory.CreateDirectory(leaf)

                Dim ctrl = MakeSyncController(root)
                ctrl.NavigateInitial(leaf)
                Directory.Delete(mid, True)

                ctrl.GoUp()
                AssertEqual(root, ctrl.Current, "GoUp skips deleted mid and lands on existing ancestor root")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestInitialFallback()
            Dim root = MakeTempDir()
            Try
                Dim missing = Path.Combine(root, "nope")
                Dim ctrl = MakeSyncController(root)
                Dim failures As New List(Of NavigationFailure)()
                ctrl.OnNavigationFailed = Sub(f) failures.Add(f)

                ctrl.NavigateInitial(missing)
                AssertEqual(root, ctrl.Current, "Initial missing path falls back to Home")
                AssertEqual(1, failures.Count, "Initial failure reported")
                AssertEqual(root, failures(0).FallbackPath, "FallbackPath populated")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestSymlinks()
            Dim root = MakeTempDir()
            Try
                Dim realDir = Path.Combine(root, "real_target")
                Dim holder = Path.Combine(root, "holder")
                Directory.CreateDirectory(realDir)
                Directory.CreateDirectory(holder)
                Dim targetFile = Path.Combine(realDir, "note.txt")
                File.WriteAllText(targetFile, "12345")

                Dim dirLink = Path.Combine(holder, "link_to_dir")
                Dim fileLink = Path.Combine(holder, "link_to_file")
                Dim brokenLink = Path.Combine(holder, "broken_link")
                Directory.CreateSymbolicLink(dirLink, realDir)
                File.CreateSymbolicLink(fileLink, targetFile)
                File.CreateSymbolicLink(brokenLink, Path.Combine(root, "vanished"))

                Dim ctrl = MakeSyncController(root)
                ctrl.NavigateInitial(holder)

                Dim entries = ctrl.Listing.Entries
                Dim eDir = entries.First(Function(x) x.Name = "link_to_dir")
                Dim eFile = entries.First(Function(x) x.Name = "link_to_file")
                Dim eBroken = entries.First(Function(x) x.Name = "broken_link")

                AssertTrue(eDir.IsSymlink AndAlso eDir.IsDirectory, "Dir symlink classified as directory")
                AssertTrue(eDir.KindLabel.Contains("(link)"), "Dir symlink kind shows (link)")
                AssertTrue(eFile.IsSymlink AndAlso Not eFile.IsDirectory, "File symlink classified as file")
                AssertEqual("5 bytes", eFile.SizeText, "File symlink reports target size")
                AssertTrue(eBroken.IsSymlink AndAlso eBroken.IsBrokenLink, "Broken symlink detected")
                AssertEqual("Broken Link", eBroken.KindLabel, "Broken symlink kind label")

                ' Navigating into dir symlink preserves logical path and GoUp returns to holder
                ctrl.Navigate(dirLink)
                AssertEqual(dirLink, ctrl.Current, "Logical path preserved for dir symlink")
                AssertTrue(Not String.IsNullOrEmpty(ctrl.Listing.LinkTarget), "Listing records LinkTarget")
                ctrl.GoUp()
                AssertEqual(holder, ctrl.Current, "GoUp from symlinked dir returns to holder")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestFilteringAndHiddenPolicy()
            Dim root = MakeTempDir()
            Try
                Dim emptyDir = Path.Combine(root, "empty")
                Dim hiddenOnly = Path.Combine(root, "hidden_only")
                Dim subDir = Path.Combine(root, "nested")
                Directory.CreateDirectory(emptyDir)
                Directory.CreateDirectory(hiddenOnly)
                Directory.CreateDirectory(subDir)
                File.WriteAllText(Path.Combine(hiddenOnly, ".secret"), "x")
                File.WriteAllText(Path.Combine(root, "Alpha.txt"), "a")
                File.WriteAllText(Path.Combine(root, "beta.txt"), "b")
                File.WriteAllText(Path.Combine(root, ".dotfile"), "h")
                File.WriteAllText(Path.Combine(subDir, "AlphaNested.txt"), "n")

                Dim lastDisplay As DisplayState = Nothing
                Dim ctrl = MakeSyncController(root, showHidden:=False)
                ctrl.OnDisplay = Sub(s) lastDisplay = s

                ' Empty directory
                ctrl.NavigateInitial(emptyDir)
                AssertEqual(0, lastDisplay.Visible.Count, "Empty dir has 0 visible")
                AssertEqual("This folder is empty", lastDisplay.Placeholder, "Empty dir placeholder")
                AssertTrue(Not lastDisplay.CanClearFilter, "Empty dir cannot clear filter")

                ' Hidden-only directory
                ctrl.Navigate(hiddenOnly)
                AssertEqual(0, lastDisplay.Visible.Count, "Hidden-only dir has 0 visible when ShowHidden=False")
                AssertEqual(1, lastDisplay.Listing.HiddenCount, "HiddenCount = 1")
                AssertTrue(lastDisplay.Placeholder.Contains("hidden"), "Hidden-only placeholder mentions hidden")

                ' Non-empty directory: hidden excluded, filter is case-insensitive and non-recursive
                ctrl.Navigate(root)
                AssertTrue(Not lastDisplay.Visible.Any(Function(e) e.Name = ".dotfile"), "Dotfile hidden by default")
                ctrl.SetFilter("alpha")
                AssertEqual(1, lastDisplay.Visible.Count, "Filter matches only current-dir Alpha.txt (not nested)")
                AssertEqual("Alpha.txt", lastDisplay.Visible(0).Name, "Matched Alpha.txt")

                ' No-match state distinct from empty dir
                ctrl.SetFilter("zzzzz")
                AssertEqual(0, lastDisplay.Visible.Count, "No matches")
                AssertTrue(lastDisplay.CanClearFilter, "CanClearFilter is True on no-match")
                AssertTrue(lastDisplay.Placeholder.Contains("match"), "No-match placeholder mentions match")

                ' Clear filter restores items
                ctrl.SetFilter("")
                AssertTrue(lastDisplay.Visible.Count >= 4, "Clearing filter restores all visible entries")
                AssertTrue(lastDisplay.Placeholder Is Nothing, "No placeholder when items visible")

                ' Leaving folder clears active filter
                ctrl.SetFilter("alpha")
                ctrl.Navigate(subDir)
                AssertEqual("", ctrl.Filter, "Navigating to another folder clears filter")

                ' ShowHidden=True shows dotfiles
                Dim ctrlHidden = MakeSyncController(root, showHidden:=True)
                ctrlHidden.NavigateInitial(hiddenOnly)
                AssertEqual(1, ctrlHidden.Listing.Entries.Count, "ShowHidden=True includes .secret")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestUnicodeAndSpacesDir()
            Dim root = MakeTempDir()
            Try
                Dim spaceDir = Path.Combine(root, "Folder With Spaces 中文")
                Directory.CreateDirectory(spaceDir)
                Dim nfdName = "cafe" & ChrW(&H301) & " 报告.txt" ' NFD e + combining acute
                File.WriteAllText(Path.Combine(spaceDir, nfdName), "ok")
                File.WriteAllText(Path.Combine(spaceDir, "hello world.txt"), "hi")

                Dim lastDisplay As DisplayState = Nothing
                Dim ctrl = MakeSyncController(root)
                ctrl.OnDisplay = Sub(s) lastDisplay = s

                ctrl.NavigateInitial(root)
                AssertTrue(ctrl.NavigateInput("Folder With Spaces 中文"), "Navigate to Unicode/space relative path")
                AssertEqual(spaceDir, ctrl.Current, "Current is space/Unicode folder")
                AssertEqual(2, lastDisplay.Visible.Count, "Both files listed")

                ' Filter with NFC "café" matches NFD filename
                ctrl.SetFilter("café")
                AssertEqual(1, lastDisplay.Visible.Count, "NFC filter matches NFD filename")
                ctrl.SetFilter("报告")
                AssertEqual(1, lastDisplay.Visible.Count, "CJK filter matches")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestPermissions()
            If NativeBridge.geteuid() = 0UI Then
                Console.WriteLine("    (skipping chmod 000 permission test when running as root)")
                Return
            End If
            Dim root = MakeTempDir()
            Dim locked = Path.Combine(root, "locked")
            Dim child = Path.Combine(locked, "inside")
            Try
                Directory.CreateDirectory(child)
                NativeBridge.chmod(locked, 0UI)

                Dim ctrl = MakeSyncController(root)
                Dim lastFail As NavigationFailure = Nothing
                ctrl.OnNavigationFailed = Sub(f) lastFail = f

                ctrl.NavigateInitial(root)
                ctrl.Navigate(locked)
                AssertEqual(ListingStatus.AccessDenied, lastFail.Status, "Locked dir reports AccessDenied")
                AssertEqual(root, ctrl.Current, "Current remains root after AccessDenied")

                ctrl.NavigateInput(child)
                AssertEqual(ListingStatus.AccessDenied, lastFail.Status, "Child under non-traversable dir reports AccessDenied")
                AssertEqual(root, ctrl.Current, "Current remains root after child AccessDenied")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestLargeDirectory()
            Dim root = MakeTempDir()
            Try
                For i As Integer = 1 To 450
                    File.WriteAllText(Path.Combine(root, $"item-{i:D4}.txt"), "")
                Next
                Dim ctrl = MakeSyncController(root)
                Dim lastDisplay As DisplayState = Nothing
                ctrl.OnDisplay = Sub(s) lastDisplay = s

                ctrl.NavigateInitial(root)
                AssertEqual(450, lastDisplay.Visible.Count, "All 450 entries loaded")
                Dim iconSummary = FilesCore.SummaryText(lastDisplay.Listing, lastDisplay.Visible.Count, "", iconMode:=True)
                Dim listSummary = FilesCore.SummaryText(lastDisplay.Listing, lastDisplay.Visible.Count, "", iconMode:=False)
                AssertTrue(iconSummary.Contains("first 400"), "Icon summary notes 400-tile cap")
                AssertTrue(Not listSummary.Contains("first 400"), "List summary shows full list without cap note")

                ' Generation check invalidates old batch fill on filter change
                Dim oldGen = lastDisplay.Generation
                ctrl.SetFilter("item-001")
                AssertTrue(Not ctrl.IsCurrentView(oldGen), "Old view generation invalidated after filter")
                AssertTrue(ctrl.IsCurrentView(lastDisplay.Generation), "New view generation is current")
                AssertEqual(10, lastDisplay.Visible.Count, "Filtered to item-0010..item-0019")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestStaleResultsDiscarded()
            Dim root = MakeTempDir()
            Try
                Dim dA = Path.Combine(root, "a")
                Dim dB = Path.Combine(root, "b")
                Dim dC = Path.Combine(root, "c")
                Directory.CreateDirectory(dA)
                Directory.CreateDirectory(dB)
                Directory.CreateDirectory(dC)
                File.WriteAllText(Path.Combine(dC, "final.txt"), "c")

                Dim workQueue As New List(Of Action)()
                Dim postQueue As New List(Of Action)()
                Dim reader As New DirectoryReader()
                Dim ctrl As New FilesBrowserController(reader, Sub(p) postQueue.Add(p), Sub(w) workQueue.Add(w)) With {.Home = root}

                Dim displays As New List(Of DisplayState)()
                ctrl.OnDisplay = Sub(s) displays.Add(s)

                ' Rapidly issue A, B, C before any completes
                ctrl.Navigate(dA)
                ctrl.Navigate(dB)
                ctrl.Navigate(dC)
                AssertEqual(3, workQueue.Count, "Three background jobs queued")

                ' Execute C first, then stale A and B out of order
                workQueue(2)()
                workQueue(0)()
                workQueue(1)()
                For Each p In postQueue
                    p()
                Next

                AssertEqual(dC, ctrl.Current, "Final current is C")
                AssertEqual(1, displays.Count, "Only C published to view")
                AssertEqual(2, ctrl.StaleResultsDiscarded, "Stale A and B discarded")
                AssertTrue(Not ctrl.History.CanGoBack, "Stale A and B did not pollute history")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestBackgroundThreadAndCancel()
            Dim root = MakeTempDir()
            Try
                File.WriteAllText(Path.Combine(root, "hello.txt"), "world")
                Dim mainThreadId = Thread.CurrentThread.ManagedThreadId
                Dim postDone As New ManualResetEventSlim(False)
                Dim posted As Action = Nothing
                Dim workerThreadId As Integer = -1

                Dim reader As New DirectoryReader With {
                    .ExecutableProbe = Function(p)
                                           workerThreadId = Thread.CurrentThread.ManagedThreadId
                                           Return False
                                       End Function}
                Dim ctrl As New FilesBrowserController(reader, Sub(a)
                                                                   posted = a
                                                                   postDone.Set()
                                                               End Sub) With {.Home = root}
                ctrl.NavigateInitial(root)
                AssertTrue(postDone.Wait(5000), "Background load completes within 5s")
                AssertTrue(workerThreadId <> mainThreadId, "DirectoryReader ran off the UI thread")
                posted()
                AssertEqual(root, ctrl.Current, "Posted completion updated controller on UI thread")

                ' CancelPending discards in-flight completion
                Dim d2 = Path.Combine(root, "sub")
                Directory.CreateDirectory(d2)
                postDone.Reset()
                posted = Nothing
                ctrl.Navigate(d2)
                ctrl.CancelPending()
                If postDone.Wait(2000) AndAlso posted IsNot Nothing Then posted()
                AssertEqual(root, ctrl.Current, "Cancelled request did not change Current")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestFilterPreservedDuringLoad()
            Dim root = MakeTempDir()
            Try
                Dim d2 = Path.Combine(root, "sub")
                Directory.CreateDirectory(d2)
                File.WriteAllText(Path.Combine(d2, "report.txt"), "r")
                File.WriteAllText(Path.Combine(d2, "other.txt"), "o")

                Dim workQueue As New List(Of Action)()
                Dim postQueue As New List(Of Action)()
                Dim ctrl As New FilesBrowserController(New DirectoryReader(), Sub(p) postQueue.Add(p), Sub(w) workQueue.Add(w)) With {.Home = root}
                Dim lastDisplay As DisplayState = Nothing
                ctrl.OnDisplay = Sub(s) lastDisplay = s

                ctrl.NavigateInitial(root)
                workQueue(0)() : postQueue(0)()
                workQueue.Clear() : postQueue.Clear()

                ' Start navigating to d2, and while it is loading type a filter "report"
                ctrl.Navigate(d2)
                ctrl.SetFilter("report")
                workQueue(0)() : postQueue(0)()

                AssertEqual(d2, ctrl.Current, "Arrived at d2")
                AssertEqual("report", ctrl.Filter, "Filter typed during load is preserved")
                AssertEqual(1, lastDisplay.Visible.Count, "Only report.txt visible")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestOpenActionDispatch()
            Dim root = MakeTempDir()
            Try
                Dim subDir = Path.Combine(root, "sub")
                Dim appDir = Path.Combine(root, "Demo.app")
                Directory.CreateDirectory(subDir)
                Directory.CreateDirectory(appDir)

                Dim exeFile = Path.Combine(root, "setup.exe")
                Dim msiFile = Path.Combine(root, "pkg.msi")
                Dim elfFile = Path.Combine(root, "tool")
                Dim machoFile = Path.Combine(root, "macbin")
                Dim debFile = Path.Combine(root, "app.deb")
                Dim brokenLink = Path.Combine(root, "deadlink")

                File.WriteAllBytes(exeFile, {&H4D, &H5A, 0, 0})
                File.WriteAllText(msiFile, "msi")
                File.WriteAllBytes(elfFile, {&H7F, AscW("E"c), AscW("L"c), AscW("F"c)})
                File.WriteAllBytes(machoFile, {&HCF, &HFA, &HED, &HFE})
                File.WriteAllText(debFile, "deb")
                File.CreateSymbolicLink(brokenLink, Path.Combine(root, "nope"))

                Dim isBundle As Func(Of String, Boolean) = Function(p) p.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                Dim allExec As Func(Of String, Boolean) = Function(p) True
                Dim noExec As Func(Of String, Boolean) = Function(p) False
                Dim noPe As Func(Of String, Boolean) = Function(p) False

                ' Regular folder -> OpenDirectory
                Dim aDir = FilesCore.ResolveOpenAction(root, "sub", isBundle, allExec, noPe)
                AssertEqual(OpenActionKind.OpenDirectory, aDir.Kind, "Regular dir opens as directory")
                AssertEqual(subDir, aDir.TargetPath, "Regular dir target")

                ' Broken symlink -> Notice
                Dim aBroken = FilesCore.ResolveOpenAction(root, "deadlink", isBundle, allExec, noPe)
                AssertEqual(OpenActionKind.Notice, aBroken.Kind, "Broken symlink produces notice")

                ' .exe with olympium-wine-exec -> Wine runner
                Dim aExe = FilesCore.ResolveOpenAction(root, "setup.exe", isBundle, allExec, noPe)
                AssertEqual(OpenActionKind.LaunchCommand, aExe.Kind, ".exe launches command")
                AssertEqual("/usr/libexec/dev-desktop/olympium-wine-exec", aExe.Argv(0), ".exe uses olympium-wine-exec")
                AssertEqual(exeFile, aExe.Argv(1), ".exe path passed")

                ' .msi without olympium-wine-exec -> dev-install open fallback
                Dim aMsi = FilesCore.ResolveOpenAction(root, "pkg.msi", isBundle, noExec, noPe)
                AssertEqual(OpenActionKind.LaunchCommand, aMsi.Kind, ".msi falls back to dev-install")
                AssertEqual("/usr/bin/dev-install", aMsi.Argv(0), ".msi fallback uses dev-install")

                ' Executable ELF -> olympium-run
                Dim aElf = FilesCore.ResolveOpenAction(root, "tool", isBundle, allExec, noPe)
                AssertEqual(OpenActionKind.LaunchCommand, aElf.Kind, "ELF launches command")
                AssertEqual("/usr/libexec/dev-desktop/olympium-run", aElf.Argv(0), "ELF uses olympium-run")

                ' Bare Mach-O -> olympium-mac-run
                Dim aMac = FilesCore.ResolveOpenAction(root, "macbin", isBundle, allExec, noPe)
                AssertEqual(OpenActionKind.LaunchCommand, aMac.Kind, "Mach-O launches command")
                AssertEqual("/usr/libexec/dev-desktop/olympium-mac-run", aMac.Argv(0), "Mach-O uses olympium-mac-run")

                ' .app bundle -> dev-install open (not OpenDirectory)
                Dim aApp = FilesCore.ResolveOpenAction(root, "Demo.app", isBundle, allExec, noPe)
                AssertEqual(OpenActionKind.LaunchCommand, aApp.Kind, ".app bundle opens via dev-install")
                AssertEqual("/usr/bin/dev-install", aApp.Argv(0), ".app uses dev-install")

                ' .deb without dev-install -> StatusOnly (never executed)
                Dim aDebNoInst = FilesCore.ResolveOpenAction(root, "app.deb", isBundle, noExec, noPe)
                AssertEqual(OpenActionKind.StatusOnly, aDebNoInst.Kind, "Missing dev-install refuses to run")
                AssertTrue(aDebNoInst.Message.Contains("not on this image"), "Missing dev-install status message")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestSortingAndToggleHidden()
            Dim root = MakeTempDir()
            Try
                Directory.CreateDirectory(Path.Combine(root, "z_folder"))
                Directory.CreateDirectory(Path.Combine(root, "a_folder"))
                File.WriteAllText(Path.Combine(root, "file10.txt"), "1234567890")
                File.WriteAllText(Path.Combine(root, "file2.txt"), "12")
                File.WriteAllText(Path.Combine(root, "file1.txt"), "1")
                File.WriteAllText(Path.Combine(root, ".hidden"), "secret")

                Dim lastDisplay As DisplayState = Nothing
                Dim ctrl = MakeSyncController(root, showHidden:=False)
                ctrl.OnDisplay = Sub(s) lastDisplay = s
                ctrl.NavigateInitial(root)

                ' Default: folders first, natural numeric order
                Dim names = lastDisplay.Visible.Select(Function(e) e.Name).ToArray()
                AssertEqual("a_folder", names(0), "First folder a_folder")
                AssertEqual("z_folder", names(1), "Second folder z_folder")
                AssertEqual("file1.txt", names(2), "Natural sort: file1 first")
                AssertEqual("file2.txt", names(3), "Natural sort: file2 before file10")
                AssertEqual("file10.txt", names(4), "Natural sort: file10 after file2")

                ' Sort by Size descending (folders remain first, files largest first)
                ctrl.SetSort(SortField.Size) ' ascending
                AssertEqual("file1.txt", lastDisplay.Visible(2).Name, "Size asc: smallest file first")
                ctrl.SetSort(SortField.Size) ' descending
                AssertEqual("file10.txt", lastDisplay.Visible(2).Name, "Size desc: largest file first")

                ' ToggleShowHidden shows .hidden and toggling again hides it
                ctrl.ToggleShowHidden()
                AssertTrue(lastDisplay.Visible.Any(Function(e) e.Name = ".hidden"), "ToggleShowHidden reveals dotfiles")
                ctrl.ToggleShowHidden()
                AssertTrue(Not lastDisplay.Visible.Any(Function(e) e.Name = ".hidden"), "Second ToggleShowHidden hides dotfiles again")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub

        Private Sub TestPathTabCompletionAndFormatSize()
            AssertEqual("0 bytes", FilesCore.FormatSize(0), "0 bytes")
            AssertEqual("1 byte", FilesCore.FormatSize(1), "1 byte singular")
            AssertEqual("2 bytes", FilesCore.FormatSize(2), "2 bytes plural")
            AssertEqual("1.5 GB", FilesCore.FormatSize(CLng(1.5 * 1024L * 1024L * 1024L)), "GB formatting")

            Dim root = MakeTempDir()
            Try
                Directory.CreateDirectory(Path.Combine(root, "Projects"))
                Directory.CreateDirectory(Path.Combine(root, "DocAlpha"))
                Directory.CreateDirectory(Path.Combine(root, "DocBeta"))
                Directory.CreateDirectory(Path.Combine(root, ".config"))
                File.WriteAllText(Path.Combine(root, "ProjectFile.txt"), "x")

                ' Unique match appends trailing slash (ignores file ProjectFile.txt)
                Dim c1 = FilesCore.CompleteDirectoryPath(Path.Combine(root, "Proj"), root, root, showHidden:=False)
                AssertEqual(1, c1.MatchCount, "Unique folder match")
                AssertEqual(Path.Combine(root, "Projects") & "/", c1.Completed, "Unique match appends /")

                ' Multiple matches complete common prefix and provide hint
                Dim c2 = FilesCore.CompleteDirectoryPath(Path.Combine(root, "do"), root, root, showHidden:=False)
                AssertEqual(2, c2.MatchCount, "Two Doc* folder matches")
                AssertEqual(Path.Combine(root, "Doc"), c2.Completed, "Common prefix completed")
                AssertTrue(c2.Hint.Contains("DocAlpha") AndAlso c2.Hint.Contains("DocBeta"), "Hint lists candidates")

                ' Hidden folder ignored unless prefix starts with '.' or showHidden=True
                Dim c3 = FilesCore.CompleteDirectoryPath(root & "/", root, root, showHidden:=False)
                AssertEqual(3, c3.MatchCount, "Hidden folder excluded by default")
                Dim c4 = FilesCore.CompleteDirectoryPath(Path.Combine(root, ".co"), root, root, showHidden:=False)
                AssertEqual(1, c4.MatchCount, "Explicit dot prefix completes hidden folder")
                AssertEqual(Path.Combine(root, ".config") & "/", c4.Completed, "Completed .config/")

                ' ~ expands to home/
                Dim cHome = FilesCore.CompleteDirectoryPath("~", root, root, showHidden:=False)
                AssertEqual(root & "/", cHome.Completed, "~ completes to home/")
            Finally
                SafeDeleteDir(root)
            End Try
        End Sub
    End Module

End Namespace
