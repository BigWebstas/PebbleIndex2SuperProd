// Index2SP on the wrist: live timers and the whole timeline, styled like the system apps
// (status bar, stock menu cells, action menu) in a light or dark theme, with touch navigation.
//
// The phone (src/pkjs/index.js) keeps a WebSocket to Index2SP's timeline and sends packed
// strings: records split by RS (0x1e), fields by FS (0x1f).
//   Timers:  id FS title FS secondsLeft FS durationSeconds FS paused(0/1)
//   Entries: id FS title FS unixTime FS failed(0/1)     with Mode (head / older / newer) and More
//   Detail:  the full text of one entry (DetailId), fetched when it's opened
// The watch holds a window of entries and asks for the next page at either end, so the whole
// timeline can be scrolled. Countdowns run here between updates, and the timers and newest
// entries are kept on the watch so the next launch shows them straight away.

#include <pebble.h>

#define MAX_TIMERS 8
// The original Pebble has a quarter of the memory, so it holds less.
#if defined(PBL_PLATFORM_APLITE)
#define MAX_ENTRIES 40
#define CACHED_ENTRIES 10
#define DETAIL_LEN 400
#define CACHE_MAX 1024
#else
#define MAX_ENTRIES 300
#define CACHED_ENTRIES 20
#define DETAIL_LEN 1024
#define CACHE_MAX 2048
#endif
#define ID_LEN 48
#define TITLE_LEN 40
#define STATUS_LEN 64
#define FS '\x1f'
#define RS '\x1e'
#define GS '\x1d'
#define RECT_CELL_HEIGHT 44
#define ICON_SIZE 22

// Persist keys. The cache is one blob split over 256-byte keys.
#define PERSIST_THEME 1
#define PERSIST_CACHE_LENGTH 2
#define PERSIST_CACHE_SAVED 3
#define PERSIST_CACHE_CHUNK 10

enum { ModeHead = 0, ModeOlder = 1, ModeNewer = 2 };

typedef struct {
  char id[ID_LEN];
  char title[TITLE_LEN];
  int32_t left;      // seconds left at `base`
  int32_t duration;
  time_t base;
  bool paused;
  bool buzzed;
} Timer;

typedef struct {
  int32_t id;
  time_t at;
  bool failed;
  char title[TITLE_LEN];
} Entry;

typedef struct {
  GColor background, text, secondary, highlight, highlight_text, accent, failed;
  GColor card, card_text;  // flip clock cards
} Theme;

typedef enum { RowEntry, RowNewer, RowOlder, RowEmpty } RowKind;

static void flip_refresh(bool animate);

static Window *s_window;
static StatusBarLayer *s_status_bar;
static MenuLayer *s_menu;

static Window *s_detail_window;
static StatusBarLayer *s_detail_status_bar;
static ScrollLayer *s_detail_scroll;
static TextLayer *s_detail_title;
static TextLayer *s_detail_meta;
static TextLayer *s_detail_body;
static char s_detail_when[40];
static char s_detail_text[DETAIL_LEN];
static Entry s_detail_entry;  // a copy, so a page arriving while it's open can't change it

static ActionMenu *s_action_menu;
static char s_action_timer_id[ID_LEN];

static Timer s_timers[MAX_TIMERS];
static int s_timer_count;
static Entry s_entries[MAX_ENTRIES];
static int s_entry_count;
static bool s_more_older;     // the server has entries older than the last one here
static bool s_newer_dropped;  // newer entries were let go to make room; the list isn't at the top
static bool s_loading;        // a page has been asked for
static AppTimer *s_loading_timeout;
static time_t s_next_auto_page;  // after a failed page, scrolling waits a little before asking again
static char s_status[STATUS_LEN] = "Connecting...";
static bool s_have_data;
static TimeUnits s_tick_unit;
static bool s_dark;
static Theme s_theme;

// ---- Theme -----------------------------------------------------------------------------------

static Theme theme_for(bool dark) {
#if defined(PBL_COLOR)
  if (dark) return (Theme) {
    .background = GColorBlack, .text = GColorWhite, .secondary = GColorLightGray,
    .highlight = GColorCobaltBlue, .highlight_text = GColorWhite,
    .accent = GColorVividCerulean, .failed = GColorSunsetOrange,
    .card = GColorDarkGray, .card_text = GColorWhite,
  };
  return (Theme) {
    .background = GColorWhite, .text = GColorBlack, .secondary = GColorDarkGray,
    .highlight = GColorCobaltBlue, .highlight_text = GColorWhite,
    .accent = GColorCobaltBlue, .failed = GColorDarkCandyAppleRed,
    .card = GColorBlack, .card_text = GColorWhite,
  };
#else
  GColor back = dark ? GColorBlack : GColorWhite;
  GColor fore = dark ? GColorWhite : GColorBlack;
  return (Theme) {
    .background = back, .text = fore, .secondary = fore,
    .highlight = fore, .highlight_text = back, .accent = fore, .failed = fore,
    .card = fore, .card_text = back,
  };
#endif
}

static void style_status_bar(StatusBarLayer *bar) {
  status_bar_layer_set_colors(bar, s_theme.background, s_theme.text);
  status_bar_layer_set_separator_mode(bar, StatusBarLayerSeparatorModeDotted);
}

static void apply_theme(void) {
  s_theme = theme_for(s_dark);
  if (s_menu) {
    window_set_background_color(s_window, s_theme.background);
    style_status_bar(s_status_bar);
    menu_layer_set_normal_colors(s_menu, s_theme.background, s_theme.text);
    menu_layer_set_highlight_colors(s_menu, s_theme.highlight, s_theme.highlight_text);
    layer_mark_dirty(menu_layer_get_layer(s_menu));
  }
  if (s_detail_body) {
    window_set_background_color(s_detail_window, s_theme.background);
    style_status_bar(s_detail_status_bar);
    text_layer_set_text_color(s_detail_title, s_theme.text);
    text_layer_set_text_color(s_detail_meta, s_detail_entry.failed ? s_theme.failed : s_theme.secondary);
    text_layer_set_text_color(s_detail_body, s_theme.text);
  }
}

// ---- Parsing ---------------------------------------------------------------------------------

