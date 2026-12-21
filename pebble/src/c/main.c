// Index2SP on the wrist: live timers and the latest timeline entries, styled like the system apps
// (status bar, stock menu cells, action menu) in a light or dark theme.
//
// The phone (src/pkjs/index.js) keeps a WebSocket to Index2SP's timeline and sends the state here
// as two packed strings: records split by RS (0x1e), fields by FS (0x1f).
//   Timers:  id FS title FS secondsLeft FS durationSeconds FS paused(0/1)
//   Entries: title FS detail FS unixTime FS failed(0/1)
// Countdowns run on the watch between updates, so the phone only talks when something changes.

#include <pebble.h>

#define MAX_TIMERS 8
#define MAX_ENTRIES 8
#define ID_LEN 48
#define TITLE_LEN 40
#define DETAIL_LEN 160
#define STATUS_LEN 64
#define FS '\x1f'
#define RS '\x1e'
#define PERSIST_THEME 1
#define RECT_CELL_HEIGHT 44
#define ICON_SIZE 22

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
  char title[TITLE_LEN];
  char detail[DETAIL_LEN];
  time_t at;
  bool failed;
} Entry;

typedef struct {
  GColor background, text, secondary, highlight, highlight_text, accent, failed;
} Theme;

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
static Entry s_detail_entry;  // a copy, so an update while it's open can't change it

static ActionMenu *s_action_menu;
static ActionMenuLevel *s_action_level;
static char s_action_timer_id[ID_LEN];

static Timer s_timers[MAX_TIMERS];
static int s_timer_count;
static Entry s_entries[MAX_ENTRIES];
static int s_entry_count;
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
  };
  return (Theme) {
    .background = GColorWhite, .text = GColorBlack, .secondary = GColorDarkGray,
    .highlight = GColorCobaltBlue, .highlight_text = GColorWhite,
    .accent = GColorCobaltBlue, .failed = GColorDarkCandyAppleRed,
  };
#else
  GColor back = dark ? GColorBlack : GColorWhite;
  GColor fore = dark ? GColorWhite : GColorBlack;
  return (Theme) {
    .background = back, .text = fore, .secondary = fore,
    .highlight = fore, .highlight_text = back, .accent = fore, .failed = fore,
  };
#endif
}

static void style_status_bar(StatusBarLayer *bar) {
  status_bar_layer_set_colors(bar, s_theme.background, s_theme.text);
  status_bar_layer_set_separator_mode(bar, StatusBarLayerSeparatorModeDotted);
}

static void apply_theme(void) {
  s_theme = theme_for(s_dark);
  if (s_window) {
    window_set_background_color(s_window, s_theme.background);
    style_status_bar(s_status_bar);
    menu_layer_set_normal_colors(s_menu, s_theme.background, s_theme.text);
    menu_layer_set_highlight_colors(s_menu, s_theme.highlight, s_theme.highlight_text);
    layer_mark_dirty(menu_layer_get_layer(s_menu));
  }
  if (s_detail_window) {
    window_set_background_color(s_detail_window, s_theme.background);
    style_status_bar(s_detail_status_bar);
    text_layer_set_text_color(s_detail_title, s_theme.text);
    text_layer_set_text_color(s_detail_meta, s_detail_entry.failed ? s_theme.failed : s_theme.secondary);
    text_layer_set_text_color(s_detail_body, s_theme.text);
  }
}

// ---- Parsing ---------------------------------------------------------------------------------

