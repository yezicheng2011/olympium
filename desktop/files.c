/*
 * Copyright 2026 Development Desktop contributors
 * SPDX-License-Identifier: BSL-1.0 — Licensed under the Boost Software License, Version 1.0. See LICENSE.
 *
 * File browser with a sidebar, a toolbar, and icon and list views.
 * The compositor draws the glass title bar, the left window controls,
 * the shadow, and the rounded corners. This window is the content.
 */
#define _GNU_SOURCE
#include <errno.h>
#include <gtk/gtk.h>
#include <gdk/gdkkeysyms.h>
#include <limits.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include "macbundle.h"
#include "macicon.h"

enum { STACK_MAX = 64, ICON_TILE_LIMIT = 400 };

typedef enum {
	NAV_NEW = 0,
	NAV_BACK = 1,
	NAV_FORWARD = 2,
	NAV_RELOAD = 3
} NavKind;

typedef struct {
	char *name;
	char *full_path;
	char *search_key;
	char *kind_label;
	char *size_text;
	char *link_target;
	int icon_kind;
	int is_dir;
	int is_bundle;
	int is_symlink;
	int is_broken_link;
} FileItem;

typedef struct {
	int gen;
	NavKind kind;
	int from_path_entry;
	char *requested_path;
	char *resolved_path;
	char *link_target;
	int err_no;
	int not_a_dir;
	int hidden_count;
	GPtrArray *entries;
} LoadResult;

typedef struct {
	int gen;
	NavKind kind;
	int from_path_entry;
	int show_hidden;
	char **candidates;
	int n_candidates;
} LoadRequest;

static GtkWidget *window;
static GtkWidget *title_stack;
static GtkWidget *title_button;
static GtkWidget *title_label;
static GtkWidget *path_entry;
static GtkWidget *search_entry;
static GtkWidget *notice_bar;
static GtkWidget *notice_label;
static GtkWidget *placeholder_box;
static GtkWidget *placeholder_label;
static GtkWidget *clear_filter_button;
static GtkWidget *status_label;
static GtkWidget *icon_flow;
static GtkWidget *list_view;
static GtkWidget *list_scroll;
static GtkWidget *icon_scroll;
static GtkWidget *back_button;
static GtkWidget *forward_button;
static GtkWidget *up_button;
static GtkWidget *btn_icons;
static GtkWidget *btn_list;
static GtkListStore *store;
static int icon_mode = 1;
static int show_hidden_mode;
static char home_dir[4096];
static char current[4096];
static char current_link_target[4096];
static char filter_text[256];
static char back_stack[STACK_MAX][4096];
static int back_n;
static char forward_stack[STACK_MAX][4096];
static int forward_n;

static int editing_path;
static int path_submitted;
static int suppress_search_changed;
static int current_unavailable;
static char unavailable_msg[512];

static gint request_gen;
static int display_gen;
static int icon_filled_gen = -1;
static int list_filled_gen = -1;
static int cached_hidden_count;
static GPtrArray *cached_entries;
static GPtrArray *visible_entries;
static guint icon_fill_index;
static guint list_fill_index;
static guint fill_idle_id;
static GMutex native_mutex;

static void file_item_free(gpointer p) {
	FileItem *it = (FileItem *)p;
	if (it == NULL) {
		return;
	}
	g_free(it->name);
	g_free(it->full_path);
	g_free(it->search_key);
	g_free(it->kind_label);
	g_free(it->size_text);
	g_free(it->link_target);
	g_free(it);
}

static void rrect(cairo_t *cr, double x, double y, double w, double h, double r) {
	cairo_new_path(cr);
	cairo_arc(cr, x + r, y + r, r, M_PI, 1.5 * M_PI);
	cairo_arc(cr, x + w - r, y + r, r, 1.5 * M_PI, 2 * M_PI);
	cairo_arc(cr, x + w - r, y + h - r, r, 0, 0.5 * M_PI);
	cairo_arc(cr, x + r, y + h - r, r, 0.5 * M_PI, M_PI);
	cairo_close_path(cr);
}

/* Folder: a tab behind a gradient body. Scale 1.0 is 64 by 52 pixels. */
static void paint_folder(cairo_t *cr, double scale) {
	cairo_save(cr);
	cairo_scale(cr, scale, scale);
	cairo_set_source_rgb(cr, 0.22, 0.56, 0.92);
	rrect(cr, 4, 4, 26, 14, 4);
	cairo_fill(cr);
	rrect(cr, 4, 10, 56, 38, 6);
	cairo_pattern_t *body = cairo_pattern_create_linear(0, 10, 0, 48);
	cairo_pattern_add_color_stop_rgb(body, 0, 0.50, 0.80, 1.00);
	cairo_pattern_add_color_stop_rgb(body, 1, 0.26, 0.62, 0.97);
	cairo_set_source(cr, body);
	cairo_fill(cr);
	cairo_pattern_destroy(body);
	cairo_set_source_rgba(cr, 1, 1, 1, 0.45);
	rrect(cr, 5, 11, 54, 2, 1);
	cairo_fill(cr);
	cairo_restore(cr);
}

/* Document: a white sheet with a folded corner and faint text lines. */
static void paint_document(cairo_t *cr, double scale) {
	cairo_save(cr);
	cairo_scale(cr, scale, scale);
	cairo_move_to(cr, 16, 3);
	cairo_line_to(cr, 38, 3);
	cairo_line_to(cr, 48, 13);
	cairo_line_to(cr, 48, 49);
	cairo_line_to(cr, 16, 49);
	cairo_close_path(cr);
	cairo_set_source_rgb(cr, 1, 1, 1);
	cairo_fill_preserve(cr);
	cairo_set_source_rgb(cr, 0.78, 0.79, 0.82);
	cairo_set_line_width(cr, 1);
	cairo_stroke(cr);
	cairo_move_to(cr, 38, 3);
	cairo_line_to(cr, 38, 13);
	cairo_line_to(cr, 48, 13);
	cairo_close_path(cr);
	cairo_set_source_rgb(cr, 0.86, 0.87, 0.90);
	cairo_fill(cr);
	cairo_set_source_rgb(cr, 0.84, 0.85, 0.88);
	for (int i = 0; i < 4; i++) {
		rrect(cr, 21, 21 + i * 6, i == 3 ? 14 : 22, 2, 1);
		cairo_fill(cr);
	}
	cairo_restore(cr);
}

/* Disk image: a drive, drawn here, for a .dmg. */
static void paint_disk(cairo_t *cr) {
	rrect(cr, 8, 14, 48, 30, 7);
	cairo_pattern_t *body = cairo_pattern_create_linear(0, 14, 0, 44);
	cairo_pattern_add_color_stop_rgb(body, 0, 0.97, 0.97, 0.98);
	cairo_pattern_add_color_stop_rgb(body, 1, 0.82, 0.83, 0.87);
	cairo_set_source(cr, body);
	cairo_fill_preserve(cr);
	cairo_pattern_destroy(body);
	cairo_set_source_rgb(cr, 0.66, 0.67, 0.72);
	cairo_set_line_width(cr, 1);
	cairo_stroke(cr);
	cairo_set_source_rgb(cr, 0.60, 0.62, 0.68);
	rrect(cr, 14, 34, 26, 3, 1.5);
	cairo_fill(cr);
	cairo_set_source_rgb(cr, 0.22, 0.72, 0.36);
	cairo_arc(cr, 48, 35.5, 2.2, 0, 2 * M_PI);
	cairo_fill(cr);
}

/* Package: an open box, for a .pkg. */
static void paint_package(cairo_t *cr) {
	cairo_set_source_rgb(cr, 0.80, 0.60, 0.36);
	cairo_move_to(cr, 12, 20);
	cairo_line_to(cr, 32, 12);
	cairo_line_to(cr, 52, 20);
	cairo_line_to(cr, 32, 28);
	cairo_close_path(cr);
	cairo_fill(cr);
	cairo_set_source_rgb(cr, 0.70, 0.50, 0.28);
	cairo_move_to(cr, 12, 20);
	cairo_line_to(cr, 32, 28);
	cairo_line_to(cr, 32, 48);
	cairo_line_to(cr, 12, 40);
	cairo_close_path(cr);
	cairo_fill(cr);
	cairo_set_source_rgb(cr, 0.62, 0.43, 0.23);
	cairo_move_to(cr, 52, 20);
	cairo_line_to(cr, 32, 28);
	cairo_line_to(cr, 32, 48);
	cairo_line_to(cr, 52, 40);
	cairo_close_path(cr);
	cairo_fill(cr);
	cairo_set_source_rgba(cr, 1, 1, 1, 0.55);
	cairo_move_to(cr, 21, 16.5);
	cairo_line_to(cr, 41, 24.5);
	cairo_line_to(cr, 43, 23.7);
	cairo_line_to(cr, 23, 15.7);
	cairo_close_path(cr);
	cairo_fill(cr);
}

/* What an item in the grid is drawn as. */
enum { ITEM_DOCUMENT = 0, ITEM_FOLDER = 1, ITEM_DISK = 2, ITEM_PACKAGE = 3 };