// Copies one field into `out` (cut at a character boundary if too long) and returns the
// separator that ended it: FS, RS or '\0'. GS also ends a field (it splits the cache blob).
static char read_field(const char **p, char *out, size_t size) {
  size_t n = 0;
  bool cut = false;
  while (**p && **p != FS && **p != RS && **p != GS) {
    if (n + 1 < size) out[n++] = **p;
    else cut = true;
    (*p)++;
  }
  if (cut) {
    // Don't leave half a UTF-8 character behind.
    size_t lead = n;
    while (lead > 0 && (out[lead - 1] & 0xC0) == 0x80) lead--;
    if (lead > 0 && (out[lead - 1] & 0xC0) == 0xC0) {
      unsigned char c = (unsigned char)out[lead - 1];
      size_t need = (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : 4;
      if (n - (lead - 1) < need) n = lead - 1;
    }
  }
  out[n] = '\0';
  char sep = **p;
  if (sep && sep != GS) (*p)++;
  return sep;
}

static void skip_record(const char **p, char sep) {
  char scratch[4];
  while (sep == FS) sep = read_field(p, scratch, sizeof scratch);
}

static void parse_timers(const char *s, time_t base) {
  char num[12];
  s_timer_count = 0;
  while (*s && *s != GS && s_timer_count < MAX_TIMERS) {
    Timer *t = &s_timers[s_timer_count];
    read_field(&s, t->id, sizeof t->id);
    read_field(&s, t->title, sizeof t->title);
    read_field(&s, num, sizeof num);
    t->left = atoi(num);
    read_field(&s, num, sizeof num);
    t->duration = atoi(num);
    char sep = read_field(&s, num, sizeof num);
    t->paused = num[0] == '1';
    skip_record(&s, sep);
    t->base = base;
    if (t->id[0]) s_timer_count++;
  }
}

// Reads up to `max` entries into `out`, newest first as sent; returns how many.
static int parse_entries(const char *s, Entry *out, int max) {
  char num[16];
  int count = 0;
  while (*s && *s != GS && count < max) {
    Entry *e = &out[count];
    read_field(&s, num, sizeof num);
    e->id = atol(num);
    read_field(&s, e->title, sizeof e->title);
    read_field(&s, num, sizeof num);
    e->at = (time_t)atol(num);
    char sep = read_field(&s, num, sizeof num);
    e->failed = num[0] == '1';
    skip_record(&s, sep);
    if (e->id > 0) count++;
  }
  return count;
}

// ---- Formatting ------------------------------------------------------------------------------

static int32_t timer_left(const Timer *t) {
  if (t->paused) return t->left;
  int32_t left = t->left - (int32_t)(time(NULL) - t->base);
  return left > 0 ? left : 0;
}

static bool timer_done(const Timer *t) { return !t->paused && timer_left(t) == 0; }

static void format_left(int32_t s, char *out, size_t size) {
  if (s >= 86400) snprintf(out, size, "%dd %d:%02d", (int)(s / 86400), (int)(s % 86400 / 3600), (int)(s % 3600 / 60));
  else if (s >= 3600) snprintf(out, size, "%d:%02d:%02d", (int)(s / 3600), (int)(s % 3600 / 60), (int)(s % 60));
  else snprintf(out, size, "%d:%02d", (int)(s / 60), (int)(s % 60));
}

static void format_ago(time_t at, char *out, size_t size) {
  int32_t ago = (int32_t)(time(NULL) - at);
  if (ago < 60) snprintf(out, size, "Just now");
  else if (ago < 3600) snprintf(out, size, "%dm ago", (int)(ago / 60));
  else if (ago < 86400) snprintf(out, size, "%dh ago", (int)(ago / 3600));
  else strftime(out, size, "%b %e", localtime(&at));
}

// ---- Cache -----------------------------------------------------------------------------------
// Timers (with the time left now) GS the newest entries, saved when the app closes.

static char s_blob[CACHE_MAX];  // shared by saving and loading, which never overlap

static void save_cache(void) {
  char *blob = s_blob;
  size_t n = 0;
  for (int i = 0; i < s_timer_count && n < CACHE_MAX; i++) {
    const Timer *t = &s_timers[i];
    n += snprintf(blob + n, CACHE_MAX - n, "%s%s%c%s%c%d%c%d%c%d", i ? "\x1e" : "", t->id, FS, t->title, FS,
                  (int)timer_left(t), FS, (int)t->duration, FS, t->paused ? 1 : 0);
  }
  if (n < CACHE_MAX - 1) blob[n++] = GS;
  // Only the top of the timeline: a window scrolled deep into history isn't what opens next time.
  int entries = s_newer_dropped ? 0 : (s_entry_count < CACHED_ENTRIES ? s_entry_count : CACHED_ENTRIES);
  for (int i = 0; i < entries && n < CACHE_MAX; i++) {
    const Entry *e = &s_entries[i];
    size_t before = n;
    n += snprintf(blob + n, CACHE_MAX - n, "%s%d%c%s%c%d%c%d", i ? "\x1e" : "", (int)e->id, FS, e->title, FS,
                  (int)e->at, FS, e->failed ? 1 : 0);
    if (n >= CACHE_MAX) { n = before; break; }  // that one didn't fit whole
  }
  if (n >= CACHE_MAX) n = CACHE_MAX - 1;

  for (size_t off = 0, key = PERSIST_CACHE_CHUNK; off < n; off += PERSIST_DATA_MAX_LENGTH, key++) {
    size_t len = n - off < PERSIST_DATA_MAX_LENGTH ? n - off : PERSIST_DATA_MAX_LENGTH;
    persist_write_data(key, blob + off, len);
  }
  persist_write_int(PERSIST_CACHE_LENGTH, (int32_t)n);
  persist_write_int(PERSIST_CACHE_SAVED, (int32_t)time(NULL));
}

static void load_cache(void) {
  if (!persist_exists(PERSIST_CACHE_LENGTH)) return;
  char *blob = s_blob;
  int32_t n = persist_read_int(PERSIST_CACHE_LENGTH);
  if (n <= 0 || n >= CACHE_MAX) return;
  for (int32_t off = 0, key = PERSIST_CACHE_CHUNK; off < n; off += PERSIST_DATA_MAX_LENGTH, key++) {
    int32_t len = n - off < PERSIST_DATA_MAX_LENGTH ? n - off : PERSIST_DATA_MAX_LENGTH;
    if (persist_read_data(key, blob + off, len) != len) return;
  }
  blob[n] = '\0';

  // Running timers carry on from when they were saved; ones that ended meanwhile show Done, quietly.
  parse_timers(blob, (time_t)persist_read_int(PERSIST_CACHE_SAVED));
  for (int i = 0; i < s_timer_count; i++) s_timers[i].buzzed = timer_left(&s_timers[i]) == 0;
  const char *entries = strchr(blob, GS);
  if (entries) s_entry_count = parse_entries(entries + 1, s_entries, MAX_ENTRIES);
  s_have_data = true;
  snprintf(s_status, sizeof s_status, "Updating...");
}

// ---- Ticking ---------------------------------------------------------------------------------

static bool any_running(void) {
  for (int i = 0; i < s_timer_count; i++)
    if (!s_timers[i].paused && timer_left(&s_timers[i]) > 0) return true;
  return false;
}

static void tick_handler(struct tm *tick_time, TimeUnits units_changed);

// Seconds while a countdown is on screen, minutes otherwise ("5m ago" still has to move).
static void update_tick(void) {
  TimeUnits unit = any_running() ? SECOND_UNIT : MINUTE_UNIT;
  if (unit == s_tick_unit) return;
  s_tick_unit = unit;
  tick_timer_service_subscribe(unit, tick_handler);
}

static void tick_handler(struct tm *tick_time, TimeUnits units_changed) {
  for (int i = 0; i < s_timer_count; i++) {
    Timer *t = &s_timers[i];
    if (!t->buzzed && timer_done(t)) {
      t->buzzed = true;
      vibes_double_pulse();
    }
  }
  if (s_menu) menu_layer_reload_data(s_menu);
  flip_refresh(true);
  update_tick();
}

// ---- Phone -----------------------------------------------------------------------------------

static bool send_to_phone(const char *action, const char *timer_id, int32_t entry_id) {
  DictionaryIterator *it;
  if (app_message_outbox_begin(&it) != APP_MSG_OK) return false;
  dict_write_cstring(it, MESSAGE_KEY_Action, action);
  if (timer_id) dict_write_cstring(it, MESSAGE_KEY_TimerId, timer_id);
  if (entry_id) dict_write_int32(it, MESSAGE_KEY_EntryId, entry_id);
  return app_message_outbox_send() == APP_MSG_OK;
}

// ---- Entry rows ------------------------------------------------------------------------------
// Section 1 is: [Newer...] entries [Older...], or one placeholder row.

static uint16_t entry_rows(void) {
  if (s_entry_count == 0) return 1;
  return s_entry_count + (s_newer_dropped ? 1 : 0) + (s_more_older ? 1 : 0);
}

static RowKind entry_row_kind(uint16_t row, int *index) {
  if (s_entry_count == 0) return RowEmpty;
  if (s_newer_dropped) {
    if (row == 0) return RowNewer;
    row--;
  }
  if (row < s_entry_count) { *index = row; return RowEntry; }
  return RowOlder;
}

static uint16_t row_of_entry(int index) { return index + (s_newer_dropped ? 1 : 0); }

static void loading_timed_out(void *data) {
  s_loading_timeout = NULL;
  s_loading = false;
  s_next_auto_page = time(NULL) + 10;
  if (s_menu) menu_layer_reload_data(s_menu);
}

static void stop_loading(void) {
  s_loading = false;
  if (s_loading_timeout) app_timer_cancel(s_loading_timeout);
  s_loading_timeout = NULL;
}

static void request_page(int mode) {
  if (s_loading || s_entry_count == 0) return;
  int32_t id = mode == ModeOlder ? s_entries[s_entry_count - 1].id : s_entries[0].id;
  s_loading = send_to_phone(mode == ModeOlder ? "older" : "newer", NULL, id);
  if (s_loading) s_loading_timeout = app_timer_register(20000, loading_timed_out, NULL);
}

// Drawing the Newer / Older row means it was scrolled to, so it fetches itself, from the next
// turn of the loop (not inside the draw), and not straight after a failure.
static void auto_request(void *data) {
  if (time(NULL) >= s_next_auto_page) request_page((int)(uintptr_t)data);
}

static uint16_t rows_in(uint16_t section) {
  if (section == 0) return s_timer_count > 0 ? s_timer_count : 1;
  return entry_rows();
}

static void select_entry_row(uint16_t row) {
  if (!s_menu) return;
  uint16_t rows = entry_rows();
  if (row >= rows) row = rows - 1;
  menu_layer_set_selected_index(s_menu, (MenuIndex) { .section = 1, .row = row }, MenuRowAlignNone, false);
}

static int find_entry(int32_t id) {
  for (int i = 0; i < s_entry_count; i++)
    if (s_entries[i].id == id) return i;
  return -1;
}

// Applies a page. Keeps the highlight on the entry it was on, wherever that entry moves.
static void apply_entries(const char *packed, int mode, bool more) {
  static Entry page[16];
  int count = parse_entries(packed, page, 16);
  if (mode != ModeHead) {
    stop_loading();
    if (count == 0 && more) s_next_auto_page = time(NULL) + 10;  // the phone couldn't get it
  }

  MenuIndex sel = s_menu ? menu_layer_get_selected_index(s_menu) : (MenuIndex) { 0, 0 };
  int sel_index = -1;
  RowKind sel_kind = RowEmpty;
  int32_t sel_id = 0;
  if (sel.section == 1) {
    sel_kind = entry_row_kind(sel.row, &sel_index);
    if (sel_kind == RowEntry) sel_id = s_entries[sel_index].id;
  }
  int old_count = s_entry_count;

  if (mode == ModeOlder) {
    s_more_older = more;
    int drop = s_entry_count + count - MAX_ENTRIES;
    if (drop > 0) {
      memmove(s_entries, s_entries + drop, (s_entry_count - drop) * sizeof(Entry));
      s_entry_count -= drop;
      s_newer_dropped = true;
    }
    memcpy(s_entries + s_entry_count, page, count * sizeof(Entry));
    s_entry_count += count;
    if (sel_kind == RowOlder && count > 0) {
      // Move onto the first of the newly loaded entries.
      sel_id = page[0].id;
      sel_kind = RowEntry;
    }
  } else if (mode == ModeNewer) {
    s_newer_dropped = more;
    int keep = s_entry_count;
    if (keep + count > MAX_ENTRIES) {
      keep = MAX_ENTRIES - count;
      s_more_older = true;
    }
    memmove(s_entries + count, s_entries, keep * sizeof(Entry));
    memcpy(s_entries, page, count * sizeof(Entry));
    s_entry_count = keep + count;
    if (sel_kind == RowNewer && count > 0) {
      sel_id = page[count - 1].id;
      sel_kind = RowEntry;
    }
  } else {
    // The newest page, live. Scrolled away from the top, it waits until the list comes back up.
    if (s_newer_dropped) return;
    if (count == 0) {
      s_entry_count = 0;
      s_more_older = false;
    } else {
      // Keep older entries already loaded below the page; the page replaces the rest.
      int32_t oldest_in_page = page[count - 1].id;
      int keep_from = 0;
      while (keep_from < s_entry_count && s_entries[keep_from].id >= oldest_in_page) keep_from++;
      int keep = s_entry_count - keep_from;
      if (count + keep > MAX_ENTRIES) {
        keep = MAX_ENTRIES - count;
        s_more_older = true;
      } else if (keep == 0) {
        s_more_older = more;
      }
      memmove(s_entries + count, s_entries + keep_from, keep * sizeof(Entry));
      memcpy(s_entries, page, count * sizeof(Entry));
      s_entry_count = count + keep;
    }
  }

  if (!s_menu) return;
  menu_layer_reload_data(s_menu);
  if (sel.section != 1) return;
  if (sel_kind == RowEntry) {
    int at = find_entry(sel_id);
    select_entry_row(at >= 0 ? row_of_entry(at) : sel.row);
  } else if (old_count == 0 || sel.row >= entry_rows()) {
    select_entry_row(sel.row);
  }
}

// ---- Entry detail (like a notification) ------------------------------------------------------

static TextLayer *detail_text(GRect frame, GFont font) {
  TextLayer *layer = text_layer_create(frame);
  text_layer_set_font(layer, font);
  text_layer_set_background_color(layer, GColorClear);
  text_layer_set_text_alignment(layer, PBL_IF_ROUND_ELSE(GTextAlignmentCenter, GTextAlignmentLeft));
  text_layer_set_overflow_mode(layer, GTextOverflowModeWordWrap);
  scroll_layer_add_child(s_detail_scroll, text_layer_get_layer(layer));
#if defined(PBL_ROUND)
  text_layer_enable_screen_text_flow_and_paging(layer, 4);
#endif
  return layer;
}

// Sizes the layer to its text and returns the y just below it.
static int16_t fit_text(TextLayer *layer, int16_t y, int16_t width) {
  layer_set_frame(text_layer_get_layer(layer), GRect(0, y, width, 2000));
  GSize size = text_layer_get_content_size(layer);
  layer_set_frame(text_layer_get_layer(layer), GRect(0, y, width, size.h + 4));
  return y + size.h + 4;
}

static void layout_detail(void) {
  GRect frame = layer_get_frame(scroll_layer_get_layer(s_detail_scroll));
  int16_t y = PBL_IF_ROUND_ELSE(8, 2);
  y = fit_text(s_detail_title, y, frame.size.w);
  y = fit_text(s_detail_meta, y - 4, frame.size.w);
  y = fit_text(s_detail_body, y + 4, frame.size.w);
  scroll_layer_set_content_size(s_detail_scroll, GSize(frame.size.w, y + PBL_IF_ROUND_ELSE(40, 8)));
}

static void detail_load(Window *window) {
  Layer *root = window_get_root_layer(window);
  GRect bounds = layer_get_bounds(root);
  s_detail_status_bar = status_bar_layer_create();
  layer_add_child(root, status_bar_layer_get_layer(s_detail_status_bar));

  int16_t inset = PBL_IF_ROUND_ELSE(0, 6);
  GRect frame = GRect(inset, STATUS_BAR_LAYER_HEIGHT, bounds.size.w - 2 * inset, bounds.size.h - STATUS_BAR_LAYER_HEIGHT);
  s_detail_scroll = scroll_layer_create(frame);
  scroll_layer_set_click_config_onto_window(s_detail_scroll, window);
  scroll_layer_set_shadow_hidden(s_detail_scroll, true);
#if defined(PBL_ROUND)
  scroll_layer_set_paging(s_detail_scroll, true);
#endif
  layer_add_child(root, scroll_layer_get_layer(s_detail_scroll));

  const Entry *e = &s_detail_entry;
  format_ago(e->at, s_detail_when, sizeof s_detail_when);
  if (e->failed) strncat(s_detail_when, " - failed", sizeof s_detail_when - strlen(s_detail_when) - 1);

  s_detail_title = detail_text(GRect(0, 0, frame.size.w, 2000), fonts_get_system_font(FONT_KEY_GOTHIC_24_BOLD));
  s_detail_meta = detail_text(GRect(0, 0, frame.size.w, 2000), fonts_get_system_font(FONT_KEY_GOTHIC_18));
  s_detail_body = detail_text(GRect(0, 0, frame.size.w, 2000), fonts_get_system_font(FONT_KEY_GOTHIC_18));
  text_layer_set_text(s_detail_title, e->title);
  text_layer_set_text(s_detail_meta, s_detail_when);
  text_layer_set_text(s_detail_body, s_detail_text);
  layout_detail();
  apply_theme();
}

static void detail_unload(Window *window) {
  text_layer_destroy(s_detail_body);
  text_layer_destroy(s_detail_meta);
  text_layer_destroy(s_detail_title);
  scroll_layer_destroy(s_detail_scroll);
  status_bar_layer_destroy(s_detail_status_bar);
  window_destroy(window);
  s_detail_window = NULL;
  s_detail_body = NULL;
}

static void show_entry(const Entry *e) {
  s_detail_entry = *e;
  snprintf(s_detail_text, sizeof s_detail_text, "%s",
           send_to_phone("detail", NULL, e->id) ? "Loading..." : "Couldn't reach the phone.");
  s_detail_window = window_create();
  window_set_window_handlers(s_detail_window, (WindowHandlers) { .load = detail_load, .unload = detail_unload });
  window_stack_push(s_detail_window, true);
}

static void apply_detail(int32_t id, const char *text) {
  if (id != s_detail_entry.id) return;
  strncpy(s_detail_text, text[0] ? text : "Nothing else happened.", DETAIL_LEN - 1);
  s_detail_text[DETAIL_LEN - 1] = '\0';
  if (s_detail_body) {
    text_layer_set_text(s_detail_body, s_detail_text);
    layout_detail();
  }
}

// ---- Messages from the phone -----------------------------------------------------------------

static void inbox_received(DictionaryIterator *iter, void *context) {
  Tuple *t;
  if ((t = dict_find(iter, MESSAGE_KEY_Theme))) {
    s_dark = t->value->int32 == 1;
    persist_write_int(PERSIST_THEME, s_dark ? 1 : 0);
    apply_theme();
  }
  if ((t = dict_find(iter, MESSAGE_KEY_Status))) strncpy(s_status, t->value->cstring, STATUS_LEN - 1);
  if ((t = dict_find(iter, MESSAGE_KEY_Detail))) {
    Tuple *id = dict_find(iter, MESSAGE_KEY_DetailId);
    apply_detail(id ? id->value->int32 : 0, t->value->cstring);
  }
  if ((t = dict_find(iter, MESSAGE_KEY_Timers))) {
    parse_timers(t->value->cstring, time(NULL));
    // Already over: the phone just hasn't heard it's gone yet.
    for (int i = 0; i < s_timer_count; i++) s_timers[i].buzzed = s_timers[i].left <= 0;
    s_have_data = true;
    flip_refresh(true);
  }
  if ((t = dict_find(iter, MESSAGE_KEY_Entries))) {
    Tuple *mode = dict_find(iter, MESSAGE_KEY_Mode);
    Tuple *more = dict_find(iter, MESSAGE_KEY_More);
    apply_entries(t->value->cstring, mode ? mode->value->int32 : ModeHead, more && more->value->int32 == 1);
    s_have_data = true;
  } else if (s_menu) {
    // Keep the highlight on a row that still exists.
    MenuIndex sel = menu_layer_get_selected_index(s_menu);
    menu_layer_reload_data(s_menu);
    if (sel.row >= rows_in(sel.section)) {
      sel.row = rows_in(sel.section) - 1;
      menu_layer_set_selected_index(s_menu, sel, MenuRowAlignCenter, false);
    }
  }
  update_tick();
}

static void outbox_failed(DictionaryIterator *iter, AppMessageResult reason, void *context) {
  if (s_loading) loading_timed_out(NULL);
}

// ---- Timer actions (system action menu) ------------------------------------------------------

typedef enum { ActPause, ActResume, ActCancel } TimerAct;

static Timer *find_timer(const char *id) {
  for (int i = 0; i < s_timer_count; i++)
    if (strcmp(s_timers[i].id, id) == 0) return &s_timers[i];
  return NULL;
}

static void timer_act(const char *id, TimerAct act) {
  Timer *t = find_timer(id);
  if (act == ActCancel) {
    send_to_phone("cancel", id, 0);
    if (t) {
      int i = t - s_timers;
      for (; i < s_timer_count - 1; i++) s_timers[i] = s_timers[i + 1];
      s_timer_count--;
    }
  } else {
    send_to_phone(act == ActPause ? "pause" : "resume", id, 0);
    if (t) {
      // Show it straight away; the next update from the phone confirms or undoes it.
      t->left = timer_left(t);
      t->base = time(NULL);
      t->paused = act == ActPause;
    }
  }
  if (s_menu) menu_layer_reload_data(s_menu);
  flip_refresh(false);
  update_tick();
}

static void action_performed(ActionMenu *menu, const ActionMenuItem *item, void *context) {
  timer_act(s_action_timer_id, (TimerAct)(uintptr_t)action_menu_item_get_action_data(item));
}

static void action_menu_closed(ActionMenu *menu, const ActionMenuItem *performed, void *context) {
  action_menu_hierarchy_destroy(action_menu_get_root_level(menu), NULL, NULL);
  s_action_menu = NULL;
}

static void open_timer_actions(const Timer *t) {
  strncpy(s_action_timer_id, t->id, ID_LEN - 1);
  s_action_timer_id[ID_LEN - 1] = '\0';
  ActionMenuLevel *level = action_menu_level_create(2);
  if (t->paused) action_menu_level_add_action(level, "Resume", action_performed, (void *)(uintptr_t)ActResume);
  else action_menu_level_add_action(level, "Pause", action_performed, (void *)(uintptr_t)ActPause);
  action_menu_level_add_action(level, "Cancel timer", action_performed, (void *)(uintptr_t)ActCancel);

  ActionMenuConfig config = {
    .root_level = level,
#if defined(PBL_COLOR)
    .colors = { .background = s_theme.highlight, .foreground = GColorWhite },
#else
    .colors = { .background = GColorBlack, .foreground = GColorWhite },
#endif
    .align = ActionMenuAlignCenter,
    .did_close = action_menu_closed,
  };
  s_action_menu = action_menu_open(&config);
}

// ---- Timer flip clock (the same cards as the Infusion Diary app's timer) -----------------------
// Each digit is a card of three layers: top half, bottom half and the flap that falls between
// them. Layers clip their drawing, so each one draws the whole card and only its slice shows.

#define FLIP_MAX_DIGITS 6  // HH MM SS; H MM SS under ten hours
#define FLIP_MS 500

typedef struct {
  char old, cur;
  Layer *top, *bot, *flap;
  int16_t x, y, w, h;  // card position (window coordinates) and size
} FlipDigit;

typedef struct { FlipDigit *digit; int kind; } FlipPart;  // kind: 0 top, 1 bottom, 2 flap

static Window *s_flip_window;
static StatusBarLayer *s_flip_status_bar;
static TextLayer *s_flip_title, *s_flip_state, *s_flip_hint;
static Layer *s_flip_colons;
static FlipDigit s_digits[FLIP_MAX_DIGITS];
static int s_digit_count;
static int s_flip_progress;
static Animation *s_flip_anim;
static char s_flip_timer_id[ID_LEN];
static char s_flip_title_buf[TITLE_LEN];

// Digits are drawn from seven bars (segments) so a half can be squashed towards the hinge in
// the middle of the card as it falls, which a font can't do.
//   bit: 0 a(top) 1 b(upper right) 2 c(lower right) 3 d(bottom) 4 e(lower left) 5 f(upper left) 6 g(middle)
static const uint8_t SEGMENTS[10] = { 0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F };

// One half of a card; scale_num/scale_den squashes it towards the hinge.
static void flip_draw_half(GContext *ctx, const FlipDigit *d, char c, bool top, int scale_num, int scale_den) {
  int hinge = d->h / 2;
  int t = d->w / 6 + 1;                        // stroke
  int x0 = (d->w - (d->w * 2 / 3)) / 2, W = d->w * 2 / 3;
  int H = d->h - 12, y0 = hinge - H / 2;       // glyph box
  int ym = hinge - t / 2;                      // middle bar
  GRect seg[7] = {
    GRect(x0, y0, W, t),                       // a
    GRect(x0 + W - t, y0, t, ym - y0 + t),     // b
    GRect(x0 + W - t, ym, t, y0 + H - ym),     // c
    GRect(x0, y0 + H - t, W, t),               // d
    GRect(x0, ym, t, y0 + H - ym),             // e
    GRect(x0, y0, t, ym - y0 + t),             // f
    GRect(x0, ym, W, t),                       // g
  };
  int lo = top ? 0 : hinge, hi = top ? hinge : d->h;

  graphics_context_set_fill_color(ctx, s_theme.card);
  int ch = (hi - lo) * scale_num / scale_den;  // card face of this half, squashed like the glyph
  if (ch > 0) graphics_fill_rect(ctx, GRect(0, top ? hinge - ch : hinge, d->w, ch), 3,
                                 top ? GCornersTop : GCornersBottom);

  graphics_context_set_fill_color(ctx, s_theme.card_text);
  uint8_t bits = c >= '0' && c <= '9' ? SEGMENTS[c - '0'] : 0;
  for (int i = 0; i < 7; i++) {
    if (!(bits & (1 << i))) continue;
    int ya = seg[i].origin.y, yb = ya + seg[i].size.h;  // clip to this half
    if (ya < lo) ya = lo;
    if (yb > hi) yb = hi;
    if (yb <= ya) continue;
    int da = (top ? hinge - ya : ya - hinge) * scale_num / scale_den;  // distances from the hinge, squashed
    int db = (top ? hinge - yb : yb - hinge) * scale_num / scale_den;
    int y1 = top ? hinge - da : hinge + da, y2 = top ? hinge - db : hinge + db;
    if (y2 <= y1) y2 = y1 + 1;
    graphics_fill_rect(ctx, GRect(seg[i].origin.x, y1, seg[i].size.w, y2 - y1), 0, GCornerNone);
  }
  graphics_context_set_stroke_color(ctx, s_theme.background);  // the split between the halves
  graphics_draw_line(ctx, GPoint(0, top ? hinge - 1 : hinge), GPoint(d->w, top ? hinge - 1 : hinge));
}

static void flip_part_draw(Layer *layer, GContext *ctx) {
  FlipPart *part = layer_get_data(layer);
  FlipDigit *d = part->digit;
  bool flipping = d->old != d->cur;
  int mid = ANIMATION_NORMALIZED_MAX / 2, p = s_flip_progress;
  switch (part->kind) {
    case 0: flip_draw_half(ctx, d, d->cur, true, 1, 1); break;                       // new top, revealed as the flap falls
    case 1: flip_draw_half(ctx, d, flipping ? d->old : d->cur, false, 1, 1); break;  // old bottom until covered
    case 2:
      if (!flipping) return;
      if (p < mid) flip_draw_half(ctx, d, d->old, true, mid - p, mid);               // old top folds down
      else flip_draw_half(ctx, d, d->cur, false, p - mid, mid);                      // new bottom unfolds
      break;
  }
}

static void flip_anim_update(Animation *a, const AnimationProgress p) {
  s_flip_progress = p;
  for (int i = 0; i < s_digit_count; i++)
    if (s_digits[i].old != s_digits[i].cur) layer_mark_dirty(s_digits[i].flap);
}

static void flip_anim_stopped(Animation *a, bool finished, void *ctx) {
  s_flip_anim = NULL;
  for (int i = 0; i < s_digit_count; i++) {
    s_digits[i].old = s_digits[i].cur;
    layer_mark_dirty(s_digits[i].flap);
    layer_mark_dirty(s_digits[i].bot);
  }
}

static const AnimationImplementation FLIP_ANIM = { .update = flip_anim_update };

// Shows `left` seconds on the cards; digits that changed flip.
static void flip_show(int32_t left, bool animate) {
  char s[FLIP_MAX_DIGITS];
  int32_t h = left / 3600;
  int n = 0;
  if (s_digit_count == 6) s[n++] = '0' + (h / 10) % 10;
  s[n++] = '0' + h % 10;
  s[n++] = '0' + (left / 60 % 60) / 10;
  s[n++] = '0' + (left / 60 % 60) % 10;
  s[n++] = '0' + (left % 60) / 10;
  s[n++] = '0' + (left % 60) % 10;
  if (s_flip_anim) animation_unschedule(s_flip_anim);  // finishes the previous flip
  bool changed = false;
  for (int i = 0; i < s_digit_count; i++) {
    FlipDigit *d = &s_digits[i];
    if (s[i] == d->cur) continue;
    d->old = animate ? d->cur : s[i];
    d->cur = s[i];
    changed = changed || animate;
    layer_mark_dirty(d->top);
    layer_mark_dirty(d->bot);
  }
  if (!changed) return;
  s_flip_progress = 0;
  s_flip_anim = animation_create();
  animation_set_duration(s_flip_anim, FLIP_MS);
  animation_set_curve(s_flip_anim, AnimationCurveLinear);
  animation_set_implementation(s_flip_anim, &FLIP_ANIM);
  animation_set_handlers(s_flip_anim, (AnimationHandlers) { .stopped = flip_anim_stopped }, NULL);
  animation_schedule(s_flip_anim);
}

static void flip_colons_draw(Layer *layer, GContext *ctx) {
  graphics_context_set_fill_color(ctx, s_theme.secondary);
  int first = s_digit_count == 6 ? 1 : 0;  // colons follow the hours and the minutes
  int after[2] = { first, first + 2 };
  for (int i = 0; i < 2; i++) {
    const FlipDigit *d = &s_digits[after[i]];
    int cx = d->x + d->w + 4, cy = d->y + d->h / 2;
    graphics_fill_rect(ctx, GRect(cx - 1, cy - 8, 3, 3), 0, GCornerNone);
    graphics_fill_rect(ctx, GRect(cx - 1, cy + 5, 3, 3), 0, GCornerNone);
  }
}

static void flip_build(Layer *root, GRect b, int pad, int y) {
  int gap = 2, colon = 8;
  int w = (b.size.w - 2 * pad - 2 * colon - (s_digit_count + 1) * gap) / s_digit_count;
  w = w > 28 ? 28 : w;
  int h = w * 2;
  int total = s_digit_count * w + 2 * colon + (s_digit_count + 1) * gap;
  int x = (b.size.w - total) / 2;
  int first = s_digit_count == 6 ? 1 : 0;
  for (int i = 0; i < s_digit_count; i++) {
    FlipDigit *d = &s_digits[i];
    *d = (FlipDigit) { .x = x, .y = y, .w = w, .h = h, .old = '0', .cur = '0' };
    d->top = layer_create_with_data(GRect(x, y, w, h), sizeof(FlipPart));
    d->bot = layer_create_with_data(GRect(x, y, w, h), sizeof(FlipPart));
    d->flap = layer_create_with_data(GRect(x, y, w, h), sizeof(FlipPart));
    Layer *parts[3] = { d->top, d->bot, d->flap };
    for (int k = 0; k < 3; k++) {
      *(FlipPart *)layer_get_data(parts[k]) = (FlipPart) { .digit = d, .kind = k };
      layer_set_update_proc(parts[k], flip_part_draw);
      layer_add_child(root, parts[k]);
    }
    x += w + gap + ((i == first || i == first + 2) ? colon + gap : 0);
  }
  s_flip_colons = layer_create(b);
  layer_set_update_proc(s_flip_colons, flip_colons_draw);
  layer_add_child(root, s_flip_colons);
}

static TextLayer *flip_text(Layer *root, GRect frame, const char *font) {
  TextLayer *layer = text_layer_create(frame);
  text_layer_set_font(layer, fonts_get_system_font(font));
  text_layer_set_background_color(layer, GColorClear);
  text_layer_set_text_alignment(layer, GTextAlignmentCenter);
  text_layer_set_overflow_mode(layer, GTextOverflowModeTrailingEllipsis);
  layer_add_child(root, text_layer_get_layer(layer));
  return layer;
}

// Brings the clock up to date with its timer, or closes it once the timer is gone.
static void flip_refresh(bool animate) {
  if (!s_flip_window) return;
  Timer *t = find_timer(s_flip_timer_id);
  if (!t) {
    window_stack_remove(s_flip_window, true);
    return;
  }
  flip_show(timer_left(t), animate);
  bool done = timer_done(t);
  text_layer_set_text(s_flip_state, done ? "Done" : t->paused ? "Paused" : "Running");
  text_layer_set_text_color(s_flip_state, done ? s_theme.failed : t->paused ? s_theme.secondary : s_theme.accent);
  text_layer_set_text(s_flip_hint, done ? "Select: more" : t->paused ? "Up/Down: resume\nSelect: more" : "Up/Down: pause\nSelect: more");
}

static void flip_toggle(ClickRecognizerRef r, void *ctx) {
  Timer *t = find_timer(s_flip_timer_id);
  if (!t || timer_done(t)) return;
  timer_act(t->id, t->paused ? ActResume : ActPause);
}

static void flip_more(ClickRecognizerRef r, void *ctx) {
  Timer *t = find_timer(s_flip_timer_id);
  if (t && !timer_done(t)) open_timer_actions(t);
}

static void flip_clicks(void *ctx) {
  window_single_click_subscribe(BUTTON_ID_UP, flip_toggle);
  window_single_click_subscribe(BUTTON_ID_DOWN, flip_toggle);
  window_single_click_subscribe(BUTTON_ID_SELECT, flip_more);
}

static void flip_load(Window *window) {
  Layer *root = window_get_root_layer(window);
  GRect b = layer_get_bounds(root);
  window_set_background_color(window, s_theme.background);
  s_flip_status_bar = status_bar_layer_create();
  style_status_bar(s_flip_status_bar);
  layer_add_child(root, status_bar_layer_get_layer(s_flip_status_bar));

  int pad = PBL_IF_ROUND_ELSE(20, 4);
  Timer *t = find_timer(s_flip_timer_id);
  s_digit_count = t && (t->duration >= 36000 || timer_left(t) >= 36000) ? 6 : 5;
  int card_h = (b.size.w - 2 * pad) / s_digit_count;  // about the card width; cards are twice as tall
  card_h = (card_h > 28 ? 28 : card_h) * 2;
  int y = STATUS_BAR_LAYER_HEIGHT + (b.size.h - STATUS_BAR_LAYER_HEIGHT - card_h) / 2 - 4;

  s_flip_title = flip_text(root, GRect(pad, y - 34, b.size.w - 2 * pad, 30), FONT_KEY_GOTHIC_24_BOLD);
  text_layer_set_text_color(s_flip_title, s_theme.text);
  text_layer_set_text(s_flip_title, s_flip_title_buf);
  flip_build(root, b, pad, y);
  s_flip_state = flip_text(root, GRect(pad, y + card_h + 2, b.size.w - 2 * pad, 26), FONT_KEY_GOTHIC_18_BOLD);
  s_flip_hint = flip_text(root, GRect(pad, y + card_h + 24, b.size.w - 2 * pad, 40), FONT_KEY_GOTHIC_14);
  text_layer_set_text_color(s_flip_hint, s_theme.secondary);
  if (t) flip_show(timer_left(t), false);
  flip_refresh(false);
}

static void flip_unload(Window *window) {
  if (s_flip_anim) animation_unschedule(s_flip_anim);
  for (int i = 0; i < s_digit_count; i++) {
    layer_destroy(s_digits[i].top);
    layer_destroy(s_digits[i].bot);
    layer_destroy(s_digits[i].flap);
  }
  layer_destroy(s_flip_colons);
  text_layer_destroy(s_flip_title);
  text_layer_destroy(s_flip_state);
  text_layer_destroy(s_flip_hint);
  status_bar_layer_destroy(s_flip_status_bar);
  window_destroy(window);
  s_flip_window = NULL;
}

static void open_flip_clock(const Timer *t) {
  strncpy(s_flip_timer_id, t->id, ID_LEN - 1);
  s_flip_timer_id[ID_LEN - 1] = '\0';
  strncpy(s_flip_title_buf, t->title, TITLE_LEN - 1);
  s_flip_title_buf[TITLE_LEN - 1] = '\0';
  s_flip_window = window_create();
  window_set_click_config_provider(s_flip_window, flip_clicks);
  window_set_window_handlers(s_flip_window, (WindowHandlers) { .load = flip_load, .unload = flip_unload });
  window_stack_push(s_flip_window, true);
}

// ---- Main menu -------------------------------------------------------------------------------

#if !defined(PBL_ROUND)
static void draw_timer_icon(GContext *ctx, GRect box, const Timer *t, GColor fore, GColor track) {
  GPoint center = grect_center_point(&box);
  if (timer_done(t)) {
    graphics_context_set_fill_color(ctx, fore);
    graphics_fill_circle(ctx, center, box.size.w / 2 - 1);
    return;
  }
  if (t->paused) {
    graphics_context_set_fill_color(ctx, fore);
    graphics_fill_rect(ctx, GRect(center.x - 6, center.y - 7, 4, 14), 0, GCornerNone);
    graphics_fill_rect(ctx, GRect(center.x + 2, center.y - 7, 4, 14), 0, GCornerNone);
    return;
  }
  // A ring emptying as the time runs out.
  graphics_context_set_stroke_color(ctx, track);
  graphics_context_set_stroke_width(ctx, 1);
  graphics_draw_circle(ctx, center, box.size.w / 2 - 1);
  int32_t left = timer_left(t);
  int32_t duration = t->duration > 0 ? t->duration : 1;
  int32_t angle = (int32_t)((int64_t)TRIG_MAX_ANGLE * (left < duration ? left : duration) / duration);
  graphics_context_set_fill_color(ctx, fore);
  graphics_fill_radial(ctx, box, GOvalScaleModeFitCircle, 4, 0, angle);
}

static void draw_entry_icon(GContext *ctx, GRect box, const Entry *e, GColor fore) {
  graphics_context_set_stroke_color(ctx, fore);
  graphics_context_set_stroke_width(ctx, 3);
  int16_t x = box.origin.x, y = box.origin.y;
  if (e->failed) {
    graphics_draw_line(ctx, GPoint(x + 5, y + 5), GPoint(x + 16, y + 16));
    graphics_draw_line(ctx, GPoint(x + 16, y + 5), GPoint(x + 5, y + 16));
  } else {
    graphics_draw_line(ctx, GPoint(x + 3, y + 11), GPoint(x + 8, y + 16));
    graphics_draw_line(ctx, GPoint(x + 8, y + 16), GPoint(x + 18, y + 5));
  }
}
#endif

// The stock cell layout with an icon drawn in the theme's colors (bitmaps can't follow the theme).
static void draw_cell(GContext *ctx, const Layer *cell, const char *title, const char *subtitle,
                      const Timer *timer, const Entry *entry) {
#if defined(PBL_ROUND)
  menu_cell_basic_draw(ctx, cell, title, subtitle, NULL);
#else
  GRect bounds = layer_get_bounds(cell);
  bool highlighted = menu_cell_layer_is_highlighted(cell);
  GColor text = highlighted ? s_theme.highlight_text : s_theme.text;
  GColor secondary = highlighted ? s_theme.highlight_text : s_theme.secondary;
  int16_t x = 8;
  if (timer || entry) {
    GRect box = GRect(7, (bounds.size.h - ICON_SIZE) / 2, ICON_SIZE, ICON_SIZE);
    if (timer) draw_timer_icon(ctx, box, timer, highlighted ? text : s_theme.accent, secondary);
    else draw_entry_icon(ctx, box, entry, highlighted ? text : entry->failed ? s_theme.failed : s_theme.accent);
    x = 7 + ICON_SIZE + 7;
  }
  int16_t w = bounds.size.w - x - 4;
  graphics_context_set_text_color(ctx, text);
  graphics_draw_text(ctx, title, fonts_get_system_font(FONT_KEY_GOTHIC_24_BOLD),
                     GRect(x, subtitle ? -3 : 5, w, 28), GTextOverflowModeTrailingEllipsis, GTextAlignmentLeft, NULL);
  if (subtitle) {
    graphics_context_set_text_color(ctx, secondary);
    graphics_draw_text(ctx, subtitle, fonts_get_system_font(FONT_KEY_GOTHIC_18),
                       GRect(x, 20, w, 22), GTextOverflowModeTrailingEllipsis, GTextAlignmentLeft, NULL);
  }
#endif
}

static uint16_t menu_sections(MenuLayer *menu, void *data) { return 2; }

static uint16_t menu_rows(MenuLayer *menu, uint16_t section, void *data) { return rows_in(section); }

static int16_t menu_cell_height(MenuLayer *menu, MenuIndex *index, void *data) {
#if defined(PBL_ROUND)
  return menu_layer_is_index_selected(menu, index) ? MENU_CELL_ROUND_FOCUSED_TALL_CELL_HEIGHT
                                                   : MENU_CELL_ROUND_UNFOCUSED_SHORT_CELL_HEIGHT;
#else
  return RECT_CELL_HEIGHT;
#endif
}

static int16_t menu_header_height(MenuLayer *menu, uint16_t section, void *data) {
  return MENU_CELL_BASIC_HEADER_HEIGHT;
}

static void menu_draw_header(GContext *ctx, const Layer *cell, uint16_t section, void *data) {
  char header[STATUS_LEN + 12];
  if (section == 0 && s_status[0]) snprintf(header, sizeof header, "Timers - %s", s_status);
  else snprintf(header, sizeof header, section == 0 ? "Timers" : "Timeline");
  graphics_context_set_text_color(ctx, s_theme.secondary);
  menu_cell_basic_header_draw(ctx, cell, header);
}

static void menu_draw_row(GContext *ctx, const Layer *cell, MenuIndex *index, void *data) {
  char line[32];
  if (index->section == 0) {
    if (s_timer_count == 0) {
      draw_cell(ctx, cell, "No timers", s_have_data ? "Say \"set a timer\"" : NULL, NULL, NULL);
      return;
    }
    const Timer *t = &s_timers[index->row];
    if (timer_done(t)) snprintf(line, sizeof line, "Done");
    else format_left(timer_left(t), line, sizeof line);
    char sub[TITLE_LEN + 10];
    snprintf(sub, sizeof sub, "%s%s", t->title, t->paused ? " - paused" : "");
    draw_cell(ctx, cell, line, sub, t, NULL);
    return;
  }

  int i = 0;
  switch (entry_row_kind(index->row, &i)) {
    case RowEmpty:
      draw_cell(ctx, cell, s_have_data ? "Nothing yet" : "Waiting...", NULL, NULL, NULL);
      break;
    case RowNewer:
      draw_cell(ctx, cell, s_loading ? "Loading..." : "Newer", NULL, NULL, NULL);
      if (!s_loading) app_timer_register(0, auto_request, (void *)(uintptr_t)ModeNewer);
      break;
    case RowOlder:
      draw_cell(ctx, cell, s_loading ? "Loading..." : "Older", NULL, NULL, NULL);
      if (!s_loading) app_timer_register(0, auto_request, (void *)(uintptr_t)ModeOlder);
      break;
    case RowEntry: {
      const Entry *e = &s_entries[i];
      format_ago(e->at, line, sizeof line);
      if (e->failed) strncat(line, " - failed", sizeof line - strlen(line) - 1);
      draw_cell(ctx, cell, e->title, line, NULL, e);
      break;
    }
  }
}

// Select opens a timer's flip clock, or an entry.
static void menu_select(MenuLayer *menu, MenuIndex *index, void *data) {
  if (index->section == 0) {
    if (index->row >= s_timer_count) return;
    open_flip_clock(&s_timers[index->row]);
    return;
  }
  int i = 0;
  switch (entry_row_kind(index->row, &i)) {
    case RowEntry: show_entry(&s_entries[i]); break;
    case RowNewer: request_page(ModeNewer); break;
    case RowOlder: request_page(ModeOlder); break;
    default: break;
  }
}

static void window_load(Window *window) {
  Layer *root = window_get_root_layer(window);
  GRect bounds = layer_get_bounds(root);

  s_status_bar = status_bar_layer_create();
  layer_add_child(root, status_bar_layer_get_layer(s_status_bar));

  s_menu = menu_layer_create(GRect(0, STATUS_BAR_LAYER_HEIGHT, bounds.size.w, bounds.size.h - STATUS_BAR_LAYER_HEIGHT));
  menu_layer_set_callbacks(s_menu, NULL, (MenuLayerCallbacks) {
    .get_num_sections = menu_sections,
    .get_num_rows = menu_rows,
    .get_cell_height = menu_cell_height,
    .get_header_height = menu_header_height,
    .draw_header = menu_draw_header,
    .draw_row = menu_draw_row,
    .select_click = menu_select,
  });
  menu_layer_set_click_config_onto_window(s_menu, window);
  layer_add_child(root, menu_layer_get_layer(s_menu));
  apply_theme();
}

static void window_unload(Window *window) {
  menu_layer_destroy(s_menu);
  status_bar_layer_destroy(s_status_bar);
  s_menu = NULL;
}

static void init(void) {
  s_dark = persist_exists(PERSIST_THEME) && persist_read_int(PERSIST_THEME) == 1;
  s_theme = theme_for(s_dark);
  load_cache();

  // Swipes and taps drive the menus and the entry page on watches with a touchscreen.
  (void)app_touch_navigation_enable(true);  // a stub on watches without a touchscreen

  app_message_register_inbox_received(inbox_received);
  app_message_register_outbox_failed(outbox_failed);
  uint32_t inbox = app_message_inbox_size_maximum();
  app_message_open(inbox < 3072 ? inbox : 3072, 128);

  s_window = window_create();
  window_set_window_handlers(s_window, (WindowHandlers) { .load = window_load, .unload = window_unload });
  window_stack_push(s_window, true);
  s_tick_unit = SECOND_UNIT;  // anything but MINUTE_UNIT, so update_tick subscribes
  update_tick();
}

static void deinit(void) {
  save_cache();
  tick_timer_service_unsubscribe();
  window_destroy(s_window);
}

int main(void) {
  init();
  app_event_loop();
  deinit();
}
