' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' GTK-independent core of the Files browser: path entry resolution, directory
' reading (off the GTK main thread), in-folder name filtering, back/forward
' history and the navigation controller that discards stale results.
'
' Nothing in this file touches GTK, so it is exercised headlessly by
' vbnet/Olympium.Tests. FilesApp.vb owns the widgets and only renders the
' DisplayState / NavigationFailure objects produced here.
'
' Path model: Files keeps *logical* paths. Following a symbolic link to a
' folder shows the link's path (like `cd` in a shell), so "Enclosing Folder"
' returns to the folder that contains the link. ".." in a typed path is
' resolved lexically for the same reason.

Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Text
Imports System.Threading
Imports System.Threading.Tasks

Namespace Olympium

    Public Enum ListingStatus
        Ok
        NotFound
        NotADirectory
        AccessDenied
        InvalidPath
        Failed
        Cancelled
    End Enum

    Public Enum NavigationKind
        NewLocation
        Back
        Forward
        Reload
    End Enum

    Public Enum NavigationSource
        Other
        PathEntry
        Initial
    End Enum

    Public Enum SortField
        Name
        Kind
        Size
    End Enum

    Public NotInheritable Class FileEntry
        Public Property Name As String = ""
        Public Property FullPath As String = ""
        ' NFC-normalized name used for filtering, so a name written in
        ' decomposed form (common on files copied from macOS) still matches.
        Public Property SearchKey As String = ""
        Public Property IconKind As Integer = FilesCore.ITEM_DOCUMENT
        Public Property KindLabel As String = "Document"
        Public Property SizeText As String = "--"
        Public Property SizeBytes As Long = -1L
        Public Property IsDirectory As Boolean
        Public Property IsAppBundle As Boolean
        Public Property IsSymlink As Boolean
        Public Property IsBrokenLink As Boolean
        Public Property LinkTarget As String
        ' Cached PNG for an .app bundle icon, prepared off the main thread.
        Public Property BundleIconPng As String
    End Class

    Public NotInheritable Class DirectoryListing
        Public Property Path As String = ""
        Public Property Status As ListingStatus = ListingStatus.Ok
        Public Property Detail As String = ""
        Public Property Entries As New List(Of FileEntry)()
        Public Property HiddenCount As Integer
        ' When Path itself is a symbolic link, where it points.
        Public Property LinkTarget As String
    End Class

    ''' <summary>What the view should show for the current folder.</summary>
    Public NotInheritable Class DisplayState
        Public Property Generation As Integer
        Public Property Listing As DirectoryListing
        Public Property Visible As New List(Of FileEntry)()
        Public Property Filter As String = ""
        Public Property PathChanged As Boolean
        ' True when produced by a finished navigation/reload, False for a filter change.
        Public Property FromNavigation As Boolean
        ' True when the folder being shown could not be re-read (removed,
        ' permission revoked). Visible is empty and Placeholder explains why.
        Public Property CurrentUnavailable As Boolean
        Public Property Placeholder As String
        Public Property CanClearFilter As Boolean
    End Class

    Public NotInheritable Class NavigationFailure
        Public Property RequestedPath As String = ""
        Public Property Status As ListingStatus
        Public Property Message As String = ""
        Public Property Kind As NavigationKind
        Public Property Source As NavigationSource
        Public Property DroppedFromHistory As Boolean
        ' Folder that is still shown (the last one that loaded successfully).
        Public Property StillShowing As String
        Public Property FallbackPath As String
    End Class

    Public NotInheritable Class PathCompletion
        Public Property Completed As String = ""
        Public Property MatchCount As Integer
        Public Property Hint As String = ""
    End Class

    Public Module FilesCore
        Public Const ITEM_DOCUMENT As Integer = 0
        Public Const ITEM_FOLDER As Integer = 1
        Public Const ITEM_DISK As Integer = 2
        Public Const ITEM_PACKAGE As Integer = 3
        Public Const ITEM_WINDOWS_EXE As Integer = 4

        ' The icon view has always been limited to this many tiles; the list
        ' view shows every entry.
        Public Const IconTileLimit As Integer = 400

        Public Function IsRoot(p As String) As Boolean
            Return p = "/"
        End Function

        ''' <summary>Strip a trailing separator (except for "/").</summary>
        Public Function NormalizeDir(p As String) As String
            If String.IsNullOrEmpty(p) Then Return p
            Dim t = p
            While t.Length > 1 AndAlso t.EndsWith("/"c)
                t = t.Substring(0, t.Length - 1)
            End While
            Return t
        End Function

        Public Function JoinChild(dir As String, name As String) As String
            If IsRoot(dir) Then Return "/" & name
            Return dir & "/" & name
        End Function

        ''' <summary>Lexical parent; Nothing for the root.</summary>
        Public Function ParentOf(p As String) As String
            If String.IsNullOrEmpty(p) OrElse IsRoot(p) Then Return Nothing
            Dim t = NormalizeDir(p)
            Dim idx = t.LastIndexOf("/"c)
            If idx <= 0 Then Return "/"
            Return t.Substring(0, idx)
        End Function

        ''' <summary>All lexical ancestors, nearest first, ending with "/".</summary>
        Public Function AncestorsOf(p As String) As List(Of String)
            Dim result As New List(Of String)()
            Dim cur = ParentOf(p)
            While cur IsNot Nothing
                result.Add(cur)
                cur = ParentOf(cur)
            End While
            Return result
        End Function

        Public Function NearestExistingAncestor(p As String) As String
            For Each a In AncestorsOf(p)
                If Directory.Exists(a) Then Return a
            Next
            Return "/"
        End Function

        Public Function DisplayName(p As String) As String
            If String.IsNullOrEmpty(p) OrElse IsRoot(p) Then Return "Computer"
            Dim t = NormalizeDir(p)
            Return t.Substring(t.LastIndexOf("/"c) + 1)
        End Function

        ''' <summary>
        ''' Turns text typed into the path entry into candidate absolute paths,
        ''' most literal first. Supports absolute paths, "~" / "~/...", paths
        ''' relative to the current folder, "." / "..", and pasted file:// URIs.
        ''' Returns an empty list for blank input and Nothing for input that can
        ''' never be a path (for example, containing NUL).
        ''' </summary>
        Public Function ResolveInputCandidates(input As String, current As String, home As String) As List(Of String)
            Dim result As New List(Of String)()
            If input Is Nothing Then Return result
            ' Paste often brings a trailing newline; names never contain one.
            Dim raw = input.Trim(ChrW(10), ChrW(13), ChrW(9))
            If raw.Length = 0 OrElse raw.Trim().Length = 0 Then Return result
            If raw.IndexOf(ChrW(0)) >= 0 Then Return Nothing

            Dim forms As New List(Of String) From {raw}
            ' Leading/trailing spaces are legal in names but are usually an
            ' accident; the literal form is tried first, the trimmed one second.
            Dim trimmed = raw.Trim(" "c)
            If trimmed <> raw AndAlso trimmed.Length > 0 Then forms.Add(trimmed)

            For Each f In forms
                Dim abs = ResolveOne(f, current, home)
                If abs Is Nothing Then Continue For
                If Not result.Contains(abs) Then result.Add(abs)
            Next
            If result.Count = 0 Then Return Nothing
            Return result
        End Function

        Private Function ResolveOne(text As String, current As String, home As String) As String
            Dim t = text
            Try
                If t.StartsWith("file://", StringComparison.OrdinalIgnoreCase) Then
                    Dim u As Uri = Nothing
                    If Not Uri.TryCreate(t, UriKind.Absolute, u) OrElse Not u.IsFile Then Return Nothing
                    If Not String.IsNullOrEmpty(u.Host) AndAlso Not u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) Then Return Nothing
                    t = Uri.UnescapeDataString(u.AbsolutePath)
                End If
                If t = "~" Then
                    t = home
                ElseIf t.StartsWith("~/") Then
                    t = JoinChild(NormalizeDir(home), t.Substring(2))
                End If
                If Not t.StartsWith("/") Then
                    Dim baseDir = If(String.IsNullOrEmpty(current), Environment.CurrentDirectory, current)
                    t = JoinChild(NormalizeDir(baseDir), t)
                End If
                Return NormalizeDir(Path.GetFullPath(t))
            Catch
                Return Nothing
            End Try
        End Function

        Public Function FormatSize(length As Long) As String
            If length >= 1024L * 1024L * 1024L Then
                Return $"{length / 1073741824.0:F1} GB"
            ElseIf length >= 1024L * 1024L Then
                Return $"{length / 1048576.0:F1} MB"
            ElseIf length >= 1024L Then
                Return $"{length \ 1024L} KB"
            ElseIf length = 1L Then
                Return "1 byte"
            End If
            Return $"{length} bytes"
        End Function

        ''' <summary>
        ''' Single-level directory Tab-completion for the editable path bar.
        ''' Never recurses; respects showHidden unless the typed prefix starts with '.'.
        ''' </summary>
        Public Function CompleteDirectoryPath(input As String, current As String, home As String, showHidden As Boolean) As PathCompletion
            Dim empty As New PathCompletion With {.Completed = If(input, "")}
            If String.IsNullOrEmpty(input) OrElse input.IndexOf(ChrW(0)) >= 0 Then Return empty

            Dim raw = input
            Dim expanded = raw
            If expanded = "~" Then
                Return New PathCompletion With {.Completed = NormalizeDir(home) & "/", .MatchCount = 1}
            ElseIf expanded.StartsWith("~/") Then
                expanded = JoinChild(NormalizeDir(home), expanded.Substring(2))
            ElseIf Not expanded.StartsWith("/") Then
                Dim baseDir = If(String.IsNullOrEmpty(current), Environment.CurrentDirectory, current)
                expanded = JoinChild(NormalizeDir(baseDir), expanded)
            End If

            Dim parentDir As String
            Dim prefix As String
            If expanded.EndsWith("/") Then
                parentDir = NormalizeDir(expanded)
                prefix = ""
            Else
                Dim slash = expanded.LastIndexOf("/"c)
                parentDir = If(slash <= 0, "/", expanded.Substring(0, slash))
                prefix = expanded.Substring(slash + 1)
            End If

            Dim includeHidden = showHidden OrElse prefix.StartsWith(".")
            Dim matches As New List(Of String)()
            Try
                For Each entry In Directory.EnumerateFileSystemEntries(parentDir)
                    Dim n = Path.GetFileName(entry)
                    If String.IsNullOrEmpty(n) Then Continue For
                    If n.StartsWith(".") AndAlso Not includeHidden Then Continue For
                    If Not n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) Then Continue For
                    If Directory.Exists(entry) Then matches.Add(n)
                Next
            Catch
                Return empty
            End Try

            If matches.Count = 0 Then Return empty
            matches.Sort(AddressOf CompareNatural)

            Dim completedName As String
            Dim appendSlash As Boolean = False
            If matches.Count = 1 Then
                completedName = matches(0)
                appendSlash = True
            Else
                completedName = matches(0)
                For i As Integer = 1 To matches.Count - 1
                    Dim m = matches(i)
                    Dim maxLen = Math.Min(completedName.Length, m.Length)
                    Dim k = 0
                    While k < maxLen AndAlso Char.ToUpperInvariant(completedName(k)) = Char.ToUpperInvariant(m(k))
                        k += 1
                    End While
                    completedName = completedName.Substring(0, k)
                    If completedName.Length = 0 Then Exit For
                Next
            End If

            Dim joined = JoinChild(parentDir, completedName)
            If appendSlash AndAlso Not joined.EndsWith("/") Then joined &= "/"
            Dim hint As String = ""
            If matches.Count > 1 Then
                Dim shown = New List(Of String)()
                For i As Integer = 0 To Math.Min(matches.Count - 1, 3)
                    shown.Add(matches(i))
                Next
                hint = $"{matches.Count} matching folders: {String.Join(", ", shown)}{If(matches.Count > 4, ", ...", "")}"
            End If
            Return New PathCompletion With {.Completed = joined, .MatchCount = matches.Count, .Hint = hint}
        End Function

        Public Function SearchKeyFor(name As String) As String
            If String.IsNullOrEmpty(name) Then Return ""
            Try
                Return name.Normalize(NormalizationForm.FormC)
            Catch
                Return name
            End Try
        End Function

        ''' <summary>
        ''' Case-insensitive "name contains" filter over the entries already
        ''' read for the current folder. Never touches the disk and never
        ''' recurses into sub-folders.
        ''' </summary>
        Public Function FilterEntries(entries As IList(Of FileEntry), filter As String) As List(Of FileEntry)
            Dim result As New List(Of FileEntry)()
            If entries Is Nothing Then Return result
            If String.IsNullOrEmpty(filter) Then
                result.AddRange(entries)
                Return result
            End If
            Dim key = SearchKeyFor(filter)
            For Each e In entries
                Dim hay = If(String.IsNullOrEmpty(e.SearchKey), e.Name, e.SearchKey)
                If hay.Contains(key, StringComparison.OrdinalIgnoreCase) Then result.Add(e)
            Next
            Return result
        End Function

        ''' <summary>
        ''' Case-insensitive natural string comparison so "file2" sorts before "file10".
        ''' </summary>
        Public Function CompareNatural(a As String, b As String) As Integer
            If a Is Nothing Then a = ""
            If b Is Nothing Then b = ""
            Dim ia = 0, ib = 0
            While ia < a.Length AndAlso ib < b.Length
                Dim ca = a(ia), cb = b(ib)
                If Char.IsAsciiDigit(ca) AndAlso Char.IsAsciiDigit(cb) Then
                    Dim sa = ia, sb = ib
                    While ia < a.Length AndAlso a(ia) = "0"c : ia += 1 : End While
                    While ib < b.Length AndAlso b(ib) = "0"c : ib += 1 : End While
                    Dim da = ia, db = ib
                    While ia < a.Length AndAlso Char.IsAsciiDigit(a(ia)) : ia += 1 : End While
                    While ib < b.Length AndAlso Char.IsAsciiDigit(b(ib)) : ib += 1 : End While
                    Dim lenA = ia - da, lenB = ib - db
                    If lenA <> lenB Then Return lenA.CompareTo(lenB)
                    For k = 0 To lenA - 1
                        Dim d = AscW(a(da + k)) - AscW(b(db + k))
                        If d <> 0 Then Return d
                    Next
                    ' Shorter leading-zero run comes first (e.g. "2" before "02").
                    Dim rawDiff = (ia - sa) - (ib - sb)
                    If rawDiff <> 0 Then Return rawDiff
                Else
                    Dim ua = Char.ToUpperInvariant(ca), ub = Char.ToUpperInvariant(cb)
                    If ua <> ub Then Return AscW(ua) - AscW(ub)
                    ia += 1 : ib += 1
                End If
            End While
            If a.Length <> b.Length Then Return a.Length.CompareTo(b.Length)
            Return StringComparer.Ordinal.Compare(a, b)
        End Function

        ''' <summary>
        ''' Sorts entries in-place: regular folders first (app bundles treated as
        ''' files), then by the chosen column, with natural name as tie-breaker.
        ''' </summary>
        Public Sub SortEntries(entries As List(Of FileEntry), field As SortField, descending As Boolean, Optional foldersFirst As Boolean = True)
            If entries Is Nothing OrElse entries.Count <= 1 Then Return
            entries.Sort(Function(a, b)
                             If foldersFirst Then
                                 Dim fa = a.IsDirectory AndAlso Not a.IsAppBundle
                                 Dim fb = b.IsDirectory AndAlso Not b.IsAppBundle
                                 If fa <> fb Then Return If(fa, -1, 1)
                             End If
                             Dim cmp As Integer
                             Select Case field
                                 Case SortField.Kind
                                     cmp = StringComparer.OrdinalIgnoreCase.Compare(a.KindLabel, b.KindLabel)
                                     If cmp = 0 Then cmp = CompareNatural(a.Name, b.Name)
                                 Case SortField.Size
                                     cmp = a.SizeBytes.CompareTo(b.SizeBytes)
                                     If cmp = 0 Then cmp = CompareNatural(a.Name, b.Name)
                                 Case Else
                                     cmp = CompareNatural(a.Name, b.Name)
                             End Select
                             Return If(descending, -cmp, cmp)
                         End Function)
        End Sub

        Public Function FailureMessage(status As ListingStatus, p As String, Optional detail As String = "") As String
            Select Case status
                Case ListingStatus.NotFound
                    Return $"'{p}' doesn't exist or has been removed."
                Case ListingStatus.NotADirectory
                    Return $"'{p}' is a file, not a folder."
                Case ListingStatus.AccessDenied
                    Return $"You don't have permission to open '{p}'."
                Case ListingStatus.InvalidPath
                    Return $"'{p}' isn't a valid folder path."
                Case ListingStatus.Cancelled
                    Return "Loading was cancelled."
                Case Else
                    If String.IsNullOrEmpty(detail) Then Return $"'{p}' could not be opened."
                    Return $"'{p}' could not be opened: {detail}"
            End Select
        End Function

        Private Function Items(n As Integer) As String
            Return $"{n} {If(n = 1, "item", "items")}"
        End Function

        ''' <summary>Text for the status bar of a successfully read folder.</summary>
        Public Function SummaryText(listing As DirectoryListing, visibleCount As Integer, filter As String, iconMode As Boolean) As String
            If listing Is Nothing Then Return ""
            Dim total = listing.Entries.Count
            Dim sb As New StringBuilder()
            If total = 0 Then
                sb.Append(If(listing.HiddenCount > 0, "No visible items", "This folder is empty"))
            ElseIf String.IsNullOrEmpty(filter) Then
                sb.Append(Items(total))
            ElseIf visibleCount = 0 Then
                sb.Append($"No items match '{filter}'")
            Else
                sb.Append($"{visibleCount} of {Items(total)} match '{filter}'")
            End If
            If listing.HiddenCount > 0 Then sb.Append($" · {listing.HiddenCount} hidden")
            If iconMode AndAlso visibleCount > IconTileLimit Then
                sb.Append($" · icon view shows the first {IconTileLimit}; use List to see all")
            End If
            If Not String.IsNullOrEmpty(listing.LinkTarget) Then sb.Append($" · link to {listing.LinkTarget}")
            Return sb.ToString()
        End Function

        ''' <summary>Centered message for an empty content area; Nothing when items are shown.</summary>
        Public Function PlaceholderText(listing As DirectoryListing, visibleCount As Integer, filter As String) As String
            If listing Is Nothing Then Return Nothing
            If listing.Status <> ListingStatus.Ok Then Return FailureMessage(listing.Status, listing.Path, listing.Detail)
            If visibleCount > 0 Then Return Nothing
            If listing.Entries.Count = 0 Then
                Return If(listing.HiddenCount > 0, "This folder only contains hidden items", "This folder is empty")
            End If
            Return $"No items in '{DisplayName(listing.Path)}' match '{filter}'"
        End Function

        ''' <summary>Returns 1 for ELF, 2 for Mach-O/Fat, 0 otherwise.</summary>
        Public Function DetectBinaryKind(path As String) As Integer
            Try
                Using fs = File.OpenRead(path)
                    Dim b(3) As Byte
                    If fs.Read(b, 0, 4) <> 4 Then Return 0
                    If b(0) = &H7F AndAlso b(1) = AscW("E"c) AndAlso b(2) = AscW("L"c) AndAlso b(3) = AscW("F"c) Then Return 1
                    Dim magic As UInteger = (CUInt(b(0)) << 24) Or (CUInt(b(1)) << 16) Or (CUInt(b(2)) << 8) Or CUInt(b(3))
                    If magic = &HFEEDFACEUI OrElse magic = &HCEFAEDFEUI OrElse
                       magic = &HFEEDFACFUI OrElse magic = &HCFFAEDFEUI OrElse
                       magic = &HCAFEBABEUI OrElse magic = &HBEBAFECAUI Then Return 2
                End Using
            Catch
            End Try
            Return 0
        End Function

        ''' <summary>
        ''' Decides how Files opens an entry, preserving Wine (.exe/.msi/PE),
        ''' cross-arch ELF, Darling Mach-O, and dev-install package/bundle behavior.
        ''' </summary>
        Public Function ResolveOpenAction(currentDir As String, name As String,
                                          isBundle As Func(Of String, Boolean),
                                          isExec As Func(Of String, Boolean),
                                          isPe As Func(Of String, Boolean)) As OpenAction
            If String.IsNullOrEmpty(currentDir) OrElse String.IsNullOrEmpty(name) Then
                Return New OpenAction With {.Kind = OpenActionKind.None}
            End If
            Dim nextPath = JoinChild(currentDir, name)
            Try
                Dim fi As New FileInfo(nextPath)
                If fi.LinkTarget IsNot Nothing Then
                    Dim resolved = fi.ResolveLinkTarget(True)
                    If resolved Is Nothing OrElse (Not Directory.Exists(resolved.FullName) AndAlso Not File.Exists(resolved.FullName)) Then
                        Return New OpenAction With {.Kind = OpenActionKind.Notice, .Message = $"'{name}' is a broken link."}
                    End If
                End If
            Catch
            End Try

            Dim bundleCheck = isBundle IsNot Nothing AndAlso isBundle(nextPath)
            If Directory.Exists(nextPath) AndAlso Not bundleCheck Then
                Return New OpenAction With {.Kind = OpenActionKind.OpenDirectory, .TargetPath = nextPath}
            End If
            If Not File.Exists(nextPath) AndAlso Not Directory.Exists(nextPath) Then
                Return New OpenAction With {.Kind = OpenActionKind.Notice, .Message = $"'{name}' no longer exists or is a broken link."}
            End If

            ' 1. Windows .exe / .msi / PE -> launch via automatic Wine runner.
            If File.Exists(nextPath) AndAlso (nextPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) OrElse
                                              nextPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) OrElse
                                              (isPe IsNot Nothing AndAlso isPe(nextPath))) Then
                Dim wineExec = "/usr/libexec/dev-desktop/olympium-wine-exec"
                Dim argv = If(isExec IsNot Nothing AndAlso isExec(wineExec),
                              New String() {wineExec, nextPath},
                              New String() {"/usr/bin/dev-install", "open", nextPath})
                Return New OpenAction With {
                    .Kind = OpenActionKind.LaunchCommand,
                    .TargetPath = nextPath,
                    .Argv = argv,
                    .Message = $"Launching {name} with Wine..."}
            End If

            ' 2. Cross-arch Linux ELF or bare Mach-O -> run directly.
            If File.Exists(nextPath) Then
                Dim binKind = DetectBinaryKind(nextPath)
                If binKind = 1 AndAlso isExec IsNot Nothing AndAlso isExec(nextPath) Then
                    Dim runner = "/usr/libexec/dev-desktop/olympium-run"
                    Dim argv = If(isExec(runner), New String() {runner, nextPath}, New String() {nextPath})
                    Return New OpenAction With {
                        .Kind = OpenActionKind.LaunchCommand,
                        .TargetPath = nextPath,
                        .Argv = argv,
                        .Message = $"Launching {name}..."}
                ElseIf binKind = 2 Then
                    Dim macRunner = "/usr/libexec/dev-desktop/olympium-mac-run"
                    If isExec IsNot Nothing AndAlso isExec(macRunner) Then
                        Return New OpenAction With {
                            .Kind = OpenActionKind.LaunchCommand,
                            .TargetPath = nextPath,
                            .Argv = New String() {macRunner, nextPath, nextPath},
                            .Message = $"Launching {name} with Darling..."}
                    End If
                End If
            End If

            ' 3. Packages & app bundles (.deb, .rpm, .dmg, .pkg, .app, .apk, .hap) -> dev-install open.
            If isExec Is Nothing OrElse Not isExec("/usr/bin/dev-install") Then
                Return New OpenAction With {
                    .Kind = OpenActionKind.StatusOnly,
                    .TargetPath = nextPath,
                    .Message = "Install is not on this image. The file was not run."}
            End If
            Return New OpenAction With {
                .Kind = OpenActionKind.LaunchCommand,
                .TargetPath = nextPath,
                .Argv = New String() {"/usr/bin/dev-install", "open", nextPath},
                .Message = $"Opening {name}..."}
        End Function
    End Module

    Public Enum OpenActionKind
        None
        OpenDirectory
        LaunchCommand
        StatusOnly
        Notice
    End Enum

    Public NotInheritable Class OpenAction
        Public Property Kind As OpenActionKind = OpenActionKind.None
        Public Property TargetPath As String = ""
        Public Property Argv As String()
        Public Property Message As String = ""
    End Class

    ''' <summary>
    ''' Reads one folder (never recursively). Thread-safe and stateless apart
    ''' from the optional probes, so stale reads may overlap with new ones.
    ''' </summary>
    Public NotInheritable Class DirectoryReader
        Public Property ShowHidden As Boolean
        ' Optional, injected by FilesApp (they call into libolympium-native).
        Public Property BundleProbe As Func(Of String, Boolean)
        Public Property BundleIconProbe As Func(Of String, String)
        Public Property ExecutableProbe As Func(Of String, Boolean)

        Public Function Read(dirPath As String, token As CancellationToken) As DirectoryListing
            Dim result As New DirectoryListing With {.Path = dirPath}
            Try
                token.ThrowIfCancellationRequested()
                Try
                    Dim self As New DirectoryInfo(dirPath)
                    If self.LinkTarget IsNot Nothing Then
                        Dim resolved = self.ResolveLinkTarget(True)
                        result.LinkTarget = If(resolved IsNot Nothing, resolved.FullName, self.LinkTarget)
                    End If
                Catch
                End Try

                Dim di As New DirectoryInfo(dirPath)
                Dim n = 0
                For Each info In di.EnumerateFileSystemInfos()
                    n += 1
                    If (n And 255) = 0 Then token.ThrowIfCancellationRequested()
                    Dim name = info.Name
                    If name.StartsWith(".") AndAlso Not ShowHidden Then
                        result.HiddenCount += 1
                        Continue For
                    End If
                    result.Entries.Add(Classify(dirPath, name, info))
                Next
                token.ThrowIfCancellationRequested()
                result.Entries.Sort(AddressOf CompareEntries)
                result.Status = ListingStatus.Ok
            Catch ex As OperationCanceledException
                result = New DirectoryListing With {.Path = dirPath, .Status = ListingStatus.Cancelled}
            Catch ex As UnauthorizedAccessException
                result = New DirectoryListing With {.Path = dirPath, .Status = ListingStatus.AccessDenied, .Detail = ex.Message}
            Catch ex As DirectoryNotFoundException
                result = New DirectoryListing With {.Path = dirPath, .Status = ClassifyMissing(dirPath), .Detail = ex.Message}
            Catch ex As FileNotFoundException
                result = New DirectoryListing With {.Path = dirPath, .Status = ClassifyMissing(dirPath), .Detail = ex.Message}
            Catch ex As IOException
                result = New DirectoryListing With {.Path = dirPath, .Status = If(File.Exists(dirPath), ListingStatus.NotADirectory, ListingStatus.Failed), .Detail = ex.Message}
            Catch ex As Exception
                result = New DirectoryListing With {.Path = dirPath, .Status = ListingStatus.Failed, .Detail = ex.Message}
            End Try
            Return result
        End Function

        Private Shared Function ClassifyMissing(dirPath As String) As ListingStatus
            Try
                If File.Exists(dirPath) Then Return ListingStatus.NotADirectory
                ' stat() of a path below an unreadable folder fails with EACCES,
                ' which .NET reports as "not found"; tell the user the real reason.
                For Each a In FilesCore.AncestorsOf(dirPath)
                    If Directory.Exists(a) Then
                        If NativeBridge.access(a, NativeBridge.X_OK) <> 0 Then Return ListingStatus.AccessDenied
                        Exit For
                    End If
                Next
            Catch
            End Try
            Return ListingStatus.NotFound
        End Function

        Private Shared Function CompareEntries(a As FileEntry, b As FileEntry) As Integer
            Dim fa = a.IsDirectory AndAlso Not a.IsAppBundle
            Dim fb = b.IsDirectory AndAlso Not b.IsAppBundle
            If fa <> fb Then Return If(fa, -1, 1)
            Return FilesCore.CompareNatural(a.Name, b.Name)
        End Function

        Private Function SafeProbe(probe As Func(Of String, Boolean), p As String) As Boolean
            If probe Is Nothing Then Return False
            Try
                Return probe(p)
            Catch
                Return False
            End Try
        End Function

        Private Function Classify(dirPath As String, name As String, info As FileSystemInfo) As FileEntry
            Dim full = FilesCore.JoinChild(dirPath, name)
            Dim e As New FileEntry With {.Name = name, .FullPath = full, .SearchKey = FilesCore.SearchKeyFor(name)}
            Try
                Dim linkTarget As String = Nothing
                Try
                    linkTarget = info.LinkTarget
                Catch
                End Try
                Dim isLink = linkTarget IsNot Nothing
                e.IsSymlink = isLink
                e.LinkTarget = linkTarget
                Dim isDir As Boolean
                Dim isFile As Boolean
                Dim resolvedTarget As FileSystemInfo = Nothing
                If isLink Then
                    Try
                        resolvedTarget = info.ResolveLinkTarget(True)
                    Catch
                    End Try
                    ' Follow the link: a link to a folder behaves as a folder.
                    ' Note: on Linux .NET File.Exists() can return True for broken
                    ' symlinks via lstat fallback, so check the resolved target.
                    If resolvedTarget IsNot Nothing Then
                        isDir = Directory.Exists(resolvedTarget.FullName)
                        isFile = Not isDir AndAlso File.Exists(resolvedTarget.FullName)
                    End If
                    If Not isDir AndAlso Not isFile Then
                        e.IsBrokenLink = True
                        e.KindLabel = "Broken Link"
                        Return e
                    End If
                Else
                    isDir = TypeOf info Is DirectoryInfo
                    isFile = Not isDir
                End If

                If isDir Then
                    e.IsDirectory = True
                    e.IconKind = FilesCore.ITEM_FOLDER
                    If name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) AndAlso SafeProbe(BundleProbe, full) Then
                        e.IsAppBundle = True
                        e.KindLabel = "Application"
                        If BundleIconProbe IsNot Nothing Then
                            Try
                                e.BundleIconPng = BundleIconProbe(full)
                            Catch
                            End Try
                        End If
                    Else
                        e.KindLabel = "Folder"
                    End If
                ElseIf isFile Then
                    If name.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase) Then
                        e.KindLabel = "Disk Image" : e.IconKind = FilesCore.ITEM_DISK
                    ElseIf name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) OrElse
                           name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase) OrElse
                           name.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase) OrElse
                           name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) OrElse
                           name.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) Then
                        e.KindLabel = "Installer Package" : e.IconKind = FilesCore.ITEM_PACKAGE
                    ElseIf name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) Then
                        e.KindLabel = "Windows Program" : e.IconKind = FilesCore.ITEM_WINDOWS_EXE
                    ElseIf SafeProbe(ExecutableProbe, full) Then
                        e.KindLabel = "Program"
                    End If
                    Dim targetFile As FileInfo = Nothing
                    If isLink Then
                        targetFile = TryCast(info.ResolveLinkTarget(True), FileInfo)
                    Else
                        targetFile = TryCast(info, FileInfo)
                    End If
                    If targetFile IsNot Nothing Then
                        e.SizeBytes = targetFile.Length
                        e.SizeText = FilesCore.FormatSize(targetFile.Length)
                    End If
                End If
                If isLink Then e.KindLabel &= " (link)"
            Catch
                ' Entry vanished or cannot be inspected: keep it as a plain item.
            End Try
            Return e
        End Function
    End Class

    ''' <summary>Back/forward history. Only successful loads are committed.</summary>
    Public NotInheritable Class NavigationHistory
        Public Const MaxDepth As Integer = 200
        Private ReadOnly _back As New List(Of String)()
        Private ReadOnly _forward As New List(Of String)()

        Public Property Current As String = ""

        Public ReadOnly Property CanGoBack As Boolean
            Get
                Return _back.Count > 0
            End Get
        End Property

        Public ReadOnly Property CanGoForward As Boolean
            Get
                Return _forward.Count > 0
            End Get
        End Property

        Public ReadOnly Property BackTarget As String
            Get
                Return If(_back.Count > 0, _back(_back.Count - 1), Nothing)
            End Get
        End Property

        Public ReadOnly Property ForwardTarget As String
            Get
                Return If(_forward.Count > 0, _forward(_forward.Count - 1), Nothing)
            End Get
        End Property

        Public ReadOnly Property BackList As IReadOnlyList(Of String)
            Get
                Return _back.AsReadOnly()
            End Get
        End Property

        Public ReadOnly Property ForwardList As IReadOnlyList(Of String)
            Get
                Return _forward.AsReadOnly()
            End Get
        End Property

        Public Sub Commit(kind As NavigationKind, path As String)
            Select Case kind
                Case NavigationKind.NewLocation
                    If String.IsNullOrEmpty(Current) Then
                        Current = path
                    ElseIf path <> Current Then
                        _back.Add(Current)
                        If _back.Count > MaxDepth Then _back.RemoveAt(0)
                        _forward.Clear()
                        Current = path
                    End If
                Case NavigationKind.Back
                    If _back.Count = 0 Then Return
                    _back.RemoveAt(_back.Count - 1)
                    If Not String.IsNullOrEmpty(Current) Then _forward.Add(Current)
                    Current = path
                Case NavigationKind.Forward
                    If _forward.Count = 0 Then Return
                    _forward.RemoveAt(_forward.Count - 1)
                    If Not String.IsNullOrEmpty(Current) Then _back.Add(Current)
                    Current = path
                Case NavigationKind.Reload
                    Current = path
            End Select
        End Sub

        Public Sub DropBackTarget()
            If _back.Count > 0 Then _back.RemoveAt(_back.Count - 1)
        End Sub

        Public Sub DropForwardTarget()
            If _forward.Count > 0 Then _forward.RemoveAt(_forward.Count - 1)
        End Sub
    End Class

    ''' <summary>
    ''' Navigation state machine. Every public method must be called on the UI
    ''' thread; directory reads run through <see cref="StartWork"/> (a background
    ''' thread by default) and their results come back through <see cref="Post"/>.
    ''' Each request gets a generation number and only the newest request may
    ''' change history or the view, so quickly switching folders can never show
    ''' an older folder's contents.
    ''' </summary>
    Public NotInheritable Class FilesBrowserController
        Public ReadOnly Property History As New NavigationHistory()
        Public ReadOnly Property Reader As DirectoryReader
        Public Property Home As String = "/"

        Private ReadOnly _post As Action(Of Action)
        Private ReadOnly _startWork As Action(Of Action)
        Private _cts As CancellationTokenSource
        Private _requestGen As Integer
        Private _viewGen As Integer
        Private _listing As DirectoryListing
        Private _filter As String = ""
        Private _initialFallbacks As New List(Of String)()

        ' View callbacks (always invoked on the UI thread).
        Public Property OnLoading As Action(Of String)
        Public Property OnDisplay As Action(Of DisplayState)
        Public Property OnNavigationFailed As Action(Of NavigationFailure)

        Public Property PendingPath As String
        Public Property StaleResultsDiscarded As Integer

        Public Sub New(reader As DirectoryReader, post As Action(Of Action), Optional startWork As Action(Of Action) = Nothing)
            Me.Reader = reader
            _post = post
            _startWork = If(startWork, AddressOf DefaultStartWork)
        End Sub

        Private Shared Sub DefaultStartWork(work As Action)
            ' LongRunning: a hung network mount blocks a dedicated thread, not the pool.
            Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
        End Sub

        Public ReadOnly Property Current As String
            Get
                Return History.Current
            End Get
        End Property

        Public ReadOnly Property Filter As String
            Get
                Return _filter
            End Get
        End Property

        Public ReadOnly Property Listing As DirectoryListing
            Get
                Return _listing
            End Get
        End Property

        Public ReadOnly Property IsLoading As Boolean
            Get
                Return PendingPath IsNot Nothing
            End Get
        End Property

        Public ReadOnly Property CanGoUp As Boolean
            Get
                Return Not String.IsNullOrEmpty(Current) AndAlso Not FilesCore.IsRoot(Current)
            End Get
        End Property

        Public Function IsCurrentView(generation As Integer) As Boolean
            Return generation = _viewGen
        End Function

        Public Sub NavigateInitial(path As String)
            _initialFallbacks = New List(Of String)()
            For Each f In {Home, "/"}
                If Not String.IsNullOrEmpty(f) AndAlso Not _initialFallbacks.Contains(f) Then _initialFallbacks.Add(f)
            Next
            Dim c = FilesCore.ResolveInputCandidates(path, Environment.CurrentDirectory, Home)
            If c Is Nothing OrElse c.Count = 0 Then c = New List(Of String) From {Home}
            _initialFallbacks.Remove(c(0))
            Request(NavigationKind.NewLocation, c, NavigationSource.Initial)
        End Sub

        ''' <summary>Programmatic navigation (sidebar, opening a folder item). Absolute paths are used verbatim.</summary>
        Public Sub Navigate(path As String)
            Dim target As String = Nothing
            If Not String.IsNullOrEmpty(path) AndAlso path.StartsWith("/") AndAlso path.IndexOf(ChrW(0)) < 0 Then
                Try
                    target = FilesCore.NormalizeDir(System.IO.Path.GetFullPath(path))
                Catch
                    target = Nothing
                End Try
            Else
                Dim c = FilesCore.ResolveInputCandidates(path, Current, Home)
                If c IsNot Nothing AndAlso c.Count > 0 Then target = c(0)
            End If
            If target Is Nothing Then
                Fail(NavigationKind.NewLocation, NavigationSource.Other, If(path, ""), ListingStatus.InvalidPath, "")
                Return
            End If
            Request(NavigationKind.NewLocation, New List(Of String) From {target}, NavigationSource.Other)
        End Sub

        ''' <summary>Text submitted from the path entry. Returns False when it was rejected immediately.</summary>
        Public Function NavigateInput(text As String) As Boolean
            Dim c = FilesCore.ResolveInputCandidates(text, Current, Home)
            If c Is Nothing OrElse c.Count = 0 Then
                Fail(NavigationKind.NewLocation, NavigationSource.PathEntry, If(text, "").Trim(), ListingStatus.InvalidPath, "")
                Return False
            End If
            Request(NavigationKind.NewLocation, c, NavigationSource.PathEntry)
            Return True
        End Function

        Public Sub GoBack()
            If Not History.CanGoBack Then Return
            Request(NavigationKind.Back, New List(Of String) From {History.BackTarget}, NavigationSource.Other)
        End Sub

        Public Sub GoForward()
            If Not History.CanGoForward Then Return
            Request(NavigationKind.Forward, New List(Of String) From {History.ForwardTarget}, NavigationSource.Other)
        End Sub

        ''' <summary>
        ''' Enclosing folder. If the parent has been removed too, the nearest
        ''' ancestor that still exists is opened instead.
        ''' </summary>
        Public Sub GoUp()
            If Not CanGoUp Then Return
            Request(NavigationKind.NewLocation, FilesCore.AncestorsOf(Current), NavigationSource.Other)
        End Sub

        Public Sub Reload()
            If String.IsNullOrEmpty(Current) Then Return
            Request(NavigationKind.Reload, New List(Of String) From {Current}, NavigationSource.Other)
        End Sub

        Public Sub CancelPending()
            If _cts IsNot Nothing Then _cts.Cancel()
            _requestGen += 1
            PendingPath = Nothing
        End Sub

        Public Property SortField As SortField = SortField.Name
        Public Property SortDescending As Boolean

        Public Sub SetSort(field As SortField)
            If SortField = field Then
                SortDescending = Not SortDescending
            Else
                SortField = field
                SortDescending = False
            End If
            If _listing IsNot Nothing AndAlso _listing.Status = ListingStatus.Ok Then
                Publish(False, False)
            End If
        End Sub

        Public Sub ToggleShowHidden()
            Reader.ShowHidden = Not Reader.ShowHidden
            Reload()
        End Sub

        Public Sub SetFilter(text As String)
            Dim f = If(text, "")
            If f = _filter Then Return
            _filter = f
            If _listing IsNot Nothing Then Publish(False, False)
        End Sub

        Private Sub Request(kind As NavigationKind, candidates As List(Of String), source As NavigationSource)
            If _cts IsNot Nothing Then _cts.Cancel()
            Dim cts As New CancellationTokenSource()
            _cts = cts
            _requestGen += 1
            Dim gen = _requestGen
            Dim token = cts.Token
            Dim reader = Me.Reader
            Dim filterAtRequest = _filter
            PendingPath = candidates(0)
            If OnLoading IsNot Nothing Then OnLoading.Invoke(candidates(0))
            _startWork(Sub()
                           ' Candidates are tried in order; only "doesn't exist" moves on
                           ' to the next one, so a real blocker such as a permission
                           ' error is what gets reported.
                           Dim first As DirectoryListing = Nothing
                           Dim found As DirectoryListing = Nothing
                           Try
                               For Each c In candidates
                                   Dim l = reader.Read(c, token)
                                   If first Is Nothing Then first = l
                                   If l.Status <> ListingStatus.NotFound Then
                                       found = l
                                       Exit For
                                   End If
                               Next
                           Catch ex As Exception
                               found = New DirectoryListing With {.Path = candidates(0), .Status = ListingStatus.Failed, .Detail = ex.Message}
                           End Try
                           Dim result = If(found, first)
                           _post(Sub() Complete(gen, kind, source, candidates(0), result, filterAtRequest))
                       End Sub)
        End Sub

        Private Sub Complete(gen As Integer, kind As NavigationKind, source As NavigationSource, requested As String,
                             listing As DirectoryListing, filterAtRequest As String)
            If gen <> _requestGen Then
                StaleResultsDiscarded += 1
                Return
            End If
            PendingPath = Nothing
            If listing Is Nothing Then listing = New DirectoryListing With {.Path = requested, .Status = ListingStatus.Failed}

            If listing.Status = ListingStatus.Ok Then
                Dim changed = listing.Path <> History.Current
                History.Commit(kind, listing.Path)
                _listing = listing
                _initialFallbacks.Clear()
                ' The filter belongs to one folder; it is cleared on leaving it,
                ' unless it was typed while the new folder was loading.
                If changed AndAlso _filter = filterAtRequest Then _filter = ""
                Publish(changed, True)
                Return
            End If
            If listing.Status = ListingStatus.Cancelled Then Return

            If kind = NavigationKind.Reload AndAlso listing.Path = History.Current Then
                ' The folder on screen went away or became unreadable.
                _listing = listing
                Publish(False, True)
                Return
            End If

            Dim dropped = False
            If listing.Status = ListingStatus.NotFound Then
                If kind = NavigationKind.Back Then History.DropBackTarget() : dropped = True
                If kind = NavigationKind.Forward Then History.DropForwardTarget() : dropped = True
            End If
            Dim failure = MakeFailure(kind, source, listing.Path, listing.Status, listing.Detail)
            failure.DroppedFromHistory = dropped

            If String.IsNullOrEmpty(History.Current) AndAlso _initialFallbacks.Count > 0 Then
                Dim nextPath = _initialFallbacks(0)
                _initialFallbacks.RemoveAt(0)
                failure.FallbackPath = nextPath
                If OnNavigationFailed IsNot Nothing Then OnNavigationFailed.Invoke(failure)
                Request(NavigationKind.NewLocation, New List(Of String) From {nextPath}, NavigationSource.Initial)
                Return
            End If
            If OnNavigationFailed IsNot Nothing Then OnNavigationFailed.Invoke(failure)
        End Sub

        Private Function MakeFailure(kind As NavigationKind, source As NavigationSource, p As String, status As ListingStatus, detail As String) As NavigationFailure
            Return New NavigationFailure With {
                .RequestedPath = p, .Status = status, .Kind = kind, .Source = source,
                .Message = FilesCore.FailureMessage(status, p, detail),
                .StillShowing = If(String.IsNullOrEmpty(History.Current), Nothing, History.Current)}
        End Function

        Private Sub Fail(kind As NavigationKind, source As NavigationSource, p As String, status As ListingStatus, detail As String)
            ' A rejected request still supersedes whatever was loading before it.
            CancelPending()
            Dim failure = MakeFailure(kind, source, p, status, detail)
            If OnNavigationFailed IsNot Nothing Then OnNavigationFailed.Invoke(failure)
        End Sub

        Private Sub Publish(pathChanged As Boolean, fromNavigation As Boolean)
            _viewGen += 1
            Dim st As New DisplayState With {
                .Generation = _viewGen, .Listing = _listing, .Filter = _filter, .PathChanged = pathChanged,
                .FromNavigation = fromNavigation}
            If _listing.Status = ListingStatus.Ok Then
                st.Visible = FilesCore.FilterEntries(_listing.Entries, _filter)
                If SortField <> SortField.Name OrElse SortDescending Then
                    FilesCore.SortEntries(st.Visible, SortField, SortDescending, foldersFirst:=True)
                End If
            Else
                st.CurrentUnavailable = True
            End If
            st.Placeholder = FilesCore.PlaceholderText(_listing, st.Visible.Count, _filter)
            st.CanClearFilter = _listing.Status = ListingStatus.Ok AndAlso Not String.IsNullOrEmpty(_filter) AndAlso
                                st.Visible.Count = 0 AndAlso _listing.Entries.Count > 0
            If OnDisplay IsNot Nothing Then OnDisplay.Invoke(st)
        End Sub
    End Class

End Namespace