static void paint_link_badge(cairo_t *cr, int broken) {
	cairo_save(cr);
	cairo_arc(cr, 17, 41, 7.5, 0, 2 * M_PI);
	if (broken) {
		cairo_set_source_rgb(cr, 0.88, 0.24, 0.22);
		cairo_fill(cr);
		cairo_set_source_rgb(cr, 1, 1, 1);
		cairo_set_line_width(cr, 1.8);
		cairo_set_line_cap(cr, CAIRO_LINE_CAP_ROUND);
		cairo_move_to(cr, 14, 38);
		cairo_line_to(cr, 20, 44);
		cairo_move_to(cr, 20, 38);
		cairo_line_to(cr, 14, 44);
		cairo_stroke(cr);
	} else {
		cairo_set_source_rgba(cr, 1, 1, 1, 0.95);
		cairo_fill_preserve(cr);
		cairo_set_source_rgba(cr, 0.55, 0.57, 0.62, 0.9);
		cairo_set_line_width(cr, 1.0);
		cairo_stroke(cr);
		cairo_set_source_rgb(cr, 0.20, 0.22, 0.26);
		cairo_set_line_width(cr, 1.6);
		cairo_set_line_cap(cr, CAIRO_LINE_CAP_ROUND);
		cairo_set_line_join(cr, CAIRO_LINE_JOIN_ROUND);
		cairo_move_to(cr, 14, 44);
		cairo_line_to(cr, 20, 38);
		cairo_move_to(cr, 16, 38);
		cairo_line_to(cr, 20, 38);
		cairo_line_to(cr, 20, 42);
		cairo_stroke(cr);
	}
	cairo_restore(cr);
}

static gboolean draw_item_icon(GtkWidget *widget, cairo_t *cr, gpointer data) {
	(void)widget;
	int packed = GPOINTER_TO_INT(data);
	int kind = packed & 0xFF;
	int badge = (packed >> 8) & 0xFF;
	switch (kind) {
	case ITEM_FOLDER:
		paint_folder(cr, 1.0);
		break;
	case ITEM_DISK:
		paint_disk(cr);
		break;
	case ITEM_PACKAGE:
		paint_package(cr);
		break;
	default:
		paint_document(cr, 1.0);
		break;
	}
	if (badge == 1) {
		paint_link_badge(cr, 0);
	} else if (badge == 2) {
		paint_link_badge(cr, 1);
	}
	return FALSE;
}

/* A Mac application is a folder whose name ends in .app. It is shown as one
 * thing, with its own picture, and opening it does not show its insides. */
static int is_app_bundle(const char *path) {
	size_t len = strlen(path);
	if (len <= 4 || g_ascii_strcasecmp(path + len - 4, ".app") != 0) {
		return 0;
	}
	g_mutex_lock(&native_mutex);
	int r = mac_is_bundle_dir(path);
	g_mutex_unlock(&native_mutex);
	return r;
}

static GdkPixbuf *app_bundle_picture(const char *path) {
	struct mac_bundle b;
	g_mutex_lock(&native_mutex);
	int rc = mac_bundle_read(path, &b);
	g_mutex_unlock(&native_mutex);
	if (rc != 0 || b.icon_path[0] == '\0') {
		return NULL;
	}
	struct stat st;
	if (stat(b.icon_path, &st) != 0) {
		return NULL;
	}
	gchar *key = g_strdup_printf("%s:%lld:%lld", b.icon_path, (long long)st.st_size, (long long)st.st_mtime);
	gchar *sum = g_compute_checksum_for_string(G_CHECKSUM_SHA256, key, -1);
	gchar *dir = g_build_filename(g_get_user_cache_dir(), "olympium-desk", "icons", NULL);
	gchar *file = g_strdup_printf("%s/%.24s.png", dir, sum);
	g_mkdir_with_parents(dir, 0700);
	GdkPixbuf *picture = NULL;
	int ready = g_file_test(file, G_FILE_TEST_EXISTS);
	if (!ready) {
		g_mutex_lock(&native_mutex);
		ready = (mac_icon_render(b.icon_path, file) == 0);
		g_mutex_unlock(&native_mutex);
	}
	if (ready) {
		picture = gdk_pixbuf_new_from_file_at_scale(file, 52, 52, TRUE, NULL);
	}
	g_free(file);
	g_free(dir);
	g_free(sum);
	g_free(key);
	return picture;
}

/* Small sidebar glyphs. kind: 0 house, 1 sheet, 2 arrow, 3 grid, 4 drive. */
static gboolean draw_side_icon(GtkWidget *widget, cairo_t *cr, gpointer data) {
	(void)widget;
	int kind = GPOINTER_TO_INT(data);
	cairo_set_source_rgb(cr, 0.16, 0.47, 0.96);
	cairo_set_line_width(cr, 1.6);
	cairo_set_line_join(cr, CAIRO_LINE_JOIN_ROUND);
	cairo_set_line_cap(cr, CAIRO_LINE_CAP_ROUND);
	if (kind == 0) {
		cairo_move_to(cr, 2, 9);
		cairo_line_to(cr, 9, 3);
		cairo_line_to(cr, 16, 9);
		cairo_move_to(cr, 4, 8);
		cairo_line_to(cr, 4, 15);
		cairo_line_to(cr, 14, 15);
		cairo_line_to(cr, 14, 8);
		cairo_stroke(cr);
	} else if (kind == 1) {
		rrect(cr, 4, 2, 10, 14, 2);
		cairo_stroke(cr);
		cairo_move_to(cr, 7, 7);
		cairo_line_to(cr, 11, 7);
		cairo_move_to(cr, 7, 11);
		cairo_line_to(cr, 11, 11);
		cairo_stroke(cr);
	} else if (kind == 2) {
		cairo_arc(cr, 9, 9, 7, 0, 2 * M_PI);
		cairo_stroke(cr);
		cairo_move_to(cr, 9, 5);
		cairo_line_to(cr, 9, 13);
		cairo_move_to(cr, 6, 10);
		cairo_line_to(cr, 9, 13);
		cairo_line_to(cr, 12, 10);
		cairo_stroke(cr);
	} else if (kind == 3) {
		for (int i = 0; i < 4; i++) {
			rrect(cr, 3 + (i % 2) * 7, 3 + (i / 2) * 7, 5, 5, 1.2);
			cairo_stroke(cr);
		}
	} else {
		rrect(cr, 2, 5, 14, 9, 2);
		cairo_stroke(cr);
		cairo_arc(cr, 13, 11, 0.9, 0, 2 * M_PI);
		cairo_fill(cr);
	}
	return FALSE;
}

/* Toolbar glyphs. kind: 0 back, 1 forward, 2 icon view, 3 list view, 4 up. */
static gboolean draw_tool_icon(GtkWidget *widget, cairo_t *cr, gpointer data) {
	int kind = GPOINTER_TO_INT(data);
	gboolean sensitive = gtk_widget_is_sensitive(widget);
	cairo_set_source_rgba(cr, 0.24, 0.24, 0.27, sensitive ? 1.0 : 0.35);
	cairo_set_line_width(cr, 1.9);
	cairo_set_line_join(cr, CAIRO_LINE_JOIN_ROUND);
	cairo_set_line_cap(cr, CAIRO_LINE_CAP_ROUND);
	if (kind == 0) {
		cairo_move_to(cr, 11, 3);
		cairo_line_to(cr, 5, 9);
		cairo_line_to(cr, 11, 15);
		cairo_stroke(cr);
	} else if (kind == 1) {
		cairo_move_to(cr, 7, 3);
		cairo_line_to(cr, 13, 9);
		cairo_line_to(cr, 7, 15);
		cairo_stroke(cr);
	} else if (kind == 4) {
		cairo_move_to(cr, 3, 11);
		cairo_line_to(cr, 9, 5);
		cairo_line_to(cr, 15, 11);
		cairo_stroke(cr);
	} else if (kind == 2) {
		for (int i = 0; i < 4; i++) {
			rrect(cr, 3 + (i % 2) * 7, 3 + (i / 2) * 7, 5, 5, 1.2);
			cairo_fill(cr);
		}
	} else {
		for (int i = 0; i < 3; i++) {
			cairo_move_to(cr, 3, 4.5 + i * 4.5);
			cairo_line_to(cr, 15, 4.5 + i * 4.5);
		}
		cairo_stroke(cr);
	}
	return FALSE;
}

static void set_accessible(GtkWidget *w, const char *name, const char *tooltip) {
	AtkObject *acc = gtk_widget_get_accessible(w);
	if (acc != NULL) {
		atk_object_set_name(acc, name);
		if (tooltip != NULL) {
			atk_object_set_description(acc, tooltip);
		}
	}
	if (tooltip != NULL) {
		gtk_widget_set_tooltip_text(w, tooltip);
	}
}

static char *normalize_lexical_path(const char *path) {
	if (path == NULL || path[0] != '/') {
		return g_strdup("/");
	}
	gchar **parts = g_strsplit(path, "/", -1);
	GPtrArray *stack = g_ptr_array_new();
	for (int i = 0; parts[i] != NULL; i++) {
		const char *seg = parts[i];
		if (seg[0] == '\0' || strcmp(seg, ".") == 0) {
			continue;
		}
		if (strcmp(seg, "..") == 0) {
			if (stack->len > 0) {
				g_ptr_array_remove_index(stack, stack->len - 1);
			}
			continue;
		}
		g_ptr_array_add(stack, (gpointer)seg);
	}
	GString *out = g_string_new("/");
	for (guint i = 0; i < stack->len; i++) {
		if (i > 0) {
			g_string_append_c(out, '/');
		}
		g_string_append(out, (const char *)g_ptr_array_index(stack, i));
	}
	g_ptr_array_free(stack, TRUE);
	g_strfreev(parts);
	return g_string_free(out, FALSE);
}

