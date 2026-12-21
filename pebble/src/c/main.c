// Index2SP on the wrist: live timers and the latest timeline entries.
//
// The phone (src/pkjs/index.js) keeps a WebSocket to Index2SP's /timeline/live and sends the
// state here as two packed strings: records split by RS (0x1e), fields by FS (0x1f).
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

static Window *s_window;
static MenuLayer *s_menu;
static Window *s_detail_window;
static ScrollLayer *s_detail_scroll;
static TextLayer *s_detail_text;
static char s_detail_buffer[TITLE_LEN + DETAIL_LEN + 40];

static Timer s_timers[MAX_TIMERS];
static int s_timer_count;
static Entry s_entries[MAX_ENTRIES];
static int s_entry_count;
static char s_status[STATUS_LEN] = "Connecting...";
static bool s_have_data;
static TimeUnits s_tick_unit;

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
    if (!t->paused && !t->buzzed && timer_left(t) == 0) {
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

// ---- Entry detail ----------------------------------------------------------------------------

static void detail_load(Window *window) {
  Layer *root = window_get_root_layer(window);
  GRect bounds = layer_get_bounds(root);
  int inset = PBL_IF_ROUND_ELSE(18, 4);
  GRect frame = grect_inset(bounds, GEdgeInsets(0, inset));

  s_detail_scroll = scroll_layer_create(frame);
  scroll_layer_set_click_config_onto_window(s_detail_scroll, window);
  s_detail_text = text_layer_create(GRect(0, PBL_IF_ROUND_ELSE(20, 2), frame.size.w, 2000));
  text_layer_set_text(s_detail_text, s_detail_buffer);
  text_layer_set_font(s_detail_text, fonts_get_system_font(FONT_KEY_GOTHIC_18));
  text_layer_set_text_alignment(s_detail_text, PBL_IF_ROUND_ELSE(GTextAlignmentCenter, GTextAlignmentLeft));
  GSize size = text_layer_get_content_size(s_detail_text);
  size.h += PBL_IF_ROUND_ELSE(60, 10);
  text_layer_set_size(s_detail_text, GSize(frame.size.w, size.h));
  scroll_layer_set_content_size(s_detail_scroll, GSize(frame.size.w, size.h + PBL_IF_ROUND_ELSE(20, 2)));
  scroll_layer_add_child(s_detail_scroll, text_layer_get_layer(s_detail_text));
  layer_add_child(root, scroll_layer_get_layer(s_detail_scroll));
}

static void detail_unload(Window *window) {
  text_layer_destroy(s_detail_text);
  scroll_layer_destroy(s_detail_scroll);
  window_destroy(window);
  s_detail_window = NULL;
}

static void show_entry(const Entry *e) {
  char when[16];
  format_ago(e->at, when, sizeof when);
  snprintf(s_detail_buffer, sizeof s_detail_buffer, "%s\n%s%s\n\n%s", e->title, when,
           e->failed ? " - failed" : "", e->detail);
  s_detail_window = window_create();
  window_set_window_handlers(s_detail_window, (WindowHandlers) { .load = detail_load, .unload = detail_unload });
  window_stack_push(s_detail_window, true);
}

// ---- Main menu -------------------------------------------------------------------------------

static uint16_t menu_sections(MenuLayer *menu, void *data) { return 2; }

static uint16_t menu_rows(MenuLayer *menu, uint16_t section, void *data) { return rows_in(section); }

static int16_t menu_header_height(MenuLayer *menu, uint16_t section, void *data) {
  return MENU_CELL_BASIC_HEADER_HEIGHT;
}

static void menu_draw_header(GContext *ctx, const Layer *cell, uint16_t section, void *data) {
  char header[STATUS_LEN + 12];
  if (section == 0 && s_status[0]) snprintf(header, sizeof header, "Timers - %s", s_status);
  else snprintf(header, sizeof header, section == 0 ? "Timers" : "Recent");
  menu_cell_basic_header_draw(ctx, cell, header);
}

static void menu_draw_row(GContext *ctx, const Layer *cell, MenuIndex *index, void *data) {
  char line[32];
  if (index->section == 0) {
    if (s_timer_count == 0) {
      menu_cell_basic_draw(ctx, cell, "No timers", s_have_data ? "Say \"set a timer\"" : NULL, NULL);
      return;
    }
    const Timer *t = &s_timers[index->row];
    int32_t left = timer_left(t);
    if (left == 0 && !t->paused) snprintf(line, sizeof line, "Done");
    else format_left(left, line, sizeof line);
    char sub[TITLE_LEN + 10];
    snprintf(sub, sizeof sub, "%s%s", t->title, t->paused ? " (paused)" : "");
    menu_cell_basic_draw(ctx, cell, line, sub, NULL);
  } else {
    if (s_entry_count == 0) {
      menu_cell_basic_draw(ctx, cell, s_have_data ? "Nothing yet" : "Waiting...", NULL, NULL);
      return;
    }
    const Entry *e = &s_entries[index->row];
    char when[16];
    format_ago(e->at, when, sizeof when);
    snprintf(line, sizeof line, "%s%s", when, e->failed ? " - failed" : "");
    menu_cell_basic_draw(ctx, cell, e->title, line, NULL);
  }
}

// Select pauses or resumes a timer, or opens an entry.
static void menu_select(MenuLayer *menu, MenuIndex *index, void *data) {
  if (index->section == 1) {
    if (index->row < s_entry_count) show_entry(&s_entries[index->row]);
    return;
  }
  if (index->row >= s_timer_count) return;
  Timer *t = &s_timers[index->row];
  if (timer_left(t) == 0 && !t->paused) return;
  // Show it straight away; the next update from the phone confirms or undoes it.
  t->left = timer_left(t);
  t->base = time(NULL);
  t->paused = !t->paused;
  send_action(t->paused ? "pause" : "resume", t->id);
  menu_layer_reload_data(menu);
  update_tick();
}

// A long press cancels a timer.
static void menu_long_select(MenuLayer *menu, MenuIndex *index, void *data) {
  if (index->section != 0 || index->row >= s_timer_count) return;
  send_action("cancel", s_timers[index->row].id);
  vibes_short_pulse();
  for (int i = index->row; i < s_timer_count - 1; i++) s_timers[i] = s_timers[i + 1];
  s_timer_count--;
  menu_layer_reload_data(menu);
  update_tick();
}

static void window_load(Window *window) {
  Layer *root = window_get_root_layer(window);
  s_menu = menu_layer_create(layer_get_bounds(root));
  menu_layer_set_callbacks(s_menu, NULL, (MenuLayerCallbacks) {
    .get_num_sections = menu_sections,
    .get_num_rows = menu_rows,
    .get_header_height = menu_header_height,
    .draw_header = menu_draw_header,
    .draw_row = menu_draw_row,
    .select_click = menu_select,
    .select_long_click = menu_long_select,
  });
#if defined(PBL_COLOR)
  menu_layer_set_highlight_colors(s_menu, GColorCobaltBlue, GColorWhite);
#endif
  menu_layer_set_click_config_onto_window(s_menu, window);
  layer_add_child(root, menu_layer_get_layer(s_menu));
}

static void window_unload(Window *window) {
  menu_layer_destroy(s_menu);
  s_menu = NULL;
}

static void init(void) {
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
