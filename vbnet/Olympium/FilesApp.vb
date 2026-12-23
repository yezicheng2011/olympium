' Copyright 2026 Development Desktop contributors
' SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
'
' File browser in VB.NET (.NET 8) calling native GTK3 & Cairo.
' Clicking a Windows .exe automatically launches it transparently via Wine
' (olympium-wine-exec) with zero manual setup, matching native behavior.

Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Text

Namespace Olympium

    ' Navigation, history, filtering and directory reading live in
    ' FilesBrowserCore.vb (GTK-free, unit tested). This module owns the widgets.
    Public Module FilesApp
        Private _window As IntPtr
        Private _titleLabel As IntPtr
        Private _titleButton As IntPtr
        Private _titleStack As IntPtr
        Private _pathEntry As IntPtr
        Private _statusLabel As IntPtr
        Private _iconFlow As IntPtr
        Private _list As IntPtr
        Private _listScroll As IntPtr
        Private _iconScroll As IntPtr
        Private _backButton As IntPtr
        Private _forwardButton As IntPtr
        Private _upButton As IntPtr
        Private _btnGrid As IntPtr
        Private _btnList As IntPtr
        Private _colName As IntPtr
        Private _colKind As IntPtr
        Private _colSize As IntPtr
        Private _search As IntPtr
        Private _noticeBar As IntPtr
        Private _noticeLabel As IntPtr
        Private _placeholderBox As IntPtr
        Private _placeholderLabel As IntPtr
        Private _clearFilterButton As IntPtr
        Private _store As IntPtr
        Private _iconMode As Boolean = True

        Private _controller As FilesBrowserController
        Private _editingPath As Boolean
        Private _pathSubmitted As Boolean
        Private _suppressSearchChanged As Boolean
        Private _filterDebounceGen As Integer
        Private ReadOnly _placeButtons As New List(Of Tuple(Of IntPtr, String))()

        ' Lazy incremental filling: only the currently visible view (Icons or List)
        ' is populated; switching views populates the other view on demand.
        Private _displayGen As Integer = -1
        Private _visible As New List(Of FileEntry)()
        Private _iconFilledGen As Integer = -1
        Private _listFilledGen As Integer = -1
        Private _iconFillIndex As Integer
        Private _listFillIndex As Integer
        Private _fillPtr As IntPtr

        ' One pinned handler for all tiles (instead of two new pinned delegates
        ' per tile on every reload), keyed by the tile's widget pointer.
        Private ReadOnly _tileNames As New Dictionary(Of IntPtr, String)()
        Private ReadOnly _tileKinds As New Dictionary(Of IntPtr, Integer)()
        Private ReadOnly _tileBadges As New Dictionary(Of IntPtr, Integer)()
        Private _tileClickedPtr As IntPtr
        Private _tileDrawPtr As IntPtr

        ' libolympium-native's Mach-O helpers are called from the reader thread
        ' and the UI thread; they are serialized.
        Private ReadOnly _nativeLock As New Object()

        ' GDK keyvals (gdk/gdkkeysyms.h). VB names are case-insensitive, hence Lower/Upper.
        Private Const KEY_Tab As UInteger = &HFF09UI
        Private Const KEY_Escape As UInteger = &HFF1BUI
        Private Const KEY_Home As UInteger = &HFF50UI
        Private Const KEY_Left As UInteger = &HFF51UI
        Private Const KEY_Up As UInteger = &HFF52UI
        Private Const KEY_Right As UInteger = &HFF53UI
        Private Const KEY_F5 As UInteger = &HFFC2UI
        Private Const KEY_Period As UInteger = &H2EUI
        Private Const KEY_Digit1 As UInteger = &H31UI
        Private Const KEY_Digit2 As UInteger = &H32UI
        Private Const KEY_LowerF As UInteger = &H66UI
        Private Const KEY_UpperF As UInteger = &H46UI
        Private Const KEY_LowerH As UInteger = &H68UI
        Private Const KEY_UpperH As UInteger = &H48UI
        Private Const KEY_LowerL As UInteger = &H6CUI
        Private Const KEY_UpperL As UInteger = &H4CUI
        Private Const KEY_LowerR As UInteger = &H72UI
        Private Const KEY_UpperR As UInteger = &H52UI

        Private Sub PaintFolder(cr As IntPtr, scale As Double)
            cairo_save(cr)
            cairo_scale(cr, scale, scale)
            cairo_set_source_rgb(cr, 0.22, 0.56, 0.92)
            CairoRoundedRect(cr, 4, 4, 26, 14, 4)
            cairo_fill(cr)
            CairoRoundedRect(cr, 4, 10, 56, 38, 6)
            Dim body = cairo_pattern_create_linear(0, 10, 0, 48)
            cairo_pattern_add_color_stop_rgb(body, 0, 0.50, 0.80, 1.00)
            cairo_pattern_add_color_stop_rgb(body, 1, 0.26, 0.62, 0.97)
            cairo_set_source(cr, body)
            cairo_fill(cr)
            cairo_pattern_destroy(body)
            cairo_set_source_rgba(cr, 1, 1, 1, 0.45)
            CairoRoundedRect(cr, 5, 11, 54, 2, 1)
            cairo_fill(cr)
            cairo_restore(cr)
        End Sub

        Private Sub PaintDocument(cr As IntPtr, scale As Double)
            cairo_save(cr)
            cairo_scale(cr, scale, scale)
            cairo_move_to(cr, 16, 3) : cairo_line_to(cr, 38, 3) : cairo_line_to(cr, 48, 13)
            cairo_line_to(cr, 48, 49) : cairo_line_to(cr, 16, 49) : cairo_close_path(cr)
            cairo_set_source_rgb(cr, 1, 1, 1)
            cairo_fill_preserve(cr)
            cairo_set_source_rgb(cr, 0.78, 0.79, 0.82)
            cairo_set_line_width(cr, 1)
            cairo_stroke(cr)
            cairo_move_to(cr, 38, 3) : cairo_line_to(cr, 38, 13) : cairo_line_to(cr, 48, 13) : cairo_close_path(cr)
            cairo_set_source_rgb(cr, 0.86, 0.87, 0.90)
            cairo_fill(cr)
            cairo_set_source_rgb(cr, 0.84, 0.85, 0.88)
            For i As Integer = 0 To 3
                CairoRoundedRect(cr, 21, 21 + i * 6, If(i = 3, 14, 22), 2, 1)
                cairo_fill(cr)
            Next
            cairo_restore(cr)
        End Sub

        Private Sub PaintDisk(cr As IntPtr)
            CairoRoundedRect(cr, 8, 14, 48, 30, 7)
            Dim body = cairo_pattern_create_linear(0, 14, 0, 44)
            cairo_pattern_add_color_stop_rgb(body, 0, 0.97, 0.97, 0.98)
            cairo_pattern_add_color_stop_rgb(body, 1, 0.82, 0.83, 0.87)
            cairo_set_source(cr, body)
            cairo_fill_preserve(cr)
            cairo_pattern_destroy(body)
            cairo_set_source_rgb(cr, 0.66, 0.67, 0.72)
            cairo_set_line_width(cr, 1)
            cairo_stroke(cr)
            cairo_set_source_rgb(cr, 0.60, 0.62, 0.68)
            CairoRoundedRect(cr, 14, 34, 26, 3, 1.5)
            cairo_fill(cr)
            cairo_set_source_rgb(cr, 0.22, 0.72, 0.36)
            cairo_arc(cr, 48, 35.5, 2.2, 0, 2 * Math.PI)
            cairo_fill(cr)
        End Sub

        Private Sub PaintPackage(cr As IntPtr)
            cairo_set_source_rgb(cr, 0.80, 0.60, 0.36)
            cairo_move_to(cr, 12, 20) : cairo_line_to(cr, 32, 12) : cairo_line_to(cr, 52, 20) : cairo_line_to(cr, 32, 28) : cairo_close_path(cr)
            cairo_fill(cr)
            cairo_set_source_rgb(cr, 0.70, 0.50, 0.28)
            cairo_move_to(cr, 12, 20) : cairo_line_to(cr, 32, 28) : cairo_line_to(cr, 32, 48) : cairo_line_to(cr, 12, 40) : cairo_close_path(cr)
            cairo_fill(cr)
            cairo_set_source_rgb(cr, 0.62, 0.43, 0.23)
            cairo_move_to(cr, 52, 20) : cairo_line_to(cr, 32, 28) : cairo_line_to(cr, 32, 48) : cairo_line_to(cr, 52, 40) : cairo_close_path(cr)
            cairo_fill(cr)
        End Sub

        Private Sub PaintWindowsApp(cr As IntPtr)
            CairoRoundedRect(cr, 10, 6, 44, 40, 8)
            Dim bg = cairo_pattern_create_linear(0, 6, 0, 46)
            cairo_pattern_add_color_stop_rgb(bg, 0, 0.20, 0.58, 0.96)
            cairo_pattern_add_color_stop_rgb(bg, 1, 0.10, 0.38, 0.82)
            cairo_set_source(cr, bg)
            cairo_fill(cr)
            cairo_pattern_destroy(bg)
            cairo_set_source_rgba(cr, 1, 1, 1, 0.92)
            CairoRoundedRect(cr, 19, 15, 11, 10, 2) : cairo_fill(cr)
            CairoRoundedRect(cr, 34, 15, 11, 10, 2) : cairo_fill(cr)
            CairoRoundedRect(cr, 19, 28, 11, 10, 2) : cairo_fill(cr)
            CairoRoundedRect(cr, 34, 28, 11, 10, 2) : cairo_fill(cr)
        End Sub

        Private Sub PaintLinkBadge(cr As IntPtr, broken As Boolean)
            cairo_save(cr)
            ' Small bottom-left circular badge (macOS alias / broken-link style)
            cairo_arc(cr, 17, 41, 7.5, 0, 2 * Math.PI)
            If broken Then
                cairo_set_source_rgb(cr, 0.88, 0.24, 0.22)
                cairo_fill(cr)
                cairo_set_source_rgb(cr, 1, 1, 1)
                cairo_set_line_width(cr, 1.8)
                cairo_set_line_cap(cr, CAIRO_LINE_CAP_ROUND)
                cairo_move_to(cr, 14, 38) : cairo_line_to(cr, 20, 44)
                cairo_move_to(cr, 20, 38) : cairo_line_to(cr, 14, 44)
                cairo_stroke(cr)
            Else
                cairo_set_source_rgba(cr, 1, 1, 1, 0.95)
                cairo_fill_preserve(cr)
                cairo_set_source_rgba(cr, 0.55, 0.57, 0.62, 0.9)
                cairo_set_line_width(cr, 1.0)
                cairo_stroke(cr)
                cairo_set_source_rgb(cr, 0.20, 0.22, 0.26)
                cairo_set_line_width(cr, 1.6)
                cairo_set_line_cap(cr, CAIRO_LINE_CAP_ROUND)
                cairo_set_line_join(cr, CAIRO_LINE_JOIN_ROUND)
                cairo_move_to(cr, 14, 44) : cairo_line_to(cr, 20, 38)
                cairo_move_to(cr, 16, 38) : cairo_line_to(cr, 20, 38) : cairo_line_to(cr, 20, 42)
                cairo_stroke(cr)
            End If
            cairo_restore(cr)
        End Sub

        Private Function DrawItemIcon(kind As Integer, badge As Integer, cr As IntPtr) As Boolean
            Select Case kind
                Case ITEM_FOLDER : PaintFolder(cr, 1.0)
                Case ITEM_DISK : PaintDisk(cr)
                Case ITEM_PACKAGE : PaintPackage(cr)
                Case ITEM_WINDOWS_EXE : PaintWindowsApp(cr)
                Case Else : PaintDocument(cr, 1.0)
            End Select
            If badge = 1 Then
                PaintLinkBadge(cr, False)
            ElseIf badge = 2 Then
                PaintLinkBadge(cr, True)
            End If
            Return False
        End Function

        Private Function IsAppBundle(fullPath As String) As Boolean
            If Not fullPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase) Then Return False
            SyncLock _nativeLock
                Return NativeBridge.olympium_mac_is_bundle_dir(fullPath) <> 0
            End SyncLock
        End Function

        Private Function AppBundleIconPng(fullPath As String) As String
            Dim iconBuf As New StringBuilder(1024)
            Dim rc As Integer
            SyncLock _nativeLock
                rc = NativeBridge.olympium_mac_bundle_icon_path(fullPath, iconBuf, New UIntPtr(1024UI))
            End SyncLock
            If rc <> 0 Then Return Nothing
            Dim srcIcon = iconBuf.ToString()
            If Not File.Exists(srcIcon) Then Return Nothing
            Dim fi As New FileInfo(srcIcon)
            Dim key = $"{srcIcon}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}"
            Dim sum = BytesDigestSha256(key).Substring(0, 24)
            Dim cacheDir = Path.Combine(EnvOr("XDG_CACHE_HOME", Path.Combine(EnvOr("HOME", "/tmp"), ".cache")), "olympium-desk", "icons")
            Directory.CreateDirectory(cacheDir)
            Dim outPng = Path.Combine(cacheDir, sum & ".png")
            If File.Exists(outPng) Then Return outPng
            Dim renderRc As Integer
            SyncLock _nativeLock
                renderRc = NativeBridge.olympium_mac_icon_render(srcIcon, outPng)
            End SyncLock
            Return If(renderRc = 0 AndAlso File.Exists(outPng), outPng, Nothing)
        End Function

        Private Sub OpenEntry(name As String)
            Dim cur = If(_controller IsNot Nothing, _controller.Current, "")
            Dim act = FilesCore.ResolveOpenAction(cur, name, AddressOf IsAppBundle, AddressOf IsExecutable, AddressOf IsRealPe)
            Select Case act.Kind
                Case OpenActionKind.OpenDirectory
                    _controller.Navigate(act.TargetPath)
                Case OpenActionKind.Notice
                    ShowNotice(act.Message)
                Case OpenActionKind.StatusOnly
                    gtk_label_set_text(_statusLabel, act.Message)
                Case OpenActionKind.LaunchCommand
                    If act.Argv IsNot Nothing AndAlso act.Argv.Length > 0 Then SpawnDetached(act.Argv)
                    gtk_label_set_text(_statusLabel, act.Message)
            End Select
        End Sub

        Private Sub OnTileClicked(widget As IntPtr, userData As IntPtr)
            Dim name As String = Nothing
            If _tileNames.TryGetValue(widget, name) Then OpenEntry(name)
        End Sub

        Private Function OnTileDraw(widget As IntPtr, cr As IntPtr, userData As IntPtr) As Boolean
            Dim kind As Integer = FilesCore.ITEM_DOCUMENT
            Dim badge As Integer = 0
            _tileKinds.TryGetValue(widget, kind)
            _tileBadges.TryGetValue(widget, badge)
            Return DrawItemIcon(kind, badge, cr)
        End Function

        Private Sub AddIconTile(entry As FileEntry)
            Dim btn = gtk_button_new()
            gtk_button_set_relief(btn, GTK_RELIEF_NONE)
            AddCssClass(btn, "item")
            gtk_widget_set_size_request(btn, 112, 96)
            Dim box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 4)
            Dim art As IntPtr = IntPtr.Zero
            Dim shown = entry.Name
            If entry.IsAppBundle Then
                If Not String.IsNullOrEmpty(entry.BundleIconPng) Then
                    Dim pb = gdk_pixbuf_new_from_file_at_scale(entry.BundleIconPng, 52, 52, True, IntPtr.Zero)
                    If pb <> IntPtr.Zero Then
                        art = gtk_image_new_from_pixbuf(pb)
                        g_object_unref(pb)
                    End If
                End If
                If shown.Length > 4 Then shown = shown.Substring(0, shown.Length - 4)
            End If
            If art = IntPtr.Zero Then
                art = gtk_drawing_area_new()
                _tileKinds(art) = entry.IconKind
                If entry.IsBrokenLink Then
                    _tileBadges(art) = 2
                ElseIf entry.IsSymlink Then
                    _tileBadges(art) = 1
                End If
                g_signal_connect_data(art, "draw", _tileDrawPtr, IntPtr.Zero, IntPtr.Zero, 0)
            End If
            gtk_widget_set_size_request(art, 64, 52)
            gtk_widget_set_halign(art, GTK_ALIGN_CENTER)
            Dim lbl = gtk_label_new(shown)
            gtk_label_set_ellipsize(lbl, PANGO_ELLIPSIZE_MIDDLE)
            gtk_label_set_max_width_chars(lbl, 13)
            gtk_box_pack_start(box, art, False, False, 0)
            gtk_box_pack_start(box, lbl, False, False, 0)
            gtk_container_add(btn, box)
            _tileNames(btn) = entry.Name
            g_signal_connect_data(btn, "clicked", _tileClickedPtr, IntPtr.Zero, IntPtr.Zero, 0)
            SetAccessible(btn, $"{entry.Name}, {entry.KindLabel}", If(entry.IsSymlink AndAlso Not String.IsNullOrEmpty(entry.LinkTarget), $"{entry.Name} -> {entry.LinkTarget}", entry.Name))
            gtk_container_add(_iconFlow, btn)
            Dim child = gtk_widget_get_parent(btn)
            If child <> IntPtr.Zero Then gtk_widget_set_can_focus(child, False)
            gtk_widget_show_all(btn)
        End Sub

        Private Sub UpdateNavState()
            Dim h = _controller.History
            gtk_widget_set_sensitive(_backButton, h.CanGoBack)
            gtk_widget_set_sensitive(_forwardButton, h.CanGoForward)
            gtk_widget_set_sensitive(_upButton, _controller.CanGoUp)
            SetAccessible(_backButton, "Back", If(h.CanGoBack, $"Back to {FilesCore.DisplayName(h.BackTarget)} (Alt+Left)", "Back (Alt+Left)"))
            SetAccessible(_forwardButton, "Forward", If(h.CanGoForward, $"Forward to {FilesCore.DisplayName(h.ForwardTarget)} (Alt+Right)", "Forward (Alt+Right)"))
            Dim parentPath = FilesCore.ParentOf(_controller.Current)
            SetAccessible(_upButton, "Enclosing Folder", If(parentPath IsNot Nothing, $"Up to {FilesCore.DisplayName(parentPath)} (Alt+Up)", "Enclosing Folder (Alt+Up)"))

            Dim cur = _controller.Current
            Dim title = FilesCore.DisplayName(cur)
            gtk_label_set_text(_titleLabel, title)
            gtk_window_set_title(_window, If(String.IsNullOrEmpty(cur), "Files", $"{title} — Files"))
            SetAccessible(_titleButton, $"Current folder: {cur}", $"{cur} (Click or press Ctrl+L to edit path)")
            If Not _editingPath Then
                gtk_entry_set_text(_pathEntry, If(cur, ""))
            End If
            For Each pair In _placeButtons
                If pair.Item2 = cur Then
                    AddCssClass(pair.Item1, "active")
                Else
                    RemoveCssClass(pair.Item1, "active")
                End If
            Next
            UpdateSortIndicators()
        End Sub

        Private Sub UpdateSortIndicators()
            If _colName = IntPtr.Zero Then Return
            Dim order = If(_controller.SortDescending, 1, 0) ' GTK_SORT_DESCENDING=1, GTK_SORT_ASCENDING=0
            gtk_tree_view_column_set_sort_indicator(_colName, _controller.SortField = SortField.Name)
            gtk_tree_view_column_set_sort_indicator(_colKind, _controller.SortField = SortField.Kind)
            gtk_tree_view_column_set_sort_indicator(_colSize, _controller.SortField = SortField.Size)
            If _controller.SortField = SortField.Name Then gtk_tree_view_column_set_sort_order(_colName, order)
            If _controller.SortField = SortField.Kind Then gtk_tree_view_column_set_sort_order(_colKind, order)
            If _controller.SortField = SortField.Size Then gtk_tree_view_column_set_sort_order(_colSize, order)
        End Sub

        Private Sub UpdateViewButtons()
            If _btnGrid = IntPtr.Zero OrElse _btnList = IntPtr.Zero Then Return
            If _iconMode Then
                AddCssClass(_btnGrid, "active")
                RemoveCssClass(_btnList, "active")
            Else
                RemoveCssClass(_btnGrid, "active")
                AddCssClass(_btnList, "active")
            End If
        End Sub

        Private Sub SetViewMode(isIcon As Boolean)
            If _iconMode = isIcon Then Return
            _iconMode = isIcon
            UpdateViewButtons()
            Dim hasPlaceholder = gtk_widget_get_visible(_placeholderBox)
            UpdateContentVisibility(hasPlaceholder)
            If Not hasPlaceholder Then EnsureActiveViewPopulated()
            UpdateStatusText()
        End Sub

        Private Sub ShowNotice(message As String)
            gtk_label_set_text(_noticeLabel, message)
            gtk_widget_set_visible(_noticeBar, True)
        End Sub

        Private Sub HideNotice()
            gtk_widget_set_visible(_noticeBar, False)
        End Sub

        Private Sub BeginPathEdit(Optional selectAll As Boolean = True)
            _editingPath = True
            _pathSubmitted = False
            gtk_entry_set_text(_pathEntry, If(_controller.Current, ""))
            gtk_stack_set_visible_child_name(_titleStack, "edit")
            gtk_widget_grab_focus(_pathEntry)
            If selectAll Then gtk_editable_select_region(_pathEntry, 0, -1)
        End Sub

        Private Sub CancelPathEdit(Optional focusContent As Boolean = True)
            If Not _editingPath Then Return
            _editingPath = False
            _pathSubmitted = False
            gtk_entry_set_text(_pathEntry, If(_controller.Current, ""))
            gtk_stack_set_visible_child_name(_titleStack, "label")
            If focusContent Then FocusActiveContent()
        End Sub

        Private Sub FocusActiveContent()
            If gtk_widget_get_visible(_placeholderBox) Then
                If gtk_widget_get_visible(_clearFilterButton) Then
                    gtk_widget_grab_focus(_clearFilterButton)
                End If
                Return
            End If
            If _iconMode Then
                gtk_widget_child_focus(_iconScroll, GTK_DIR_TAB_FORWARD)
            Else
                gtk_widget_grab_focus(_list)
            End If
        End Sub

        Private Sub SyncSearchEntry(text As String)
            Dim currentText = PtrToUtf8(gtk_entry_get_text(_search))
            If currentText = text Then Return
            _suppressSearchChanged = True
            Try
                gtk_entry_set_text(_search, text)
            Finally
                _suppressSearchChanged = False
            End Try
        End Sub

        Private Sub UpdateContentVisibility(hasPlaceholder As Boolean)
            gtk_widget_set_visible(_placeholderBox, hasPlaceholder)
            gtk_widget_set_visible(_iconScroll, Not hasPlaceholder AndAlso _iconMode)
            gtk_widget_set_visible(_listScroll, Not hasPlaceholder AndAlso Not _iconMode)
        End Sub

        Private Function ActiveTargetCount() As Integer
            Return If(_iconMode, Math.Min(_visible.Count, FilesCore.IconTileLimit), _visible.Count)
        End Function

        Private Function ActiveFilledCount() As Integer
            If _iconMode Then Return If(_iconFilledGen = _displayGen, _iconFillIndex, 0)
            Return If(_listFilledGen = _displayGen, _listFillIndex, 0)
        End Function

        Private Sub UpdateStatusText()
            Dim listing = _controller.Listing
            If listing Is Nothing Then Return
            If listing.Status <> ListingStatus.Ok Then
                gtk_label_set_text(_statusLabel, FilesCore.FailureMessage(listing.Status, listing.Path, listing.Detail))
                Return
            End If
            Dim summary = FilesCore.SummaryText(listing, _visible.Count, _controller.Filter, _iconMode)
            Dim done = ActiveFilledCount()
            Dim target = ActiveTargetCount()
            If target > 0 AndAlso done < target Then
                gtk_label_set_text(_statusLabel, $"{summary} · loading {done}/{target}...")
            Else
                gtk_label_set_text(_statusLabel, summary)
            End If
        End Sub

        Private Sub HandleLoading(targetPath As String)
            gtk_label_set_text(_statusLabel, $"Opening {targetPath}...")
        End Sub

        Private Sub ClearIcons()
            _tileNames.Clear()
            _tileKinds.Clear()
            _tileBadges.Clear()
            ClearContainer(_iconFlow)
            _iconFillIndex = 0
        End Sub

        Private Sub ResetScrollPosition()
            Dim iAdj = gtk_scrolled_window_get_vadjustment(_iconScroll)
            If iAdj <> IntPtr.Zero Then gtk_adjustment_set_value(iAdj, 0.0)
            Dim lAdj = gtk_scrolled_window_get_vadjustment(_listScroll)
            If lAdj <> IntPtr.Zero Then gtk_adjustment_set_value(lAdj, 0.0)
        End Sub

        Private Sub ClearList()
            gtk_tree_view_set_model(_list, IntPtr.Zero)
            gtk_list_store_clear(_store)
            gtk_tree_view_set_model(_list, _store)
            _listFillIndex = 0
        End Sub

        Private Sub EnsureActiveViewPopulated()
            If _iconMode Then
                If _iconFilledGen <> _displayGen Then
                    ClearIcons()
                    _iconFilledGen = _displayGen
                End If
            Else
                If _listFilledGen <> _displayGen Then
                    ClearList()
                    _listFilledGen = _displayGen
                End If
            End If
            FillBatchSlice()
            If ActiveFilledCount() < ActiveTargetCount() Then
                g_idle_add(_fillPtr, New IntPtr(_displayGen))
            End If
        End Sub

        Private Sub HandleDisplay(state As DisplayState)
            _displayGen = state.Generation
            _visible = state.Visible

            If state.FromNavigation Then
                HideNotice()
                If _editingPath Then
                    _editingPath = False
                    _pathSubmitted = False
                    gtk_stack_set_visible_child_name(_titleStack, "label")
                End If
            End If
            If state.PathChanged Then ResetScrollPosition()

            SyncSearchEntry(state.Filter)
            UpdateNavState()

            If Not String.IsNullOrEmpty(state.Placeholder) Then
                ClearIcons()
                ClearList()
                _iconFilledGen = _displayGen
                _listFilledGen = _displayGen
                gtk_label_set_text(_placeholderLabel, state.Placeholder)
                gtk_widget_set_visible(_clearFilterButton, state.CanClearFilter)
                UpdateContentVisibility(True)
                UpdateStatusText()
                Return
            End If

            UpdateContentVisibility(False)
            EnsureActiveViewPopulated()
        End Sub

        Private Function FillBatchIdle(data As IntPtr) As Boolean
            Dim gen = data.ToInt32()
            If gen <> _displayGen OrElse Not _controller.IsCurrentView(gen) Then Return False
            FillBatchSlice()
            Return ActiveFilledCount() < ActiveTargetCount()
        End Function

        Private Sub FillBatchSlice()
            ' Budget ~12 ms per idle turn so large folders stay responsive to
            ' clicks, typing, scrolling, and cancelling. Only fills the active view.
            Dim sw = Stopwatch.StartNew()
            Dim added = 0
            If _iconMode Then
                Dim limit = Math.Min(_visible.Count, FilesCore.IconTileLimit)
                While _iconFillIndex < limit
                    AddIconTile(_visible(_iconFillIndex))
                    _iconFillIndex += 1
                    added += 1
                    If (added And 15) = 0 AndAlso sw.ElapsedMilliseconds >= 12 Then Exit While
                End While
            Else
                While _listFillIndex < _visible.Count
                    Dim entry = _visible(_listFillIndex)
                    Dim iter As GtkTreeIter
                    gtk_list_store_append(_store, iter)
                    gtk_list_store_set(_store, iter, 0, entry.Name, 1, entry.KindLabel, 2, entry.SizeText, -1)
                    _listFillIndex += 1
                    added += 1
                    If (added And 63) = 0 AndAlso sw.ElapsedMilliseconds >= 12 Then Exit While
                End While
            End If
            UpdateStatusText()
        End Sub

        Private Sub HandleNavigationFailed(failure As NavigationFailure)
            UpdateNavState()
            Dim msg = failure.Message
            If failure.DroppedFromHistory Then msg &= " Removed from history."
            If Not String.IsNullOrEmpty(failure.FallbackPath) Then msg &= $" Showing {failure.FallbackPath} instead."
            ShowNotice(msg)
            If failure.Source = NavigationSource.PathEntry AndAlso _editingPath Then
                ' Let the user fix their typo or press Esc to cancel.
                _pathSubmitted = False
                gtk_widget_grab_focus(_pathEntry)
                gtk_editable_select_region(_pathEntry, 0, -1)
            End If
            UpdateStatusText()
        End Sub

        Private Function HandleWindowKeyPress(widget As IntPtr, evt As IntPtr, userData As IntPtr) As Boolean
            Dim keyval As UInteger = 0UI
            Dim state As UInteger = 0UI
            If Not gdk_event_get_keyval(evt, keyval) Then Return False
            gdk_event_get_state(evt, state)

            Dim mods = state And (GDK_CONTROL_MASK Or GDK_MOD1_MASK Or GDK_SHIFT_MASK Or GDK_SUPER_MASK Or GDK_HYPER_MASK Or GDK_META_MASK)
            Dim ctrlOnly = (mods = GDK_CONTROL_MASK)
            Dim altOnly = (mods = GDK_MOD1_MASK)
            Dim noMods = (mods = 0UI)

            If ctrlOnly AndAlso (keyval = KEY_LowerL OrElse keyval = KEY_UpperL) Then
                BeginPathEdit(True)
                Return True
            End If
            If ctrlOnly AndAlso (keyval = KEY_LowerF OrElse keyval = KEY_UpperF) Then
                gtk_widget_grab_focus(_search)
                gtk_editable_select_region(_search, 0, -1)
                Return True
            End If
            If ctrlOnly AndAlso keyval = KEY_Digit1 Then
                SetViewMode(True)
                Return True
            End If
            If ctrlOnly AndAlso keyval = KEY_Digit2 Then
                SetViewMode(False)
                Return True
            End If
            If ctrlOnly AndAlso (keyval = KEY_LowerH OrElse keyval = KEY_UpperH OrElse keyval = KEY_Period) Then
                _controller.ToggleShowHidden()
                Return True
            End If
            If (ctrlOnly AndAlso (keyval = KEY_LowerR OrElse keyval = KEY_UpperR)) OrElse (noMods AndAlso keyval = KEY_F5) Then
                _controller.Reload()
                Return True
            End If
            If altOnly AndAlso keyval = KEY_Left Then
                _controller.GoBack()
                Return True
            End If
            If altOnly AndAlso keyval = KEY_Right Then
                _controller.GoForward()
                Return True
            End If
            If altOnly AndAlso keyval = KEY_Up Then
                _controller.GoUp()
                Return True
            End If
            If altOnly AndAlso keyval = KEY_Home Then
                _controller.Navigate(_controller.Home)
                Return True
            End If
            If noMods AndAlso keyval = KEY_Tab AndAlso _editingPath AndAlso gtk_widget_has_focus(_pathEntry) Then
                Dim typed = PtrToUtf8(gtk_entry_get_text(_pathEntry))
                Dim comp = FilesCore.CompleteDirectoryPath(typed, _controller.Current, _controller.Home, _controller.Reader.ShowHidden)
                If comp.MatchCount > 0 Then
                    gtk_entry_set_text(_pathEntry, comp.Completed)
                    gtk_editable_set_position(_pathEntry, -1)
                    If Not String.IsNullOrEmpty(comp.Hint) Then gtk_label_set_text(_statusLabel, comp.Hint)
                End If
                Return True
            End If
            If noMods AndAlso keyval = KEY_Escape Then
                If _editingPath Then
                    CancelPathEdit(True)
                    Return True
                End If
                If gtk_widget_get_visible(_noticeBar) Then
                    HideNotice()
                    Return True
                End If
                If Not String.IsNullOrEmpty(_controller.Filter) Then
                    _filterDebounceGen += 1
                    SyncSearchEntry("")
                    _controller.SetFilter("")
                    FocusActiveContent()
                    Return True
                End If
                If gtk_widget_has_focus(_search) Then
                    FocusActiveContent()
                    Return True
                End If
            End If
            Return False
        End Function

        Private Function MakePlaceButton(label As String, path As String) As IntPtr
            Dim btn = gtk_button_new_with_label(label)
            gtk_button_set_relief(btn, GTK_RELIEF_NONE)
            AddCssClass(btn, "place")
            SetAccessible(btn, label, path)
            Dim target = FilesCore.NormalizeDir(path)
            _placeButtons.Add(Tuple.Create(btn, target))
            SignalConnect(btn, "clicked", Sub(w, d) _controller.Navigate(target))
            Return btn
        End Function

        Private Function MakeSectionLabel(text As String) As IntPtr
            Dim lbl = gtk_label_new(text)
            AddCssClass(lbl, "section")
            gtk_widget_set_halign(lbl, GTK_ALIGN_START)
            gtk_widget_set_margin_start(lbl, 10)
            gtk_widget_set_margin_top(lbl, 10)
            gtk_widget_set_margin_bottom(lbl, 2)
            Return lbl
        End Function

        Public Function Run(args As String()) As Integer
            Dim argc = 0
            Dim argv = IntPtr.Zero
            gtk_init(argc, argv)
            g_set_prgname("dev-files")
            g_object_set(gtk_settings_get_default(), "gtk-font-name", "Ubuntu 12", IntPtr.Zero)
            LoadCss(
                "window { background: #ffffff; }" &
                "label { color: #1d1d1f; }" &
                ".sidebar { background: #ecedf0; border-right: 1px solid #d9d9de; }" &
                ".section { color: #8a8a8f; font-weight: bold; font-size: 11px; }" &
                "button.place { padding: 4px 8px; margin: 0 6px; border-radius: 7px; border: none; background: none; box-shadow: none; }" &
                "button.place:hover { background: rgba(0,0,0,0.07); }" &
                "button.place.active { background: rgba(41,120,245,0.16); color: #1558c0; font-weight: bold; }" &
                "button.place:focus { box-shadow: inset 0 0 0 2px #2978f5; }" &
                ".toolbar { background: #f6f6f8; border-bottom: 1px solid #dedee2; }" &
                ".title { font-weight: bold; font-size: 14px; }" &
                "button.title-btn { padding: 3px 8px; border-radius: 7px; border: 1px solid transparent; background: none; box-shadow: none; }" &
                "button.title-btn:hover { background: rgba(0,0,0,0.06); border-color: #d9d9de; }" &
                "button.title-btn:focus { box-shadow: inset 0 0 0 2px #2978f5; }" &
                "button.tool { padding: 5px 7px; border-radius: 7px; border: none; background: none; box-shadow: none; }" &
                "button.tool:hover { background: rgba(0,0,0,0.08); }" &
                "button.tool.active { background: rgba(41,120,245,0.16); color: #1558c0; font-weight: bold; }" &
                "button.tool:focus { box-shadow: inset 0 0 0 2px #2978f5; }" &
                "button.tool:disabled { opacity: 0.35; }" &
                "button.item { padding: 6px 2px; border-radius: 9px; border: none; background: none; box-shadow: none; }" &
                "button.item:hover { background: rgba(41,120,245,0.14); }" &
                "button.item:focus { background: rgba(41,120,245,0.18); box-shadow: inset 0 0 0 2px #2978f5; }" &
                "button.item label { font-size: 12px; }" &
                "entry { border-radius: 8px; border: 1px solid #d2d2d7; background: #ffffff; color: #1d1d1f; padding: 2px 6px; min-height: 24px; }" &
                "entry:focus { border-color: #2978f5; box-shadow: 0 0 0 1px #2978f5; }" &
                ".notice { background: #fff4e5; border-bottom: 1px solid #f0cfa0; padding: 5px 10px; }" &
                ".notice label { color: #6b3d00; font-size: 12px; }" &
                ".placeholder { padding: 28px; }" &
                ".placeholder label { color: #6e6e73; font-size: 13px; }" &
                ".status { color: #6e6e73; font-size: 11px; background: #f6f6f8; border-top: 1px solid #dedee2; padding: 3px; }" &
                "treeview { background: #ffffff; color: #1d1d1f; }" &
                "treeview:selected { background: #2978f5; color: #ffffff; }")

            _tileClickedPtr = PinDelegate(New SimpleCallback(AddressOf OnTileClicked))
            _tileDrawPtr = PinDelegate(New DrawCallback(AddressOf OnTileDraw))
            _fillPtr = PinDelegate(New TimeoutCallback(AddressOf FillBatchIdle))

            Dim home = FilesCore.NormalizeDir(EnvOr("HOME", "/"))
            Dim reader As New DirectoryReader With {
                .ShowHidden = Not String.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLYMPIUM_SHOW_HIDDEN")),
                .BundleProbe = AddressOf IsAppBundle,
                .BundleIconProbe = AddressOf AppBundleIconPng,
                .ExecutableProbe = AddressOf IsExecutable}
            _controller = New FilesBrowserController(reader, AddressOf MainLoop.Post) With {
                .Home = home,
                .OnLoading = AddressOf HandleLoading,
                .OnDisplay = AddressOf HandleDisplay,
                .OnNavigationFailed = AddressOf HandleNavigationFailed}

            _window = gtk_window_new(GTK_WINDOW_TOPLEVEL)
            gtk_window_set_decorated(_window, False)
            gtk_window_set_default_size(_window, 920, 540)
            gtk_window_set_title(_window, "Files")
            SignalConnect(_window, "destroy", Sub(w, d)
                                                  _controller.CancelPending()
                                                  gtk_main_quit()
                                              End Sub)
            SignalConnectEvent(_window, "key-press-event", AddressOf HandleWindowKeyPress)

            Dim root = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 0)
            gtk_container_add(_window, root)

            Dim side = gtk_box_new(GTK_ORIENTATION_VERTICAL, 1)
            AddCssClass(side, "sidebar")
            gtk_widget_set_size_request(side, 190, -1)
            gtk_box_pack_start(root, side, False, False, 0)
            gtk_box_pack_start(side, MakeSectionLabel("Favorites"), False, False, 0)
            gtk_box_pack_start(side, MakePlaceButton("Home", home), False, False, 0)
            gtk_box_pack_start(side, MakePlaceButton("Documents", "/usr/share/doc"), False, False, 0)
            gtk_box_pack_start(side, MakePlaceButton("Downloads", "/tmp"), False, False, 0)
            gtk_box_pack_start(side, MakePlaceButton("Applications", "/usr/bin"), False, False, 0)
            gtk_box_pack_start(side, MakeSectionLabel("Locations"), False, False, 0)
            gtk_box_pack_start(side, MakePlaceButton("Computer", "/"), False, False, 0)
            gtk_box_pack_start(side, MakePlaceButton("System", "/usr"), False, False, 0)

            Dim mainBox = gtk_box_new(GTK_ORIENTATION_VERTICAL, 0)
            gtk_box_pack_start(root, mainBox, True, True, 0)

            Dim toolbar = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4)
            AddCssClass(toolbar, "toolbar")
            Dim inner = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4)
            gtk_widget_set_margin_start(inner, 10) : gtk_widget_set_margin_end(inner, 10)
            gtk_widget_set_margin_top(inner, 7) : gtk_widget_set_margin_bottom(inner, 7)
            gtk_box_pack_start(toolbar, inner, True, True, 0)

            _backButton = gtk_button_new_with_label("<")
            gtk_button_set_relief(_backButton, GTK_RELIEF_NONE) : AddCssClass(_backButton, "tool")
            SetAccessible(_backButton, "Back", "Back (Alt+Left)")
            SignalConnect(_backButton, "clicked", Sub(w, d) _controller.GoBack())

            _forwardButton = gtk_button_new_with_label(">")
            gtk_button_set_relief(_forwardButton, GTK_RELIEF_NONE) : AddCssClass(_forwardButton, "tool")
            SetAccessible(_forwardButton, "Forward", "Forward (Alt+Right)")
            SignalConnect(_forwardButton, "clicked", Sub(w, d) _controller.GoForward())

            _upButton = gtk_button_new_with_label("^")
            gtk_button_set_relief(_upButton, GTK_RELIEF_NONE) : AddCssClass(_upButton, "tool")
            SetAccessible(_upButton, "Enclosing Folder", "Enclosing Folder (Alt+Up)")
            SignalConnect(_upButton, "clicked", Sub(w, d) _controller.GoUp())

            _titleStack = gtk_stack_new()
            _titleLabel = gtk_label_new("")
            AddCssClass(_titleLabel, "title")
            gtk_label_set_ellipsize(_titleLabel, PANGO_ELLIPSIZE_END)
            gtk_widget_set_halign(_titleLabel, GTK_ALIGN_START)
            _titleButton = gtk_button_new()
            gtk_button_set_relief(_titleButton, GTK_RELIEF_NONE)
            AddCssClass(_titleButton, "title-btn")
            gtk_container_add(_titleButton, _titleLabel)
            SetAccessible(_titleButton, "Current folder path", "Click or press Ctrl+L to edit path")
            SignalConnect(_titleButton, "clicked", Sub(w, d) BeginPathEdit(True))

            _pathEntry = gtk_entry_new()
            gtk_entry_set_placeholder_text(_pathEntry, "Enter folder path...")
            SetAccessible(_pathEntry, "Folder path", "Type a path and press Enter, or Esc to cancel")
            SignalConnect(_pathEntry, "activate", Sub(w, d)
                                                      _pathSubmitted = True
                                                      Dim text = PtrToUtf8(gtk_entry_get_text(_pathEntry))
                                                      _controller.NavigateInput(text)
                                                  End Sub)
            SignalConnectEvent(_pathEntry, "focus-out-event", Function(w, e, d)
                                                                  If _editingPath AndAlso Not _pathSubmitted Then
                                                                      CancelPathEdit(False)
                                                                  End If
                                                                  Return False
                                                              End Function)
            gtk_stack_add_named(_titleStack, _titleButton, "label")
            gtk_stack_add_named(_titleStack, _pathEntry, "edit")
            gtk_stack_set_visible_child_name(_titleStack, "label")

            _search = gtk_search_entry_new()
            gtk_entry_set_placeholder_text(_search, "Filter")
            gtk_widget_set_size_request(_search, 180, -1)
            SetAccessible(_search, "Filter current folder", "Filter items in this folder by name (Ctrl+F)")
            SignalConnect(_search, "search-changed", Sub(w, d)
                                                         If _suppressSearchChanged Then Return
                                                         Dim q = PtrToUtf8(gtk_entry_get_text(_search))
                                                         _filterDebounceGen += 1
                                                         Dim gen = _filterDebounceGen
                                                         If String.IsNullOrEmpty(q) Then
                                                             _controller.SetFilter("")
                                                         Else
                                                             MainLoop.PostDelayed(60UI, Sub()
                                                                                            If gen = _filterDebounceGen Then _controller.SetFilter(q)
                                                                                        End Sub)
                                                         End If
                                                     End Sub)
            SignalConnect(_search, "stop-search", Sub(w, d)
                                                      _filterDebounceGen += 1
                                                      If Not String.IsNullOrEmpty(_controller.Filter) Then
                                                          SyncSearchEntry("")
                                                          _controller.SetFilter("")
                                                      End If
                                                      FocusActiveContent()
                                                  End Sub)

            _btnGrid = gtk_button_new_with_label("Icons")
            gtk_button_set_relief(_btnGrid, GTK_RELIEF_NONE) : AddCssClass(_btnGrid, "tool")
            SetAccessible(_btnGrid, "Icons view", "Show items as icons (Ctrl+1)")
            SignalConnect(_btnGrid, "clicked", Sub(w, d) SetViewMode(True))

            _btnList = gtk_button_new_with_label("List")
            gtk_button_set_relief(_btnList, GTK_RELIEF_NONE) : AddCssClass(_btnList, "tool")
            SetAccessible(_btnList, "List view", "Show items as a list (Ctrl+2)")
            SignalConnect(_btnList, "clicked", Sub(w, d) SetViewMode(False))
            UpdateViewButtons()

            gtk_box_pack_start(inner, _backButton, False, False, 0)
            gtk_box_pack_start(inner, _forwardButton, False, False, 0)
            gtk_box_pack_start(inner, _upButton, False, False, 0)
            gtk_box_pack_start(inner, _titleStack, True, True, 4)
            gtk_box_pack_end(inner, _search, False, False, 0)
            gtk_box_pack_end(inner, _btnList, False, False, 0)
            gtk_box_pack_end(inner, _btnGrid, False, False, 0)
            gtk_box_pack_start(mainBox, toolbar, False, False, 0)

            _noticeBar = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 8)
            AddCssClass(_noticeBar, "notice")
            gtk_widget_set_no_show_all(_noticeBar, True)
            _noticeLabel = gtk_label_new("")
            gtk_widget_set_halign(_noticeLabel, GTK_ALIGN_START)
            gtk_label_set_ellipsize(_noticeLabel, PANGO_ELLIPSIZE_END)
            Dim noticeClose = gtk_button_new_with_label("Dismiss")
            gtk_button_set_relief(noticeClose, GTK_RELIEF_NONE)
            AddCssClass(noticeClose, "tool")
            SetAccessible(noticeClose, "Dismiss message", "Dismiss this message (Esc)")
            SignalConnect(noticeClose, "clicked", Sub(w, d) HideNotice())
            gtk_box_pack_start(_noticeBar, _noticeLabel, True, True, 0)
            gtk_box_pack_end(_noticeBar, noticeClose, False, False, 0)
            gtk_widget_show_all(_noticeLabel)
            gtk_widget_show_all(noticeClose)
            gtk_box_pack_start(mainBox, _noticeBar, False, False, 0)

            Dim strType = g_type_from_name("gchararray")
            _store = gtk_list_store_newv(3, {strType, strType, strType})
            _list = gtk_tree_view_new_with_model(_store)
            SetAccessible(_list, "Folder items list", "Press Enter or double-click to open an item")
            gtk_tree_view_insert_column_with_attributes(_list, -1, "Name", gtk_cell_renderer_text_new(), "text", 0, IntPtr.Zero)
            gtk_tree_view_insert_column_with_attributes(_list, -1, "Kind", gtk_cell_renderer_text_new(), "text", 1, IntPtr.Zero)
            gtk_tree_view_insert_column_with_attributes(_list, -1, "Size", gtk_cell_renderer_text_new(), "text", 2, IntPtr.Zero)
            _colName = gtk_tree_view_get_column(_list, 0)
            _colKind = gtk_tree_view_get_column(_list, 1)
            _colSize = gtk_tree_view_get_column(_list, 2)
            gtk_tree_view_column_set_expand(_colName, True)
            gtk_tree_view_column_set_clickable(_colName, True)
            gtk_tree_view_column_set_clickable(_colKind, True)
            gtk_tree_view_column_set_clickable(_colSize, True)
            SignalConnect(_colName, "clicked", Sub(w, d) _controller.SetSort(SortField.Name))
            SignalConnect(_colKind, "clicked", Sub(w, d) _controller.SetSort(SortField.Kind))
            SignalConnect(_colSize, "clicked", Sub(w, d) _controller.SetSort(SortField.Size))
            UpdateSortIndicators()
            g_signal_connect_data(_list, "row-activated", PinDelegate(New TreeRowActivatedCallback(
                Sub(tv, tpath, col, d)
                    Dim model = gtk_tree_view_get_model(tv)
                    Dim iter As GtkTreeIter
                    If gtk_tree_model_get_iter(model, iter, tpath) Then
                        Dim namePtr As IntPtr = IntPtr.Zero
                        gtk_tree_model_get(model, iter, 0, namePtr, -1)
                        If namePtr <> IntPtr.Zero Then
                            Dim nm = PtrToUtf8(namePtr)
                            g_free(namePtr)
                            OpenEntry(nm)
                        End If
                    End If
                End Sub)), IntPtr.Zero, IntPtr.Zero, 0)

            _listScroll = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero)
            gtk_container_add(_listScroll, _list)

            _iconFlow = gtk_flow_box_new()
            gtk_flow_box_set_selection_mode(_iconFlow, GTK_SELECTION_NONE)
            gtk_flow_box_set_max_children_per_line(_iconFlow, 12UI)
            gtk_flow_box_set_homogeneous(_iconFlow, True)
            gtk_widget_set_valign(_iconFlow, GTK_ALIGN_START)
            gtk_widget_set_margin_start(_iconFlow, 14) : gtk_widget_set_margin_end(_iconFlow, 14) : gtk_widget_set_margin_top(_iconFlow, 12)
            SetAccessible(_iconFlow, "Folder items grid")
            _iconScroll = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero)
            gtk_scrolled_window_set_policy(_iconScroll, GTK_POLICY_NEVER, GTK_POLICY_AUTOMATIC)
            gtk_container_add(_iconScroll, _iconFlow)

            _placeholderBox = gtk_box_new(GTK_ORIENTATION_VERTICAL, 10)
            AddCssClass(_placeholderBox, "placeholder")
            gtk_widget_set_halign(_placeholderBox, GTK_ALIGN_CENTER)
            gtk_widget_set_valign(_placeholderBox, GTK_ALIGN_CENTER)
            gtk_widget_set_no_show_all(_placeholderBox, True)
            _placeholderLabel = gtk_label_new("")
            gtk_label_set_line_wrap(_placeholderLabel, True)
            _clearFilterButton = gtk_button_new_with_label("Clear Filter")
            AddCssClass(_clearFilterButton, "tool")
            SetAccessible(_clearFilterButton, "Clear Filter", "Clear the current folder filter")
            SignalConnect(_clearFilterButton, "clicked", Sub(w, d)
                                                             SyncSearchEntry("")
                                                             _controller.SetFilter("")
                                                             FocusActiveContent()
                                                         End Sub)
            gtk_box_pack_start(_placeholderBox, _placeholderLabel, False, False, 0)
            gtk_box_pack_start(_placeholderBox, _clearFilterButton, False, False, 0)
            gtk_widget_show_all(_placeholderLabel)
            gtk_widget_show_all(_clearFilterButton)

            gtk_box_pack_start(mainBox, _iconScroll, True, True, 0)
            gtk_box_pack_start(mainBox, _listScroll, True, True, 0)
            gtk_box_pack_start(mainBox, _placeholderBox, True, True, 0)

            _statusLabel = gtk_label_new("")
            AddCssClass(_statusLabel, "status")
            SetAccessible(_statusLabel, "Status")
            gtk_box_pack_start(mainBox, _statusLabel, False, False, 0)

            gtk_widget_show_all(_window)
            gtk_widget_hide(_listScroll)
            Dim initialPath = If(args.Length > 0 AndAlso Not String.IsNullOrEmpty(args(0)), args(0), home)
            _controller.NavigateInitial(initialPath)
            gtk_main()
            Return 0
        End Function
    End Module

End Namespace