static char *parent_of(const char *path) {
	if (path == NULL || strcmp(path, "/") == 0) {
		return NULL;
	}
	const char *slash = strrchr(path, '/');
	if (slash == NULL || slash == path) {
		return g_strdup("/");
	}
	return g_strndup(path, (gsize)(slash - path));
}

static const char *display_name_of(const char *path) {
	if (path == NULL || path[0] == '\0' || strcmp(path, "/") == 0) {
		return "Computer";
	}
	const char *leaf = strrchr(path, '/');
	return (leaf != NULL && leaf[1] != '\0') ? leaf + 1 : "Computer";
}

static char *search_key_for(const char *text) {
	if (text == NULL || text[0] == '\0') {
		return g_strdup("");
	}
	char *norm = g_utf8_normalize(text, -1, G_NORMALIZE_NFC);
	char *folded = g_utf8_casefold(norm != NULL ? norm : text, -1);
	g_free(norm);
	return folded != NULL ? folded : g_strdup(text);
}

static void show_notice(const char *msg) {
	gtk_label_set_text(GTK_LABEL(notice_label), msg);
	gtk_widget_set_visible(notice_bar, TRUE);
}

static void hide_notice(void) {
	gtk_widget_set_visible(notice_bar, FALSE);
}

static void push(char stack[][4096], int *count, const char *path) {
	if (*count == STACK_MAX) {
		memmove(stack[0], stack[1], sizeof(stack[0]) * (STACK_MAX - 1));
		(*count)--;
	}
	snprintf(stack[*count], sizeof stack[*count], "%s", path);
	(*count)++;
}

static void request_navigation(NavKind kind, char **candidates, int n_candidates, int from_path_entry);
static void start_nav_single(NavKind kind, const char *path, int from_path_entry);
static void rebuild_visible_and_render(void);

static void focus_active_content(void) {
	if (gtk_widget_get_visible(placeholder_box)) {
		if (gtk_widget_get_visible(clear_filter_button)) {
			gtk_widget_grab_focus(clear_filter_button);
		}
		return;
	}
	if (icon_mode) {
		gtk_widget_child_focus(icon_scroll, GTK_DIR_TAB_FORWARD);
	} else {
		gtk_widget_grab_focus(list_view);
	}
}

static void begin_path_edit(void) {
	editing_path = 1;
	path_submitted = 0;
	gtk_entry_set_text(GTK_ENTRY(path_entry), current);
	gtk_stack_set_visible_child_name(GTK_STACK(title_stack), "edit");
	gtk_widget_grab_focus(path_entry);
	gtk_editable_select_region(GTK_EDITABLE(path_entry), 0, -1);
}

static void cancel_path_edit(int focus_content) {
	if (!editing_path) {
		return;
	}
	editing_path = 0;
	path_submitted = 0;
	gtk_entry_set_text(GTK_ENTRY(path_entry), current);
	gtk_stack_set_visible_child_name(GTK_STACK(title_stack), "label");
	if (focus_content) {
		focus_active_content();
	}
}

static void sync_search_entry(const char *text) {
	if (strcmp(gtk_entry_get_text(GTK_ENTRY(search_entry)), text) == 0) {
		return;
	}
	suppress_search_changed = 1;
	gtk_entry_set_text(GTK_ENTRY(search_entry), text);
	suppress_search_changed = 0;
}

static void update_nav_state(void) {
	const char *shown = display_name_of(current);
	gtk_label_set_text(GTK_LABEL(title_label), shown);
	char win_title[512];
	snprintf(win_title, sizeof win_title, "%s — Files", shown);
	gtk_window_set_title(GTK_WINDOW(window), win_title);

	gtk_widget_set_sensitive(back_button, back_n > 0);
	gtk_widget_set_sensitive(forward_button, forward_n > 0);
	gtk_widget_set_sensitive(up_button, strcmp(current, "/") != 0);

	char tip[4200];
	snprintf(tip, sizeof tip, "%s (Click or press Ctrl+L to edit path)", current);
	set_accessible(title_button, shown, tip);
	if (!editing_path) {
		gtk_entry_set_text(GTK_ENTRY(path_entry), current);
	}
}

static void update_content_visibility(int has_placeholder) {
	gtk_widget_set_visible(placeholder_box, has_placeholder);
	gtk_widget_set_visible(icon_scroll, !has_placeholder && icon_mode);
	gtk_widget_set_visible(list_scroll, !has_placeholder && !icon_mode);
}

static void update_status_text(void) {
	if (current_unavailable) {
		gtk_label_set_text(GTK_LABEL(status_label), unavailable_msg);
		return;
	}
	guint total = cached_entries != NULL ? cached_entries->len : 0;
	guint vis = visible_entries != NULL ? visible_entries->len : 0;
	GString *sb = g_string_new("");
	if (total == 0) {
		g_string_append(sb, cached_hidden_count > 0 ? "No visible items" : "This folder is empty");
	} else if (filter_text[0] == '\0') {
		g_string_append_printf(sb, "%u %s", total, total == 1 ? "item" : "items");
	} else if (vis == 0) {
		g_string_append_printf(sb, "No items match '%s'", filter_text);
	} else {
		g_string_append_printf(sb, "%u of %u %s match '%s'", vis, total, total == 1 ? "item" : "items", filter_text);
	}
	if (cached_hidden_count > 0) {
		g_string_append_printf(sb, " · %d hidden", cached_hidden_count);
	}
	if (icon_mode && vis > ICON_TILE_LIMIT) {
		g_string_append_printf(sb, " · icon view shows the first %d; use List to see all", ICON_TILE_LIMIT);
	}
	if (current_link_target[0] != '\0') {
		g_string_append_printf(sb, " · link to %s", current_link_target);
	}
	guint target = icon_mode ? (vis < ICON_TILE_LIMIT ? vis : ICON_TILE_LIMIT) : vis;
	guint done = icon_mode ? (icon_filled_gen == display_gen ? icon_fill_index : 0)
	                       : (list_filled_gen == display_gen ? list_fill_index : 0);
	if (target > 0 && done < target) {
		g_string_append_printf(sb, " · loading %u/%u...", done, target);
	}
	gtk_label_set_text(GTK_LABEL(status_label), sb->str);
	g_string_free(sb, TRUE);
}

static void open_entry(const char *name) {
	char next[8192];
	snprintf(next, sizeof next, "%s/%s", strcmp(current, "/") == 0 ? "" : current, name);
	struct stat lst, st;
	if (lstat(next, &lst) != 0) {
		char msg[512];
		snprintf(msg, sizeof msg, "'%s' no longer exists.", name);
		show_notice(msg);
		return;
	}
	if (stat(next, &st) != 0) {
		char msg[512];
		snprintf(msg, sizeof msg, S_ISLNK(lst.st_mode) ? "'%s' is a broken link." : "'%s' cannot be opened.", name);
		show_notice(msg);
		return;
	}
	if (S_ISDIR(st.st_mode) && !is_app_bundle(next)) {
		start_nav_single(NAV_NEW, next, 0);
		return;
	}
	if (!S_ISREG(st.st_mode) && !S_ISDIR(st.st_mode)) {
		return;
	}
	/* Packages and programs open in the install window. Nothing runs here. */
	if (access("/usr/bin/dev-install", X_OK) != 0) {
		gtk_label_set_text(GTK_LABEL(status_label),
			"Install is not on this image. The file was not run.");
		return;
	}
	char *quoted = g_shell_quote(next);
	char *cmd = g_strdup_printf("/usr/bin/dev-install open %s", quoted);
	g_spawn_command_line_async(cmd, NULL);
	gtk_label_set_text(GTK_LABEL(status_label), "Opened the install window. Nothing ran yet.");
	g_free(cmd);
	g_free(quoted);
}

static void on_icon(GtkButton *button, gpointer data) {
	(void)button;
	open_entry((const char *)data);
}

static void free_name(gpointer data, GClosure *closure) {
	(void)closure;
	g_free(data);
}