// Copies one field into `out` (cut at a character boundary if too long) and returns the
// separator that ended it: FS, RS or '\0'.
static char read_field(const char **p, char *out, size_t size) {
  size_t n = 0;
  bool cut = false;
  while (**p && **p != FS && **p != RS) {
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
  if (sep) (*p)++;
  return sep;
}

static void skip_record(const char **p, char sep) {
  char scratch[4];
  while (sep == FS) sep = read_field(p, scratch, sizeof scratch);
}

static void parse_timers(const char *s) {
  time_t now = time(NULL);
  char num[12];
  s_timer_count = 0;
  while (*s && s_timer_count < MAX_TIMERS) {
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
    t->base = now;
    t->buzzed = t->left <= 0;  // already over: the phone just hasn't heard it's gone yet
    if (t->id[0]) s_timer_count++;
  }
}

static void parse_entries(const char *s) {
  char num[16];
  s_entry_count = 0;
  while (*s && s_entry_count < MAX_ENTRIES) {
    Entry *e = &s_entries[s_entry_count];
    read_field(&s, e->title, sizeof e->title);
    read_field(&s, e->detail, sizeof e->detail);
    read_field(&s, num, sizeof num);
    e->at = (time_t)atol(num);
    char sep = read_field(&s, num, sizeof num);
    e->failed = num[0] == '1';
    skip_record(&s, sep);
    s_entry_count++;
  }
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
  update_tick();
}

// ---- Phone -----------------------------------------------------------------------------------

static void send_action(const char *action, const char *id) {
  DictionaryIterator *it;
  if (app_message_outbox_begin(&it) != APP_MSG_OK) return;
  dict_write_cstring(it, MESSAGE_KEY_Action, action);
  dict_write_cstring(it, MESSAGE_KEY_TimerId, id);
  app_message_outbox_send();
}

static uint16_t rows_in(uint16_t section) {
  int count = section == 0 ? s_timer_count : s_entry_count;
  return count > 0 ? count : 1;
}

static void inbox_received(DictionaryIterator *iter, void *context) {
  Tuple *t;
  if ((t = dict_find(iter, MESSAGE_KEY_Theme))) {
    s_dark = t->value->int32 == 1;
    persist_write_int(PERSIST_THEME, s_dark ? 1 : 0);
    apply_theme();
  }
  if ((t = dict_find(iter, MESSAGE_KEY_Timers))) { parse_timers(t->value->cstring); s_have_data = true; }
  if ((t = dict_find(iter, MESSAGE_KEY_Entries))) { parse_entries(t->value->cstring); s_have_data = true; }
  if ((t = dict_find(iter, MESSAGE_KEY_Status))) strncpy(s_status, t->value->cstring, STATUS_LEN - 1);
  if (!s_menu) return;

  // Keep the highlight on a row that still exists.
  MenuIndex sel = menu_layer_get_selected_index(s_menu);
  menu_layer_reload_data(s_menu);
  if (sel.row >= rows_in(sel.section)) {
    sel.row = rows_in(sel.section) - 1;
    menu_layer_set_selected_index(s_menu, sel, MenuRowAlignCenter, false);
  }
  update_tick();
}

// ---- Timer actions (system action menu) ------------------------------------------------------

typedef enum { ActPause, ActResume, ActCancel } TimerAct;

static Timer *find_timer(const char *id) {
  for (int i = 0; i < s_timer_count; i++)
    if (strcmp(s_timers[i].id, id) == 0) return &s_timers[i];
  return NULL;
}

static void action_performed(ActionMenu *menu, const ActionMenuItem *item, void *context) {
  TimerAct act = (TimerAct)(uintptr_t)action_menu_item_get_action_data(item);
  Timer *t = find_timer(s_action_timer_id);
  if (act == ActCancel) {
    send_action("cancel", s_action_timer_id);
    if (t) {
      int i = t - s_timers;
      for (; i < s_timer_count - 1; i++) s_timers[i] = s_timers[i + 1];
      s_timer_count--;
    }
  } else {
    send_action(act == ActPause ? "pause" : "resume", s_action_timer_id);
    if (t) {
      // Show it straight away; the next update from the phone confirms or undoes it.
      t->left = timer_left(t);
      t->base = time(NULL);
      t->paused = act == ActPause;
    }
  }
  if (s_menu) menu_layer_reload_data(s_menu);
  update_tick();
}

static void action_menu_closed(ActionMenu *menu, const ActionMenuItem *performed, void *context) {
  action_menu_hierarchy_destroy(action_menu_get_root_level(menu), NULL, NULL);
  s_action_menu = NULL;
  s_action_level = NULL;
}

static void open_timer_actions(const Timer *t) {
  strncpy(s_action_timer_id, t->id, ID_LEN - 1);
  s_action_timer_id[ID_LEN - 1] = '\0';
  s_action_level = action_menu_level_create(2);
  if (t->paused) action_menu_level_add_action(s_action_level, "Resume", action_performed, (void *)(uintptr_t)ActResume);
  else action_menu_level_add_action(s_action_level, "Pause", action_performed, (void *)(uintptr_t)ActPause);
  action_menu_level_add_action(s_action_level, "Cancel timer", action_performed, (void *)(uintptr_t)ActCancel);

  ActionMenuConfig config = {
    .root_level = s_action_level,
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
  text_layer_set_text(s_detail_body, e->detail[0] ? e->detail : "Nothing else happened.");

  int16_t y = PBL_IF_ROUND_ELSE(8, 2);
  y = fit_text(s_detail_title, y, frame.size.w);
  y = fit_text(s_detail_meta, y - 4, frame.size.w);
  y = fit_text(s_detail_body, y + 4, frame.size.w);
  scroll_layer_set_content_size(s_detail_scroll, GSize(frame.size.w, y + PBL_IF_ROUND_ELSE(40, 8)));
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
}

static void show_entry(const Entry *e) {
  s_detail_entry = *e;
  s_detail_window = window_create();
  window_set_window_handlers(s_detail_window, (WindowHandlers) { .load = detail_load, .unload = detail_unload });
  window_stack_push(s_detail_window, true);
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
  else snprintf(header, sizeof header, section == 0 ? "Timers" : "Recent");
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
  } else {
    if (s_entry_count == 0) {
      draw_cell(ctx, cell, s_have_data ? "Nothing yet" : "Waiting...", NULL, NULL, NULL);
      return;
    }
    const Entry *e = &s_entries[index->row];
    format_ago(e->at, line, sizeof line);
    if (e->failed) strncat(line, " - failed", sizeof line - strlen(line) - 1);
    draw_cell(ctx, cell, e->title, line, NULL, e);
  }
}

// Select opens a timer's actions, or an entry.
static void menu_select(MenuLayer *menu, MenuIndex *index, void *data) {
  if (index->section == 1) {
    if (index->row < s_entry_count) show_entry(&s_entries[index->row]);
    return;
  }
  if (index->row >= s_timer_count || timer_done(&s_timers[index->row])) return;
  open_timer_actions(&s_timers[index->row]);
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

  app_message_register_inbox_received(inbox_received);
  uint32_t inbox = app_message_inbox_size_maximum();
  app_message_open(inbox < 3072 ? inbox : 3072, 128);

  s_window = window_create();
  window_set_window_handlers(s_window, (WindowHandlers) { .load = window_load, .unload = window_unload });
  window_stack_push(s_window, true);
  s_tick_unit = SECOND_UNIT;  // anything but MINUTE_UNIT, so update_tick subscribes
  update_tick();
}

static void deinit(void) {
  tick_timer_service_unsubscribe();
  window_destroy(s_window);
}

int main(void) {
  init();
  app_event_loop();
  deinit();
}