static void add_icon(const FileItem *item) {
	GtkWidget *button = gtk_button_new();
	gtk_button_set_relief(GTK_BUTTON(button), GTK_RELIEF_NONE);
	gtk_style_context_add_class(gtk_widget_get_style_context(button), "item");
	gtk_widget_set_size_request(button, 112, 96);
	GtkWidget *box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 4);
	GtkWidget *art = NULL;
	char shown[256];
	snprintf(shown, sizeof shown, "%s", item->name);
	if (item->is_bundle) {
		GdkPixbuf *picture = app_bundle_picture(item->full_path);
		if (picture != NULL) {
			art = gtk_image_new_from_pixbuf(picture);
			g_object_unref(picture);
		}
		size_t len = strlen(shown);
		if (len > 4) {
			shown[len - 4] = '\0';
		}
	}
	if (art == NULL) {
		art = gtk_drawing_area_new();
		int badge = item->is_broken_link ? 2 : (item->is_symlink ? 1 : 0);
		int packed = (item->icon_kind & 0xFF) | (badge << 8);
		g_signal_connect(art, "draw", G_CALLBACK(draw_item_icon), GINT_TO_POINTER(packed));
	}
	gtk_widget_set_size_request(art, 64, 52);
	gtk_widget_set_halign(art, GTK_ALIGN_CENTER);
	GtkWidget *label = gtk_label_new(shown);
	gtk_label_set_ellipsize(GTK_LABEL(label), PANGO_ELLIPSIZE_MIDDLE);
	gtk_label_set_max_width_chars(GTK_LABEL(label), 13);
	gtk_box_pack_start(GTK_BOX(box), art, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(box), label, FALSE, FALSE, 0);
	gtk_container_add(GTK_CONTAINER(button), box);
	g_signal_connect_data(button, "clicked", G_CALLBACK(on_icon), g_strdup(item->name), free_name, 0);
	char acc_name[384];
	snprintf(acc_name, sizeof acc_name, "%s, %s", item->name, item->kind_label);
	set_accessible(button, acc_name, item->name);
	gtk_container_add(GTK_CONTAINER(icon_flow), button);
	GtkWidget *parent = gtk_widget_get_parent(button);
	if (parent != NULL) {
		gtk_widget_set_can_focus(parent, FALSE);
	}
	gtk_widget_show_all(button);
}

static void clear_icons(void) {
	GList *children = gtk_container_get_children(GTK_CONTAINER(icon_flow));
	for (GList *item = children; item != NULL; item = item->next) {
		gtk_widget_destroy(GTK_WIDGET(item->data));
	}
	g_list_free(children);
	icon_fill_index = 0;
}

static void clear_list(void) {
	gtk_tree_view_set_model(GTK_TREE_VIEW(list_view), NULL);
	gtk_list_store_clear(store);
	gtk_tree_view_set_model(GTK_TREE_VIEW(list_view), GTK_TREE_MODEL(store));
	list_fill_index = 0;
}

static gboolean fill_batch_idle(gpointer data) {
	int gen = GPOINTER_TO_INT(data);
	if (gen != display_gen || visible_entries == NULL) {
		fill_idle_id = 0;
		return G_SOURCE_REMOVE;
	}
	gint64 start = g_get_monotonic_time();
	guint added = 0;
	if (icon_mode) {
		guint limit = visible_entries->len < ICON_TILE_LIMIT ? visible_entries->len : ICON_TILE_LIMIT;
		while (icon_fill_index < limit) {
			FileItem *it = (FileItem *)g_ptr_array_index(visible_entries, icon_fill_index);
			add_icon(it);
			icon_fill_index++;
			added++;
			if ((added & 15) == 0 && (g_get_monotonic_time() - start) >= 12000) {
				break;
			}
		}
		update_status_text();
		if (icon_fill_index >= limit) {
			fill_idle_id = 0;
			return G_SOURCE_REMOVE;
		}
	} else {
		while (list_fill_index < visible_entries->len) {
			FileItem *it = (FileItem *)g_ptr_array_index(visible_entries, list_fill_index);
			GtkTreeIter iter;
			gtk_list_store_append(store, &iter);
			gtk_list_store_set(store, &iter, 0, it->name, 1, it->kind_label, 2, it->size_text, -1);
			list_fill_index++;
			added++;
			if ((added & 63) == 0 && (g_get_monotonic_time() - start) >= 12000) {
				break;
			}
		}
		update_status_text();
		if (list_fill_index >= visible_entries->len) {
			fill_idle_id = 0;
			return G_SOURCE_REMOVE;
		}
	}
	return G_SOURCE_CONTINUE;
}

static void ensure_active_view_populated(void) {
	if (fill_idle_id != 0) {
		g_source_remove(fill_idle_id);
		fill_idle_id = 0;
	}
	if (icon_mode) {
		if (icon_filled_gen != display_gen) {
			clear_icons();
			icon_filled_gen = display_gen;
		}
	} else {
		if (list_filled_gen != display_gen) {
			clear_list();
			list_filled_gen = display_gen;
		}
	}
	if (fill_batch_idle(GINT_TO_POINTER(display_gen)) == G_SOURCE_CONTINUE) {
		fill_idle_id = g_idle_add(fill_batch_idle, GINT_TO_POINTER(display_gen));
	}
}

static void rebuild_visible_and_render(void) {
	display_gen++;
	if (fill_idle_id != 0) {
		g_source_remove(fill_idle_id);
		fill_idle_id = 0;
	}
	if (visible_entries != NULL) {
		g_ptr_array_free(visible_entries, TRUE);
	}
	visible_entries = g_ptr_array_new();

	if (current_unavailable) {
		clear_icons();
		clear_list();
		icon_filled_gen = display_gen;
		list_filled_gen = display_gen;
		gtk_label_set_text(GTK_LABEL(placeholder_label), unavailable_msg);
		gtk_widget_set_visible(clear_filter_button, FALSE);
		update_content_visibility(1);
		update_status_text();
		return;
	}

	char *fkey = search_key_for(filter_text);
	if (cached_entries != NULL) {
		for (guint i = 0; i < cached_entries->len; i++) {
			FileItem *it = (FileItem *)g_ptr_array_index(cached_entries, i);
			if (fkey[0] == '\0' || strstr(it->search_key, fkey) != NULL) {
				g_ptr_array_add(visible_entries, it);
			}
		}
	}
	g_free(fkey);

	if (visible_entries->len == 0) {
		clear_icons();
		clear_list();
		icon_filled_gen = display_gen;
		list_filled_gen = display_gen;
		char msg[512];
		if (cached_entries == NULL || cached_entries->len == 0) {
			snprintf(msg, sizeof msg, "%s",
				cached_hidden_count > 0 ? "This folder only contains hidden items" : "This folder is empty");
			gtk_widget_set_visible(clear_filter_button, FALSE);
		} else {
			snprintf(msg, sizeof msg, "No items in '%s' match '%s'", display_name_of(current), filter_text);
			gtk_widget_set_visible(clear_filter_button, TRUE);
		}
		gtk_label_set_text(GTK_LABEL(placeholder_label), msg);
		update_content_visibility(1);
		update_status_text();
		return;
	}

	update_content_visibility(0);
	ensure_active_view_populated();
}

static int compare_natural(const char *a, const char *b) {
	const unsigned char *pa = (const unsigned char *)a;
	const unsigned char *pb = (const unsigned char *)b;
	while (*pa != '\0' && *pb != '\0') {
		if (g_ascii_isdigit(*pa) && g_ascii_isdigit(*pb)) {
			const unsigned char *sa = pa, *sb = pb;
			while (*pa == '0') pa++;
			while (*pb == '0') pb++;
			const unsigned char *da = pa, *db = pb;
			while (g_ascii_isdigit(*pa)) pa++;
			while (g_ascii_isdigit(*pb)) pb++;
			ptrdiff_t la = pa - da, lb = pb - db;
			if (la != lb) return la < lb ? -1 : 1;
			for (ptrdiff_t k = 0; k < la; k++) {
				if (da[k] != db[k]) return da[k] < db[k] ? -1 : 1;
			}
			ptrdiff_t ra = pa - sa, rb = pb - sb;
			if (ra != rb) return ra < rb ? -1 : 1;
		} else {
			unsigned char ca = (unsigned char)g_ascii_toupper(*pa);
			unsigned char cb = (unsigned char)g_ascii_toupper(*pb);
			if (ca != cb) return ca < cb ? -1 : 1;
			pa++;
			pb++;
		}
	}
	if (*pa != *pb) return *pa == '\0' ? -1 : 1;
	return strcmp(a, b);
}

static int compare_items(gconstpointer a, gconstpointer b) {
	const FileItem *ia = *(const FileItem *const *)a;
	const FileItem *ib = *(const FileItem *const *)b;
	int fa = ia->is_dir && !ia->is_bundle;
	int fb = ib->is_dir && !ib->is_bundle;
	if (fa != fb) {
		return fa ? -1 : 1;
	}
	return compare_natural(ia->name, ib->name);
}

static void format_failure_msg(char *buf, size_t cap, const char *path, int err_no, int not_a_dir) {
	if (not_a_dir || err_no == ENOTDIR) {
		snprintf(buf, cap, "'%s' is a file, not a folder.", path);
	} else if (err_no == EACCES || err_no == EPERM) {
		snprintf(buf, cap, "You don't have permission to open '%s'.", path);
	} else if (err_no == ENOENT) {
		snprintf(buf, cap, "'%s' doesn't exist or has been removed.", path);
	} else {
		snprintf(buf, cap, "'%s' could not be opened: %s", path, strerror(err_no));
	}
}

static gboolean on_load_complete(gpointer data) {
	LoadResult *res = (LoadResult *)data;
	int latest = g_atomic_int_get(&request_gen);
	if (res->gen != latest) {
		if (res->entries != NULL) {
			g_ptr_array_free(res->entries, TRUE);
		}
		g_free(res->requested_path);
		g_free(res->resolved_path);
		g_free(res->link_target);
		g_free(res);
		return G_SOURCE_REMOVE;
	}

	if (res->err_no == 0) {
		int changed = strcmp(current, res->resolved_path) != 0;
		if (res->kind == NAV_NEW) {
			if (current[0] != '\0' && changed) {
				push(back_stack, &back_n, current);
				forward_n = 0;
			}
		} else if (res->kind == NAV_BACK && back_n > 0) {
			back_n--;
			if (current[0] != '\0') {
				push(forward_stack, &forward_n, current);
			}
		} else if (res->kind == NAV_FORWARD && forward_n > 0) {
			forward_n--;
			if (current[0] != '\0') {
				push(back_stack, &back_n, current);
			}
		}
		snprintf(current, sizeof current, "%s", res->resolved_path);
		snprintf(current_link_target, sizeof current_link_target, "%s",
			res->link_target != NULL ? res->link_target : "");
		current_unavailable = 0;
		hide_notice();
		if (editing_path) {
			editing_path = 0;
			path_submitted = 0;
			gtk_stack_set_visible_child_name(GTK_STACK(title_stack), "label");
		}
		if (changed) {
			filter_text[0] = '\0';
			sync_search_entry("");
			GtkAdjustment *ia = gtk_scrolled_window_get_vadjustment(GTK_SCROLLED_WINDOW(icon_scroll));
			if (ia != NULL) gtk_adjustment_set_value(ia, 0.0);
			GtkAdjustment *la = gtk_scrolled_window_get_vadjustment(GTK_SCROLLED_WINDOW(list_scroll));
			if (la != NULL) gtk_adjustment_set_value(la, 0.0);
		}
		if (cached_entries != NULL) {
			g_ptr_array_free(cached_entries, TRUE);
		}
		cached_entries = res->entries;
		cached_hidden_count = res->hidden_count;
		update_nav_state();
		rebuild_visible_and_render();
	} else {
		if (res->entries != NULL) {
			g_ptr_array_free(res->entries, TRUE);
		}
		char msg[512];
		format_failure_msg(msg, sizeof msg, res->resolved_path, res->err_no, res->not_a_dir);
		if (res->kind == NAV_RELOAD && strcmp(res->resolved_path, current) == 0) {
			current_unavailable = 1;
			snprintf(unavailable_msg, sizeof unavailable_msg, "%s", msg);
			if (cached_entries != NULL) {
				g_ptr_array_free(cached_entries, TRUE);
				cached_entries = NULL;
			}
			update_nav_state();
			rebuild_visible_and_render();
		} else {
			int dropped = 0;
			if (res->err_no == ENOENT) {
				if (res->kind == NAV_BACK && back_n > 0) {
					back_n--;
					dropped = 1;
				} else if (res->kind == NAV_FORWARD && forward_n > 0) {
					forward_n--;
					dropped = 1;
				}
			}
			if (dropped) {
				g_strlcat(msg, " Removed from history.", sizeof msg);
			}
			show_notice(msg);
			update_nav_state();
			if (res->from_path_entry && editing_path) {
				path_submitted = 0;
				gtk_widget_grab_focus(path_entry);
				gtk_editable_select_region(GTK_EDITABLE(path_entry), 0, -1);
			}
			update_status_text();
		}
	}

	g_free(res->requested_path);
	g_free(res->resolved_path);
	g_free(res->link_target);
	g_free(res);
	return G_SOURCE_REMOVE;
}

static gpointer load_worker(gpointer data) {
	LoadRequest *req = (LoadRequest *)data;
	LoadResult *res = g_new0(LoadResult, 1);
	res->gen = req->gen;
	res->kind = req->kind;
	res->from_path_entry = req->from_path_entry;
	res->requested_path = g_strdup(req->candidates[0]);
	res->resolved_path = g_strdup(req->candidates[0]);

	GDir *dir = NULL;
	int chosen_err = ENOENT;
	int not_a_dir = 0;
	for (int i = 0; i < req->n_candidates; i++) {
		if (g_atomic_int_get(&request_gen) != req->gen) {
			chosen_err = ECANCELED;
			break;
		}
		const char *cand = req->candidates[i];
		errno = 0;
		dir = g_dir_open(cand, 0, NULL);
		if (dir != NULL) {
			g_free(res->resolved_path);
			res->resolved_path = g_strdup(cand);
			chosen_err = 0;
			break;
		}
		int e = errno != 0 ? errno : EIO;
		struct stat st;
		if (stat(cand, &st) == 0 && !S_ISDIR(st.st_mode)) {
			g_free(res->resolved_path);
			res->resolved_path = g_strdup(cand);
			chosen_err = ENOTDIR;
			not_a_dir = 1;
			break;
		}
		if (i == 0) {
			chosen_err = e;
		}
		if (e != ENOENT) {
			g_free(res->resolved_path);
			res->resolved_path = g_strdup(cand);
			chosen_err = e;
			break;
		}
	}

	if (dir != NULL && chosen_err == 0) {
		struct stat self_lst;
		if (lstat(res->resolved_path, &self_lst) == 0 && S_ISLNK(self_lst.st_mode)) {
			char realbuf[PATH_MAX];
			if (realpath(res->resolved_path, realbuf) != NULL) {
				res->link_target = g_strdup(realbuf);
			}
		}
		res->entries = g_ptr_array_new_with_free_func(file_item_free);
		const char *name;
		int n = 0;
		while ((name = g_dir_read_name(dir)) != NULL) {
			if ((++n & 255) == 0 && g_atomic_int_get(&request_gen) != req->gen) {
				chosen_err = ECANCELED;
				break;
			}
			if (name[0] == '.' && !req->show_hidden) {
				res->hidden_count++;
				continue;
			}
			FileItem *it = g_new0(FileItem, 1);
			it->name = g_strdup(name);
			it->full_path = g_strdup_printf("%s/%s",
				strcmp(res->resolved_path, "/") == 0 ? "" : res->resolved_path, name);
			it->search_key = search_key_for(name);
			it->icon_kind = ITEM_DOCUMENT;
			const char *kind = "Document";
			char size[32] = "--";
			struct stat lst, st;
			if (lstat(it->full_path, &lst) == 0 && S_ISLNK(lst.st_mode)) {
				it->is_symlink = 1;
				char lbuf[PATH_MAX];
				ssize_t ln = readlink(it->full_path, lbuf, sizeof(lbuf) - 1);
				if (ln > 0) {
					lbuf[ln] = '\0';
					it->link_target = g_strdup(lbuf);
				}
			}
			if (stat(it->full_path, &st) == 0) {
				if (S_ISDIR(st.st_mode)) {
					it->is_dir = 1;
					it->icon_kind = ITEM_FOLDER;
					it->is_bundle = is_app_bundle(it->full_path);
					kind = it->is_bundle ? "Application" : "Folder";
				} else {
					size_t name_len = strlen(name);
					if (name_len > 4 && g_ascii_strcasecmp(name + name_len - 4, ".dmg") == 0) {
						kind = "Disk Image";
						it->icon_kind = ITEM_DISK;
					} else if (name_len > 4 && (g_ascii_strcasecmp(name + name_len - 4, ".pkg") == 0 ||
					                            g_ascii_strcasecmp(name + name_len - 4, ".deb") == 0 ||
					                            g_ascii_strcasecmp(name + name_len - 4, ".rpm") == 0)) {
						kind = "Installer Package";
						it->icon_kind = ITEM_PACKAGE;
					}
					if (it->icon_kind == ITEM_DOCUMENT && (st.st_mode & 0111)) {
						kind = "Program";
					}
					if (st.st_size >= (off_t)1024 * 1024 * 1024) {
						snprintf(size, sizeof size, "%.1f GB", st.st_size / 1073741824.0);
					} else if (st.st_size >= 1024 * 1024) {
						snprintf(size, sizeof size, "%.1f MB", st.st_size / 1048576.0);
					} else if (st.st_size >= 1024) {
						snprintf(size, sizeof size, "%lld KB", (long long)(st.st_size / 1024));
					} else if (st.st_size == 1) {
						snprintf(size, sizeof size, "1 byte");
					} else {
						snprintf(size, sizeof size, "%lld bytes", (long long)st.st_size);
					}
				}
				it->kind_label = it->is_symlink ? g_strdup_printf("%s (link)", kind) : g_strdup(kind);
			} else if (it->is_symlink) {
				it->is_broken_link = 1;
				it->kind_label = g_strdup("Broken Link");
			} else {
				it->kind_label = g_strdup(kind);
			}
			it->size_text = g_strdup(size);
			g_ptr_array_add(res->entries, it);
		}
		g_dir_close(dir);
		if (chosen_err == 0) {
			g_ptr_array_sort(res->entries, compare_items);
		}
	}

	res->err_no = chosen_err;
	res->not_a_dir = not_a_dir;
	for (int i = 0; i < req->n_candidates; i++) {
		g_free(req->candidates[i]);
	}
	g_free(req->candidates);
	g_free(req);

	g_idle_add(on_load_complete, res);
	return NULL;
}

static void request_navigation(NavKind kind, char **candidates, int n_candidates, int from_path_entry) {
	int gen = g_atomic_int_add(&request_gen, 1) + 1;
	LoadRequest *req = g_new0(LoadRequest, 1);
	req->gen = gen;
	req->kind = kind;
	req->from_path_entry = from_path_entry;
	req->show_hidden = show_hidden_mode;
	req->candidates = candidates;
	req->n_candidates = n_candidates;
	char msg[512];
	snprintf(msg, sizeof msg, "Opening %s...", candidates[0]);
	gtk_label_set_text(GTK_LABEL(status_label), msg);
	GThread *t = g_thread_new("files-loader", load_worker, req);
	g_thread_unref(t);
}

static void start_nav_single(NavKind kind, const char *path, int from_path_entry) {
	char **cands = g_new0(char *, 1);
	cands[0] = normalize_lexical_path(path);
	request_navigation(kind, cands, 1, from_path_entry);
}

static char *resolve_input_one(const char *text) {
	char *unescaped = NULL;
	const char *t = text;
	if (g_ascii_strncasecmp(t, "file://", 7) == 0) {
		unescaped = g_filename_from_uri(t, NULL, NULL);
		if (unescaped == NULL) {
			return NULL;
		}
		t = unescaped;
	}
	char *joined = NULL;
	if (strcmp(t, "~") == 0) {
		joined = g_strdup(home_dir);
	} else if (strncmp(t, "~/", 2) == 0) {
		joined = g_strdup_printf("%s/%s", strcmp(home_dir, "/") == 0 ? "" : home_dir, t + 2);
	} else if (t[0] != '/') {
		const char *base = current[0] != '\0' ? current : home_dir;
		joined = g_strdup_printf("%s/%s", strcmp(base, "/") == 0 ? "" : base, t);
	} else {
		joined = g_strdup(t);
	}
	char *norm = normalize_lexical_path(joined);
	g_free(joined);
	g_free(unescaped);
	return norm;
}

static void submit_path_input(const char *raw_text) {
	if (raw_text == NULL) {
		show_notice("Path cannot be empty.");
		return;
	}
	char *trimmed = g_strdup(raw_text);
	g_strstrip(trimmed);
	if (trimmed[0] == '\0') {
		g_free(trimmed);
		show_notice("Path cannot be empty.");
		path_submitted = 0;
		gtk_widget_grab_focus(path_entry);
		return;
	}
	char *c1 = resolve_input_one(raw_text);
	char *c2 = strcmp(raw_text, trimmed) != 0 ? resolve_input_one(trimmed) : NULL;
	g_free(trimmed);
	if (c1 == NULL && c2 == NULL) {
		show_notice("Invalid folder path.");
		path_submitted = 0;
		gtk_widget_grab_focus(path_entry);
		return;
	}
	char **cands = g_new0(char *, 2);
	int n = 0;
	if (c1 != NULL) {
		cands[n++] = c1;
	}
	if (c2 != NULL && (n == 0 || strcmp(c2, cands[0]) != 0)) {
		cands[n++] = c2;
	} else {
		g_free(c2);
	}
	request_navigation(NAV_NEW, cands, n, 1);
}

static void on_place(GtkButton *button, gpointer data) {
	(void)button;
	start_nav_single(NAV_NEW, (const char *)data, 0);
}

static void on_back(GtkButton *button, gpointer data) {
	(void)button;
	(void)data;
	if (back_n <= 0) {
		return;
	}
	start_nav_single(NAV_BACK, back_stack[back_n - 1], 0);
}

static void on_forward(GtkButton *button, gpointer data) {
	(void)button;
	(void)data;
	if (forward_n <= 0) {
		return;
	}
	start_nav_single(NAV_FORWARD, forward_stack[forward_n - 1], 0);
}

static void on_up(GtkButton *button, gpointer data) {
	(void)button;
	(void)data;
	if (strcmp(current, "/") == 0) {
		return;
	}
	GPtrArray *anc = g_ptr_array_new();
	char *p = parent_of(current);
	while (p != NULL) {
		g_ptr_array_add(anc, p);
		char *next = parent_of(p);
		p = next;
	}
	if (anc->len == 0) {
		g_ptr_array_free(anc, TRUE);
		return;
	}
	int n = (int)anc->len;
	char **cands = (char **)g_ptr_array_free(anc, FALSE);
	request_navigation(NAV_NEW, cands, n, 0);
}

static void update_view_buttons(void) {
	if (btn_icons == NULL || btn_list == NULL) {
		return;
	}
	GtkStyleContext *ci = gtk_widget_get_style_context(btn_icons);
	GtkStyleContext *cl = gtk_widget_get_style_context(btn_list);
	if (icon_mode) {
		gtk_style_context_add_class(ci, "active");
		gtk_style_context_remove_class(cl, "active");
	} else {
		gtk_style_context_remove_class(ci, "active");
		gtk_style_context_add_class(cl, "active");
	}
}

static void set_view_mode(int is_icon) {
	if (icon_mode == is_icon) {
		return;
	}
	icon_mode = is_icon;
	update_view_buttons();
	int has_ph = gtk_widget_get_visible(placeholder_box);
	update_content_visibility(has_ph);
	if (!has_ph) {
		ensure_active_view_populated();
	}
	update_status_text();
}

static void on_view(GtkButton *button, gpointer data) {
	(void)button;
	set_view_mode(GPOINTER_TO_INT(data));
}

static void on_search(GtkSearchEntry *entry, gpointer data) {
	(void)data;
	if (suppress_search_changed) {
		return;
	}
	snprintf(filter_text, sizeof filter_text, "%s", gtk_entry_get_text(GTK_ENTRY(entry)));
	rebuild_visible_and_render();
}

static void on_stop_search(GtkSearchEntry *entry, gpointer data) {
	(void)entry;
	(void)data;
	if (filter_text[0] != '\0') {
		filter_text[0] = '\0';
		sync_search_entry("");
		rebuild_visible_and_render();
	}
	focus_active_content();
}

static void on_clear_filter(GtkButton *button, gpointer data) {
	(void)button;
	(void)data;
	filter_text[0] = '\0';
	sync_search_entry("");
	rebuild_visible_and_render();
	focus_active_content();
}

static void on_title_clicked(GtkButton *button, gpointer data) {
	(void)button;
	(void)data;
	begin_path_edit();
}

static void on_path_activate(GtkEntry *entry, gpointer data) {
	(void)data;
	path_submitted = 1;
	submit_path_input(gtk_entry_get_text(entry));
}

static gboolean on_path_focus_out(GtkWidget *widget, GdkEventFocus *event, gpointer data) {
	(void)widget;
	(void)event;
	(void)data;
	if (editing_path && !path_submitted) {
		cancel_path_edit(0);
	}
	return FALSE;
}

static void on_dismiss_notice(GtkButton *button, gpointer data) {
	(void)button;
	(void)data;
	hide_notice();
}

static gboolean on_window_key_press(GtkWidget *widget, GdkEventKey *event, gpointer data) {
	(void)widget;
	(void)data;
	guint mods = event->state & (GDK_CONTROL_MASK | GDK_MOD1_MASK | GDK_SHIFT_MASK | GDK_SUPER_MASK | GDK_META_MASK);
	if (mods == GDK_CONTROL_MASK && (event->keyval == GDK_KEY_l || event->keyval == GDK_KEY_L)) {
		begin_path_edit();
		return TRUE;
	}
	if (mods == GDK_CONTROL_MASK && (event->keyval == GDK_KEY_f || event->keyval == GDK_KEY_F)) {
		gtk_widget_grab_focus(search_entry);
		gtk_editable_select_region(GTK_EDITABLE(search_entry), 0, -1);
		return TRUE;
	}
	if (mods == GDK_CONTROL_MASK && event->keyval == GDK_KEY_1) {
		set_view_mode(1);
		return TRUE;
	}
	if (mods == GDK_CONTROL_MASK && event->keyval == GDK_KEY_2) {
		set_view_mode(0);
		return TRUE;
	}
	if (mods == GDK_CONTROL_MASK &&
	    (event->keyval == GDK_KEY_h || event->keyval == GDK_KEY_H || event->keyval == GDK_KEY_period)) {
		show_hidden_mode = !show_hidden_mode;
		if (current[0] != '\0') {
			start_nav_single(NAV_RELOAD, current, 0);
		}
		return TRUE;
	}
	if ((mods == GDK_CONTROL_MASK && (event->keyval == GDK_KEY_r || event->keyval == GDK_KEY_R)) ||
	    (mods == 0 && event->keyval == GDK_KEY_F5)) {
		if (current[0] != '\0') {
			start_nav_single(NAV_RELOAD, current, 0);
		}
		return TRUE;
	}
	if (mods == GDK_MOD1_MASK && event->keyval == GDK_KEY_Left) {
		on_back(NULL, NULL);
		return TRUE;
	}
	if (mods == GDK_MOD1_MASK && event->keyval == GDK_KEY_Right) {
		on_forward(NULL, NULL);
		return TRUE;
	}
	if (mods == GDK_MOD1_MASK && event->keyval == GDK_KEY_Up) {
		on_up(NULL, NULL);
		return TRUE;
	}
	if (mods == GDK_MOD1_MASK && event->keyval == GDK_KEY_Home) {
		start_nav_single(NAV_NEW, home_dir, 0);
		return TRUE;
	}
	if (mods == 0 && event->keyval == GDK_KEY_Escape) {
		if (editing_path) {
			cancel_path_edit(1);
			return TRUE;
		}
		if (gtk_widget_get_visible(notice_bar)) {
			hide_notice();
			return TRUE;
		}
		if (filter_text[0] != '\0') {
			on_stop_search(GTK_SEARCH_ENTRY(search_entry), NULL);
			return TRUE;
		}
		if (gtk_widget_has_focus(search_entry)) {
			focus_active_content();
			return TRUE;
		}
	}
	return FALSE;
}

static void on_activate(GtkTreeView *view, GtkTreePath *path, GtkTreeViewColumn *column, gpointer data) {
	(void)column;
	(void)data;
	GtkTreeIter iter;
	GtkTreeModel *model = gtk_tree_view_get_model(view);
	if (!gtk_tree_model_get_iter(model, &iter, path)) {
		return;
	}
	char *name = NULL;
	gtk_tree_model_get(model, &iter, 0, &name, -1);
	if (name != NULL) {
		open_entry(name);
	}
	g_free(name);
}

static GtkWidget *section_label(const char *text) {
	GtkWidget *label = gtk_label_new(text);
	gtk_style_context_add_class(gtk_widget_get_style_context(label), "section");
	gtk_widget_set_halign(label, GTK_ALIGN_START);
	gtk_widget_set_margin_start(label, 10);
	gtk_widget_set_margin_top(label, 10);
	gtk_widget_set_margin_bottom(label, 2);
	return label;
}

static GtkWidget *place_button(const char *label, const char *path, int glyph) {
	GtkWidget *button = gtk_button_new();
	gtk_button_set_relief(GTK_BUTTON(button), GTK_RELIEF_NONE);
	gtk_style_context_add_class(gtk_widget_get_style_context(button), "place");
	set_accessible(button, label, path);
	GtkWidget *row = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 8);
	GtkWidget *art = gtk_drawing_area_new();
	gtk_widget_set_size_request(art, 18, 18);
	gtk_widget_set_valign(art, GTK_ALIGN_CENTER);
	g_signal_connect(art, "draw", G_CALLBACK(draw_side_icon), GINT_TO_POINTER(glyph));
	GtkWidget *text = gtk_label_new(label);
	gtk_box_pack_start(GTK_BOX(row), art, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(row), text, FALSE, FALSE, 0);
	gtk_container_add(GTK_CONTAINER(button), row);
	g_signal_connect(button, "clicked", G_CALLBACK(on_place), (gpointer)path);
	return button;
}

static GtkWidget *tool_button(int glyph, const char *acc_name, const char *tooltip, GCallback callback, gpointer data) {
	GtkWidget *button = gtk_button_new();
	gtk_button_set_relief(GTK_BUTTON(button), GTK_RELIEF_NONE);
	gtk_style_context_add_class(gtk_widget_get_style_context(button), "tool");
	set_accessible(button, acc_name, tooltip);
	GtkWidget *art = gtk_drawing_area_new();
	gtk_widget_set_size_request(art, 18, 18);
	g_signal_connect(art, "draw", G_CALLBACK(draw_tool_icon), GINT_TO_POINTER(glyph));
	gtk_container_add(GTK_CONTAINER(button), art);
	g_signal_connect(button, "clicked", callback, data);
	return button;
}

int main(int argc, char **argv) {
	gtk_init(&argc, &argv);
	g_set_prgname("dev-files");
	g_object_set(gtk_settings_get_default(), "gtk-font-name", "Ubuntu 12", NULL);
	GtkCssProvider *css = gtk_css_provider_new();
	gtk_css_provider_load_from_data(css,
		"window { background: #ffffff; }"
		"label { color: #1d1d1f; }"
		".sidebar { background: #ecedf0; border-right: 1px solid #d9d9de; }"
		".section { color: #8a8a8f; font-weight: bold; font-size: 11px; }"
		"button.place { padding: 4px 8px; margin: 0 6px; border-radius: 7px;"
		"  border: none; background: none; box-shadow: none; }"
		"button.place:hover { background: rgba(0,0,0,0.07); }"
		"button.place:focus { box-shadow: inset 0 0 0 2px #2978f5; }"
		".toolbar { background: #f6f6f8; border-bottom: 1px solid #dedee2; }"
		".title { font-weight: bold; font-size: 14px; }"
		"button.title-btn { padding: 3px 8px; border-radius: 7px; border: 1px solid transparent;"
		"  background: none; box-shadow: none; }"
		"button.title-btn:hover { background: rgba(0,0,0,0.06); border-color: #d9d9de; }"
		"button.title-btn:focus { box-shadow: inset 0 0 0 2px #2978f5; }"
		"button.tool { padding: 5px 7px; border-radius: 7px; border: none;"
		"  background: none; box-shadow: none; }"
		"button.tool:hover { background: rgba(0,0,0,0.08); }"
		"button.tool.active { background: rgba(41,120,245,0.16); }"
		"button.tool:focus { box-shadow: inset 0 0 0 2px #2978f5; }"
		"button.item { padding: 6px 2px; border-radius: 9px; border: none;"
		"  background: none; box-shadow: none; }"
		"button.item:hover { background: rgba(41,120,245,0.14); }"
		"button.item:focus { background: rgba(41,120,245,0.18); box-shadow: inset 0 0 0 2px #2978f5; }"
		"button.item label { font-size: 12px; }"
		"entry { border-radius: 8px; border: 1px solid #d2d2d7; background: #ffffff;"
		"  color: #1d1d1f; padding: 2px 6px; min-height: 24px; }"
		"entry:focus { border-color: #2978f5; box-shadow: 0 0 0 1px #2978f5; }"
		".notice { background: #fff4e5; border-bottom: 1px solid #f0cfa0; padding: 5px 10px; }"
		".notice label { color: #6b3d00; font-size: 12px; }"
		".placeholder { padding: 28px; }"
		".placeholder label { color: #6e6e73; font-size: 13px; }"
		".status { color: #6e6e73; font-size: 11px; background: #f6f6f8;"
		"  border-top: 1px solid #dedee2; padding: 3px; }"
		"treeview { background: #ffffff; color: #1d1d1f; }"
		"treeview:selected { background: #2978f5; color: #ffffff; }"
		"treeview header button { background: #f6f6f8; color: #6e6e73; border: none;"
		"  border-bottom: 1px solid #dedee2; padding: 3px 8px; }"
		, -1, NULL);
	gtk_style_context_add_provider_for_screen(gdk_screen_get_default(),
		GTK_STYLE_PROVIDER(css), GTK_STYLE_PROVIDER_PRIORITY_APPLICATION);

	window = gtk_window_new(GTK_WINDOW_TOPLEVEL);
	gtk_window_set_decorated(GTK_WINDOW(window), FALSE);
	gtk_window_set_default_size(GTK_WINDOW(window), 920, 540);
	gtk_window_set_title(GTK_WINDOW(window), "Files");
	g_signal_connect(window, "destroy", G_CALLBACK(gtk_main_quit), NULL);
	g_signal_connect(window, "key-press-event", G_CALLBACK(on_window_key_press), NULL);

	GtkWidget *root = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 0);
	gtk_container_add(GTK_CONTAINER(window), root);

	GtkWidget *side = gtk_box_new(GTK_ORIENTATION_VERTICAL, 1);
	gtk_style_context_add_class(gtk_widget_get_style_context(side), "sidebar");
	gtk_widget_set_size_request(side, 190, -1);
	gtk_box_pack_start(GTK_BOX(root), side, FALSE, FALSE, 0);
	const char *home = g_get_home_dir();
	if (home == NULL) {
		home = "/";
	}
	char *norm_home = normalize_lexical_path(home);
	snprintf(home_dir, sizeof home_dir, "%s", norm_home);
	g_free(norm_home);

	gtk_box_pack_start(GTK_BOX(side), section_label("Favorites"), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), place_button("Home", home_dir, 0), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), place_button("Documents", "/usr/share/doc", 1), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), place_button("Downloads", "/tmp", 2), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), place_button("Applications", "/usr/bin", 3), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), section_label("Locations"), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), place_button("Computer", "/", 4), FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(side), place_button("System", "/usr", 4), FALSE, FALSE, 0);

	GtkWidget *main_box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 0);
	gtk_box_pack_start(GTK_BOX(root), main_box, TRUE, TRUE, 0);

	GtkWidget *toolbar = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4);
	gtk_style_context_add_class(gtk_widget_get_style_context(toolbar), "toolbar");
	GtkWidget *inner = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 4);
	gtk_widget_set_margin_start(inner, 10);
	gtk_widget_set_margin_end(inner, 10);
	gtk_widget_set_margin_top(inner, 7);
	gtk_widget_set_margin_bottom(inner, 7);
	gtk_box_pack_start(GTK_BOX(toolbar), inner, TRUE, TRUE, 0);
	back_button = tool_button(0, "Back", "Back (Alt+Left)", G_CALLBACK(on_back), NULL);
	forward_button = tool_button(1, "Forward", "Forward (Alt+Right)", G_CALLBACK(on_forward), NULL);
	up_button = tool_button(4, "Enclosing Folder", "Enclosing Folder (Alt+Up)", G_CALLBACK(on_up), NULL);

	title_stack = gtk_stack_new();
	title_label = gtk_label_new("");
	gtk_style_context_add_class(gtk_widget_get_style_context(title_label), "title");
	gtk_label_set_ellipsize(GTK_LABEL(title_label), PANGO_ELLIPSIZE_END);
	gtk_widget_set_halign(title_label, GTK_ALIGN_START);
	title_button = gtk_button_new();
	gtk_button_set_relief(GTK_BUTTON(title_button), GTK_RELIEF_NONE);
	gtk_style_context_add_class(gtk_widget_get_style_context(title_button), "title-btn");
	gtk_container_add(GTK_CONTAINER(title_button), title_label);
	g_signal_connect(title_button, "clicked", G_CALLBACK(on_title_clicked), NULL);

	path_entry = gtk_entry_new();
	gtk_entry_set_placeholder_text(GTK_ENTRY(path_entry), "Enter folder path...");
	set_accessible(path_entry, "Folder path", "Type a path and press Enter, or Esc to cancel");
	g_signal_connect(path_entry, "activate", G_CALLBACK(on_path_activate), NULL);
	g_signal_connect(path_entry, "focus-out-event", G_CALLBACK(on_path_focus_out), NULL);
	gtk_stack_add_named(GTK_STACK(title_stack), title_button, "label");
	gtk_stack_add_named(GTK_STACK(title_stack), path_entry, "edit");
	gtk_stack_set_visible_child_name(GTK_STACK(title_stack), "label");

	search_entry = gtk_search_entry_new();
	gtk_entry_set_placeholder_text(GTK_ENTRY(search_entry), "Filter");
	gtk_widget_set_size_request(search_entry, 180, -1);
	set_accessible(search_entry, "Filter current folder", "Filter items in this folder by name (Ctrl+F)");
	g_signal_connect(search_entry, "search-changed", G_CALLBACK(on_search), NULL);
	g_signal_connect(search_entry, "stop-search", G_CALLBACK(on_stop_search), NULL);

	show_hidden_mode = getenv("OLYMPIUM_SHOW_HIDDEN") != NULL;
	btn_list = tool_button(3, "List view", "Show items as a list (Ctrl+2)", G_CALLBACK(on_view), GINT_TO_POINTER(0));
	btn_icons = tool_button(2, "Icons view", "Show items as icons (Ctrl+1)", G_CALLBACK(on_view), GINT_TO_POINTER(1));
	update_view_buttons();

	gtk_box_pack_start(GTK_BOX(inner), back_button, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(inner), forward_button, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(inner), up_button, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(inner), title_stack, TRUE, TRUE, 4);
	gtk_box_pack_end(GTK_BOX(inner), search_entry, FALSE, FALSE, 0);
	gtk_box_pack_end(GTK_BOX(inner), btn_list, FALSE, FALSE, 0);
	gtk_box_pack_end(GTK_BOX(inner), btn_icons, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(main_box), toolbar, FALSE, FALSE, 0);

	notice_bar = gtk_box_new(GTK_ORIENTATION_HORIZONTAL, 8);
	gtk_style_context_add_class(gtk_widget_get_style_context(notice_bar), "notice");
	gtk_widget_set_no_show_all(notice_bar, TRUE);
	notice_label = gtk_label_new("");
	gtk_widget_set_halign(notice_label, GTK_ALIGN_START);
	gtk_label_set_ellipsize(GTK_LABEL(notice_label), PANGO_ELLIPSIZE_END);
	GtkWidget *notice_close = gtk_button_new_with_label("Dismiss");
	gtk_button_set_relief(GTK_BUTTON(notice_close), GTK_RELIEF_NONE);
	gtk_style_context_add_class(gtk_widget_get_style_context(notice_close), "tool");
	set_accessible(notice_close, "Dismiss message", "Dismiss this message (Esc)");
	g_signal_connect(notice_close, "clicked", G_CALLBACK(on_dismiss_notice), NULL);
	gtk_box_pack_start(GTK_BOX(notice_bar), notice_label, TRUE, TRUE, 0);
	gtk_box_pack_end(GTK_BOX(notice_bar), notice_close, FALSE, FALSE, 0);
	gtk_widget_show_all(notice_label);
	gtk_widget_show_all(notice_close);
	gtk_box_pack_start(GTK_BOX(main_box), notice_bar, FALSE, FALSE, 0);

	store = gtk_list_store_new(3, G_TYPE_STRING, G_TYPE_STRING, G_TYPE_STRING);
	list_view = gtk_tree_view_new_with_model(GTK_TREE_MODEL(store));
	set_accessible(list_view, "Folder items list", "Press Enter or double-click to open an item");
	gtk_tree_view_insert_column_with_attributes(GTK_TREE_VIEW(list_view), -1,
		"Name", gtk_cell_renderer_text_new(), "text", 0, NULL);
	gtk_tree_view_insert_column_with_attributes(GTK_TREE_VIEW(list_view), -1,
		"Kind", gtk_cell_renderer_text_new(), "text", 1, NULL);
	gtk_tree_view_insert_column_with_attributes(GTK_TREE_VIEW(list_view), -1,
		"Size", gtk_cell_renderer_text_new(), "text", 2, NULL);
	gtk_tree_view_column_set_expand(gtk_tree_view_get_column(GTK_TREE_VIEW(list_view), 0), TRUE);
	g_signal_connect(list_view, "row-activated", G_CALLBACK(on_activate), NULL);
	list_scroll = gtk_scrolled_window_new(NULL, NULL);
	gtk_container_add(GTK_CONTAINER(list_scroll), list_view);

	icon_flow = gtk_flow_box_new();
	gtk_flow_box_set_selection_mode(GTK_FLOW_BOX(icon_flow), GTK_SELECTION_NONE);
	gtk_flow_box_set_max_children_per_line(GTK_FLOW_BOX(icon_flow), 12);
	gtk_flow_box_set_homogeneous(GTK_FLOW_BOX(icon_flow), TRUE);
	gtk_widget_set_valign(icon_flow, GTK_ALIGN_START);
	gtk_widget_set_margin_start(icon_flow, 14);
	gtk_widget_set_margin_end(icon_flow, 14);
	gtk_widget_set_margin_top(icon_flow, 12);
	set_accessible(icon_flow, "Folder items grid", NULL);
	icon_scroll = gtk_scrolled_window_new(NULL, NULL);
	gtk_scrolled_window_set_policy(GTK_SCROLLED_WINDOW(icon_scroll),
		GTK_POLICY_NEVER, GTK_POLICY_AUTOMATIC);
	gtk_container_add(GTK_CONTAINER(icon_scroll), icon_flow);

	placeholder_box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 10);
	gtk_style_context_add_class(gtk_widget_get_style_context(placeholder_box), "placeholder");
	gtk_widget_set_halign(placeholder_box, GTK_ALIGN_CENTER);
	gtk_widget_set_valign(placeholder_box, GTK_ALIGN_CENTER);
	gtk_widget_set_no_show_all(placeholder_box, TRUE);
	placeholder_label = gtk_label_new("");
	gtk_label_set_line_wrap(GTK_LABEL(placeholder_label), TRUE);
	clear_filter_button = gtk_button_new_with_label("Clear Filter");
	gtk_style_context_add_class(gtk_widget_get_style_context(clear_filter_button), "tool");
	set_accessible(clear_filter_button, "Clear Filter", "Clear the current folder filter");
	g_signal_connect(clear_filter_button, "clicked", G_CALLBACK(on_clear_filter), NULL);
	gtk_box_pack_start(GTK_BOX(placeholder_box), placeholder_label, FALSE, FALSE, 0);
	gtk_box_pack_start(GTK_BOX(placeholder_box), clear_filter_button, FALSE, FALSE, 0);
	gtk_widget_show_all(placeholder_label);
	gtk_widget_show_all(clear_filter_button);

	gtk_box_pack_start(GTK_BOX(main_box), icon_scroll, TRUE, TRUE, 0);
	gtk_box_pack_start(GTK_BOX(main_box), list_scroll, TRUE, TRUE, 0);
	gtk_box_pack_start(GTK_BOX(main_box), placeholder_box, TRUE, TRUE, 0);

	status_label = gtk_label_new("");
	gtk_style_context_add_class(gtk_widget_get_style_context(status_label), "status");
	set_accessible(status_label, "Status", NULL);
	gtk_box_pack_start(GTK_BOX(main_box), status_label, FALSE, FALSE, 0);

	gtk_widget_show_all(window);
	gtk_widget_hide(list_scroll);

	const char *initial = (argc > 1 && argv[1][0] != '\0') ? argv[1] : home_dir;
	char *init_path = resolve_input_one(initial);
	char **init_cands = g_new0(char *, 3);
	int n_init = 0;
	if (init_path != NULL) {
		init_cands[n_init++] = init_path;
	}
	if (n_init == 0 || strcmp(init_cands[0], home_dir) != 0) {
		init_cands[n_init++] = g_strdup(home_dir);
	}
	if (strcmp(home_dir, "/") != 0) {
		init_cands[n_init++] = g_strdup("/");
	}
	request_navigation(NAV_NEW, init_cands, n_init, 0);

	gtk_main();
	return 0;
}
