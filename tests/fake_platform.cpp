// A stand-in for the FH2 Mod Platform, to test .NET mods without the game:
//   fake_platform.exe <azimuth_dir> <mod.dll>... [-- <script line>...]
// Loads each DLL and calls its fh2mod_init with an FH2ModApi that prints
// what mods do, the way the platform loads fh2-mods. Then it plays the game's
// part: flips every On/Off or choice setting, moves every slider, presses
// every hotkey and runs every command with "world", so the callbacks run
// through the same native-to-managed path they do in the game.
// Exits 0 if every fh2mod_init returned 0.
#include "fh2mod.h"
#include "fh2mod_hud.h"

#include <windows.h>

#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

struct FH2Mod {
    std::string name;
};

namespace {

std::mutex g_mu;
std::vector<FH2Mod*> g_mods;

struct Setting {
    FH2Mod* mod;
    std::string key;
    int kind;
    FH2SettingChangedFn on_change;
    FH2SliderChangedFn on_slide;
    void* user;
};
struct Command {
    FH2Mod* mod;
    std::string name;
    FH2CommandFn fn;
    void* user;
};
struct Hotkey {
    FH2Mod* mod;
    std::string key;
    FH2HotkeyFn fn;
    void* user;
};
struct Page {
    FH2Mod* mod;
    std::string key;
    FH2PageOpenFn on_open;
    FH2PageSelectFn on_select;
    void* user;
};
std::vector<Page> g_pages;
std::vector<Setting> g_settings;
std::vector<Command> g_commands;
std::vector<Hotkey> g_hotkeys;
std::wstring g_azimuth;

std::string narrow(const wchar_t* w) {
    if (!w) return "(null)";
    const int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n > 0 ? n - 1 : 0), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, s.data(), n, nullptr, nullptr);
    return s;
}

const char* nm(FH2Mod* m) { return m ? m->name.c_str() : "?"; }
#define S(x) ((x) ? (x) : "(null)")

FH2Mod* api_register(const FH2ModInfo* info) {
    auto* m = new FH2Mod{info->name};
    std::printf("[platform] register %s %s (platform %s, repo %s, offline_only %d)\n", info->name, S(info->version),
                S(info->platform_version), S(info->github_repo),
                info->size > offsetof(FH2ModInfo, offline_only) ? info->offline_only : 0);
    std::scoped_lock lk{g_mu};
    g_mods.push_back(m);
    return m;
}
void api_log(FH2Mod* m, const char* line) { std::printf("[%s] %s\n", nm(m), S(line)); }
void api_set_string(FH2Mod* m, const char* table, uint16_t key, const wchar_t* text) {
    std::printf("[platform] %s set_string %s 0x%04X = \"%s\"\n", nm(m), table, key, narrow(text).c_str());
}
void api_replace_string(FH2Mod* m, const char* table, const wchar_t* from, const wchar_t* to) {
    std::printf("[platform] %s replace_string %s \"%s\" -> \"%s\"\n", nm(m), table, narrow(from).c_str(), narrow(to).c_str());
}
void api_clear_strings(FH2Mod* m, const char* table) { std::printf("[platform] %s clear_strings %s\n", nm(m), S(table)); }
void api_apply_strings(FH2Mod* m) { std::printf("[platform] %s apply_strings\n", nm(m)); }
void api_set_notice(FH2Mod* m, const char* lines) { std::printf("[platform] %s set_notice \"%s\"\n", nm(m), S(lines)); }
void* api_game_base() { return nullptr; }
void* api_wait_for_game(uint32_t) { return nullptr; }
int api_set_file(FH2Mod* m, const char* path, const void*, size_t size) {
    std::printf("[platform] %s set_file %s (%zu bytes)\n", nm(m), path, size);
    return 1;
}
void api_clear_file(FH2Mod*, const char*) {}
void api_add_sql(FH2Mod* m, const char* sql) { std::printf("[platform] %s add_sql %s\n", nm(m), S(sql)); }
void api_clear_sql(FH2Mod*) {}
void api_apply_database(FH2Mod*) {}
void api_publish_interface(FH2Mod* m, const char* name, uint32_t v, const void*) {
    std::printf("[platform] %s publish_interface %s v%u\n", nm(m), name, v);
}
// A stand-in for FH2 ANNA's menu interface (FH2ANNA/include/fh2anna.h, version 5): prints each entry.
struct FakeAnnaEntry {
    uint32_t size;
    const char *key, *parent, *label;
    void (*on_choose)(void*, const char*);
    int (*shown)(void*, const char*);
    const char* (*label_now)(void*, const char*);
    void* user;
    int stays_open;
    int (*enabled)(void*, const char*);
};
struct FakeAnnaApi {
    uint32_t size;
    int (*is_open)();
    int (*uses_key)(uint32_t);
    int (*add_entry)(const FakeAnnaEntry*);
    void (*hold_input)(int);
};
int anna_is_open() { return 0; }
int anna_uses_key(uint32_t) { return 0; }
int anna_add_entry(const FakeAnnaEntry* e) {
    std::printf("[platform] ANNA add_entry key=%s parent=%s label=\"%s\" %s%s\n", e->key, S(e->parent), e->label,
                e->on_choose ? "item" : "list", e->stays_open ? " stays_open" : "");
    return 1;
}
void anna_hold_input(int) {}
FakeAnnaApi g_anna{sizeof(FakeAnnaApi), anna_is_open, anna_uses_key, anna_add_entry, anna_hold_input};

// A stand-in for the platform's HUD layer (fh2mod_hud.h, version 4): prints each call.
int hud_add_layer(FH2Mod* m, const FH2HudLayer* l) {
    std::printf("[platform] %s add_hud_layer parts=0x%x lease=%u\n", nm(m), l->parts, l->lease_ms);
    if (l->on_status) l->on_status(l->user, FH2_HUD_AVAILABLE);
    return 1;
}
int hud_set_state(FH2Mod*, const FH2HudState*) { return 1; }
int hud_set_value(FH2Mod*, int, float) { return 1; }
int hud_show(FH2Mod* m, uint32_t parts) { std::printf("[platform] %s show_hud_layer 0x%x\n", nm(m), parts); return 1; }
int hud_pulse(FH2Mod*, int) { return 1; }
uint32_t hud_status(FH2Mod*) { return FH2_HUD_AVAILABLE | FH2_HUD_ON_SCREEN; }
int hud_hold(FH2Mod* m, int hold) { std::printf("[platform] %s hold_game_hud %d\n", nm(m), hold); return 1; }
int hud_sound(FH2Mod*, uint32_t) { return 1; }
int hud_feed(FH2Mod* m, const FH2HudFeedLine* l) {
    std::printf("[platform] %s post_hud_feed %s: %s\n", nm(m), S(l->name), S(l->text));
    return 1;
}
int hud_add_canvas(FH2Mod* m, const FH2HudCanvas* c) {
    size_t b = 0;
    for (const char* at = std::strstr(c->xaml, "{Binding"); at; at = std::strstr(at + 1, "{Binding")) ++b;
    std::printf("[platform] %s add_hud_canvas numbers=%u texts=%u switches=%u bindings=%zu again=%s\n", nm(m),
                c->numbers, c->texts, c->switches, b, c->size >= sizeof(FH2HudCanvas) && c->xaml_again ? "yes" : "no");
    return 1;
}
int hud_numbers(FH2Mod* m, const float* n, uint32_t count) {
    std::printf("[platform] %s set_hud_canvas_numbers %u first=%g\n", nm(m), count, count ? n[0] : 0.0);
    return 1;
}
int hud_text(FH2Mod* m, uint32_t which, const char* t) {
    std::printf("[platform] %s set_hud_canvas_text T%u=\"%s\"\n", nm(m), which, S(t));
    return 1;
}
int hud_switches(FH2Mod* m, uint32_t s) { std::printf("[platform] %s set_hud_canvas_switches 0x%x\n", nm(m), s); return 1; }
FH2HudInterface g_hud{sizeof(FH2HudInterface), 4, hud_add_layer, hud_set_state, hud_set_value, hud_show, hud_pulse,
                      hud_status, hud_hold, hud_sound, hud_feed, hud_add_canvas, hud_numbers, hud_text, hud_switches};

const void* api_get_interface(const char* name, uint32_t) {
    if (name && std::strcmp(name, FH2_HUD_INTERFACE) == 0) return &g_hud;
    return name && std::strcmp(name, "FH2ANNA") == 0 && std::getenv("FH2_FAKE_ANNA") ? &g_anna : nullptr;
}
int api_wait_for_mods(uint32_t) { return 0; }
const char* api_mod_version(const char*) { return nullptr; }
FH2Hook* api_hook(FH2Mod*, const char*, void*, void*, void**) { return nullptr; }
FH2Hook* api_hook_pointer(FH2Mod*, const char*, void**, void*, void**) { return nullptr; }
int api_enable(FH2Mod*, FH2Hook*) { return 0; }
void* api_wait_for_code(uint32_t) { return nullptr; }
bool from_tr(const char* p);   // API 10, below
int api_add_setting(FH2Mod* m, const FH2Setting* s) {
    std::printf("[platform] %s add_setting %s \"%s\"%s kind %d value %d slider %g choices %u\n", nm(m), s->key, s->label,
                from_tr(s->label) ? " (label from tr)" : "", s->kind, s->value, s->slider_value,
                s->kind == FH2_SETTING_CHOICE ? s->choice_count : 0);
    for (uint32_t i = 0; s->kind == FH2_SETTING_CHOICE && i < s->choice_count; ++i)
        std::printf("[platform]   choice %u: %s\n", i, s->choices[i]);
    std::scoped_lock lk{g_mu};
    g_settings.push_back({m, s->key, s->kind, s->on_change, s->on_slide, s->user});
    return 1;
}
int api_get_setting(FH2Mod*, const char*) { return -1; }
void api_set_setting(FH2Mod*, const char*, int) {}
float api_get_slider(FH2Mod*, const char*) { return 0; }
void api_set_slider(FH2Mod*, const char*, float) {}
FH2Hook* api_patch(FH2Mod*, const char*, void*, const void*, const void*, uint32_t) { return nullptr; }
FH2Hook* api_hook_instruction(FH2Mod*, const char*, void*, FH2InstructionFn, void*) { return nullptr; }
int api_add_page(FH2Mod* m, const FH2Page* p) {
    std::printf("[platform] %s add_page %s \"%s\"\n", nm(m), p->key, p->title);
    std::scoped_lock lk{g_mu};
    g_pages.push_back({m, p->key, p->on_open, p->on_select, p->user});
    return 1;
}
int api_set_page_rows(FH2Mod* m, const char* key, const FH2PageRow* rows, uint32_t n) {
    std::printf("[platform] %s set_page_rows %s (%u rows)\n", nm(m), key, n);
    for (uint32_t i = 0; i < n; ++i)
        std::printf("[platform]   %s | %s | key %s | style %d alert %d | %s\n", rows[i].label, S(rows[i].value),
                    S(rows[i].key), rows[i].style, rows[i].value_alert, S(rows[i].description));
    return 1;
}
int api_set_page_xaml(FH2Mod*, const char*, const char*, const char*, const char*) { return 1; }
int api_get_page_slot(FH2Mod*, const char*, int) { return 0; }
int api_set_page_slot(FH2Mod*, const char*, int, int) { return 1; }
int api_focus(FH2Mod*, const char*, const char*) { return 1; }
int api_tile_text(FH2Mod*, const char*, const char*) { return 1; }
int api_tile_colors(FH2Mod*, const char*, uint32_t, uint32_t) { return 1; }
int api_add_title_entry(FH2Mod* m, const FH2TitleEntry* e) {
    std::printf("[platform] %s add_title_entry %s \"%s\"\n", nm(m), e->key, e->label);
    return 1;
}
const char* api_title_started_by(FH2Mod*) { return nullptr; }
int api_playing_online() { return 0; }
const char* api_session_id() { return "20261109-000000-0000"; }
const wchar_t* api_session_log_path(FH2Mod*, const wchar_t*, uint32_t) { return nullptr; }
int api_request_save_snapshot(FH2Mod*, const char*, uint32_t) { return 0; }
void api_add_dump_memory(FH2Mod*, const void*, size_t) {}
int api_add_hotkey(FH2Mod* m, const FH2Hotkey* h) {
    std::printf("[platform] %s add_hotkey %s \"%s\" vk 0x%X\n", nm(m), h->key, h->label, h->vk);
    std::scoped_lock lk{g_mu};
    g_hotkeys.push_back({m, h->key, h->on_press, h->user});
    return 1;
}
int api_add_command(FH2Mod* m, const char* name, const char* help, FH2CommandFn fn, void* user) {
    std::printf("[platform] %s add_command %s (%s)\n", nm(m), name, S(help));
    std::scoped_lock lk{g_mu};
    g_commands.push_back({m, name, fn, user});
    return 1;
}

// The platform's rule for pop-up and tip keys: up to 32 letters, digits and '_' (null where a key may be left out).
bool usable_key(const char* k, bool may_be_null) {
    if (!k) return may_be_null;
    size_t n = 0;
    for (; k[n]; ++n)
        if (n >= 32 || !(std::isalnum(static_cast<unsigned char>(k[n])) || k[n] == '_')) return false;
    return n > 0;
}
// API 10: pop-ups, as far as the SDK uses them (UI.Notify).
int api_ui_uses(FH2Mod* m, uint32_t uses) {
    std::printf("[platform] %s ui_uses 0x%X\n", nm(m), uses);
    return 1;
}
uint32_t api_ui_status(FH2Mod*) { return FH2_UI_TOASTS; }
int api_show_toast(FH2Mod* m, const FH2Toast* t) {
    if (!t || t->size < offsetof(FH2Toast, icon) || !t->title) return 0;
    if (t->size >= offsetof(FH2Toast, icon) && !usable_key(t->key, true)) return std::printf("[platform] %s show_toast: \"%s\" isn't a usable key\n", nm(m), t->key), 0;
    const bool whole = t->size >= sizeof(FH2Toast);
    std::printf("[platform] %s show_toast \"%s\" / \"%s\" icon %u sound %u flags %u key %s\n", nm(m), t->title, S(t->subtitle),
                whole ? t->icon : 0, whole ? t->sound : 0, whole ? t->flags : 0, S(t->key));
    return 1;
}

// API 10: the rest of what the SDK binds. Each logs what it got, so the host test can check the marshalling.
std::vector<std::string*> g_tr;   // every text tr handed out: a label passed back as one of these is "from tr"
bool from_tr(const char* p) {
    std::scoped_lock lk{g_mu};
    for (auto* s : g_tr) if (s->c_str() == p) return true;
    return false;
}
const char* keep_tr(std::string s) {
    auto* p = new std::string(std::move(s));
    std::scoped_lock lk{g_mu};
    g_tr.push_back(p);
    return p->c_str();
}
int api_game_language(char* code, size_t size) { std::snprintf(code, size, "PL"); return 1; }
int api_set_setting_text(FH2Mod* m, const char* key, const char* label, const char* desc, const char* const* choices, uint32_t n) {
    std::printf("[platform] %s set_setting_text %s \"%s\" \"%s\" choices %u%s%s\n", nm(m), S(key), S(label), S(desc), n,
                n ? " first " : "", n ? choices[0] : "");
    return 1;
}
void api_set_mod_description(FH2Mod* m, const char* d) { std::printf("[platform] %s set_mod_description \"%s\"\n", nm(m), S(d)); }
const char* api_language() { return "pl"; }
int api_add_translation(FH2Mod* m, const char* lang, const char* po, size_t size) {
    std::printf("[platform] %s add_translation %s %zu bytes%s\n", nm(m), S(lang), size,
                po && std::strstr(po, "msgctxt") ? " (a PO file)" : "");
    return 1;
}
const char* api_tr(FH2Mod*, const char* key, const char* english) { return keep_tr("T[" + std::string(S(key)) + "]" + S(english)); }
const char* api_tr_plural(FH2Mod*, const char*, const char* one, const char* other, int64_t n) {
    return keep_tr("P:" + std::string(n == 1 ? S(one) : S(other)));
}
void api_set_string_tr(FH2Mod* m, const char* table, uint16_t key, const char* msg_key, const wchar_t* english) {
    std::printf("[platform] %s set_string_tr %s 0x%04X %s \"%s\"\n", nm(m), S(table), key, S(msg_key), narrow(english).c_str());
}
int api_format_number(double v, int decimals, char* out, size_t n) { return std::snprintf(out, n, "N(%.*f)", decimals, v); }
int api_format_date(int y, int mo, int d, char* out, size_t n) { return std::snprintf(out, n, "D(%04d-%02d-%02d)", y, mo, d); }
int api_play_ui_sound(FH2Mod* m, uint32_t sound) { std::printf("[platform] %s play_ui_sound %u\n", nm(m), sound); return 1; }
void api_clear_toast(FH2Mod* m, const char* key) { std::printf("[platform] %s clear_toast %s\n", nm(m), S(key)); }
int api_show_tip(FH2Mod* m, const FH2Tip* t) {
    if (!t || t->size < sizeof(FH2Tip)) return 0;
    if (!usable_key(t->key, true)) return std::printf("[platform] %s show_tip: \"%s\" isn't a usable key\n", nm(m), t->key), 0;
    std::printf("[platform] %s show_tip %s \"%s\" glyph %u vk 0x%X label %s delay %u flags %u\n", nm(m), S(t->key), S(t->text),
                t->button.glyph, t->button.vk, S(t->button.label), t->delay_s, t->flags);
    return 1;
}
int api_tip_seen(FH2Mod* m, const char* key) { std::printf("[platform] %s tip_seen %s\n", nm(m), S(key)); return 0; }
void api_set_tip_seen(FH2Mod* m, const char* key, int seen) {
    if (!usable_key(key, false)) { std::printf("[platform] %s set_tip_seen: \"%s\" isn't a usable key\n", nm(m), S(key)); return; }
    std::printf("[platform] %s set_tip_seen %s %d\n", nm(m), S(key), seen); }
int api_show_message_box(FH2Mod* m, const FH2MessageBox* b) {
    if (!b || b->size < sizeof(FH2MessageBox) || !b->choice_count) return 0;
    std::printf("[platform] %s show_message_box %s \"%s\" \"%s\" %u choices, first \"%s\", focus %u%s\n", nm(m), S(b->key), S(b->title),
                S(b->message), b->choice_count, b->choices[0], b->focus, b->size >= sizeof(FH2MessageBox) && b->no_back ? ", no Back" : "");
    if (b->on_choose) {   // the player picks the second choice, then backs out of another box
        b->on_choose(b->user, b->key, 1);
        b->on_choose(b->user, b->key, FH2_BOX_BACK);
    }
    return 1;
}
int api_set_page_help(FH2Mod* m, const char* page, const FH2Prompt* p, uint32_t n) {
    std::printf("[platform] %s set_page_help %s %u prompts", nm(m), S(page), n);
    for (uint32_t i = 0; i < n; ++i) std::printf(" [glyph %u vk 0x%X word %u hotkey %s label %s]", p[i].glyph, p[i].vk, p[i].word, S(p[i].hotkey), S(p[i].label));
    std::printf("\n");
    return static_cast<int>(n);
}
int api_set_page_hints(FH2Mod* m, const char* page, const char* const* texts, uint32_t n) {
    std::printf("[platform] %s set_page_hints %s %u%s%s\n", nm(m), S(page), n, n ? " first " : "", n ? texts[0] : "");
    return 1;
}
int api_show_page_hint(FH2Mod* m, const char* page, int index, uint32_t kind) {
    std::printf("[platform] %s show_page_hint %s %d kind %u\n", nm(m), S(page), index, kind);
    return 1;
}

// API 11 and 12. A page text is read straight back, as a page asking for it would.
int api_add_page_text(FH2Mod* m, const char* name, FH2PageTextFn get, void* user) {
    if (!get) return 0;
    char text[128] = "";
    get(user, reinterpret_cast<void*>(0x1234), text, sizeof text);
    std::printf("[platform] %s add_page_text %s reads \"%s\"\n", nm(m), S(name), text);
    return 1;
}
void api_page_text_changed(FH2Mod* m, const char* name, void* page) {
    std::printf("[platform] %s page_text_changed %s page %p\n", nm(m), S(name), page);
}
int api_close_menus(FH2Mod* m) { std::printf("[platform] %s close_menus\n", nm(m)); return 1; }
int api_set_page_tile_icon(FH2Mod* m, const char* page, const char* icon) {
    std::printf("[platform] %s set_page_tile_icon %s %s\n", nm(m), S(page), S(icon));
    return 1;
}
int api_open_map(FH2Mod* m) { std::printf("[platform] %s open_map\n", nm(m)); return 1; }
int api_fast_travel(FH2Mod* m, const float* at) {
    std::printf("[platform] %s fast_travel %.1f %.1f %.1f\n", nm(m), at ? at[0] : 0.f, at ? at[1] : 0.f, at ? at[2] : 0.f);
    return 1;
}

FH2ModApi make_api() {
    FH2ModApi a{};
    a.size                 = sizeof a;
    a.api_version          = FH2MOD_API_VERSION;
    a.platform_version     = FH2MOD_PLATFORM_VERSION;
    a.azimuth_dir          = g_azimuth.c_str();
    static std::wstring game_dir = _wgetenv(L"FH2_GAME_DIR") ? _wgetenv(L"FH2_GAME_DIR") : L"";
    a.game_dir             = game_dir.c_str();
    a.register_mod         = api_register;
    a.log                  = api_log;
    a.set_string           = api_set_string;
    a.replace_string       = api_replace_string;
    a.clear_strings        = api_clear_strings;
    a.apply_strings        = api_apply_strings;
    a.set_notice           = api_set_notice;
    a.game_base            = api_game_base;
    a.wait_for_game        = api_wait_for_game;
    a.set_file             = api_set_file;
    a.clear_file           = api_clear_file;
    a.add_sql              = api_add_sql;
    a.clear_sql            = api_clear_sql;
    a.apply_database       = api_apply_database;
    a.publish_interface    = api_publish_interface;
    a.get_interface        = api_get_interface;
    a.wait_for_mods        = api_wait_for_mods;
    a.mod_version          = api_mod_version;
    a.hook_function        = api_hook;
    a.hook_call            = api_hook;
    a.hook_pointer         = api_hook_pointer;
    a.enable_hooks         = api_enable;
    a.disable_hooks        = api_enable;
    a.wait_for_code        = api_wait_for_code;
    a.add_setting          = api_add_setting;
    a.get_setting          = api_get_setting;
    a.set_setting          = api_set_setting;
    a.get_slider           = api_get_slider;
    a.set_slider           = api_set_slider;
    a.patch_bytes          = api_patch;
    a.hook_instruction     = api_hook_instruction;
    a.add_page             = api_add_page;
    a.set_page_rows        = api_set_page_rows;
    a.set_page_xaml        = api_set_page_xaml;
    a.get_page_slot        = api_get_page_slot;
    a.set_page_slot        = api_set_page_slot;
    a.focus_page_element   = api_focus;
    a.set_page_tile_text   = api_tile_text;
    a.set_page_tile_colors = api_tile_colors;
    a.add_title_entry      = api_add_title_entry;
    a.title_started_by     = api_title_started_by;
    a.playing_online       = api_playing_online;
    a.session_id           = api_session_id;
    a.session_log_path     = api_session_log_path;
    a.request_save_snapshot = api_request_save_snapshot;
    a.add_dump_memory      = api_add_dump_memory;
    a.add_hotkey           = api_add_hotkey;
    a.add_command          = api_add_command;
    a.ui_uses              = api_ui_uses;
    a.ui_status            = api_ui_status;
    a.show_toast           = api_show_toast;
    a.game_language        = api_game_language;
    a.set_setting_text     = api_set_setting_text;
    a.set_mod_description  = api_set_mod_description;
    a.language             = api_language;
    a.add_translation      = api_add_translation;
    a.tr                   = api_tr;
    a.tr_plural            = api_tr_plural;
    a.set_string_tr        = api_set_string_tr;
    a.format_number        = api_format_number;
    a.format_date          = api_format_date;
    a.play_ui_sound        = api_play_ui_sound;
    a.clear_toast          = api_clear_toast;
    a.show_tip             = api_show_tip;
    a.tip_seen             = api_tip_seen;
    a.set_tip_seen         = api_set_tip_seen;
    a.show_message_box     = api_show_message_box;
    a.set_page_help        = api_set_page_help;
    a.set_page_hints       = api_set_page_hints;
    a.show_page_hint       = api_show_page_hint;
    a.add_page_text        = api_add_page_text;
    a.page_text_changed    = api_page_text_changed;
    a.close_menus          = api_close_menus;
    a.set_page_tile_icon   = api_set_page_tile_icon;
    a.open_map             = api_open_map;
    a.fast_travel          = api_fast_travel;
    // API 13 (2.9.4) and 14 (2.10.0): no car packs, no car yet, and Forza Horizon 2 itself (offsets are its own).
    a.car_info             = [](int32_t, FH2CarInfo*) -> int { return -1; };
    a.player_car_id        = []() -> int32_t { return 0; };
    a.game                 = []() -> uint32_t { return FH2MOD_GAME_FH2; };
    a.game_offset          = [](uintptr_t fh2_offset) -> uintptr_t { return fh2_offset; };
    a.read_game_file       = [](FH2Mod*, const char*, const char*, void*, size_t) -> size_t { return 0; };
    a.at_code_ready        = [](FH2Mod*, void (*)(void*, void*), void*) -> int { return 0; };
    return a;
}

// Plays the game's part: flips every On/Off or choice setting, moves every slider,
// presses every hotkey and runs every command with "world". FH2DotNet's own are left
// to the script.
void exercise() {
    std::printf("[platform] --- the player changes every setting ---\n");
    for (const auto& s : g_settings) {
        if (s.mod->name == "Platform.NET") continue;
        if (s.kind == FH2_SETTING_SLIDER && s.on_slide) s.on_slide(s.user, s.key.c_str(), 0.5f);
        else if (s.on_change) s.on_change(s.user, s.key.c_str(), s.kind == FH2_SETTING_CHOICE ? 1 : 0);
    }
    std::printf("[platform] --- every hotkey is pressed ---\n");
    for (const auto& k : g_hotkeys)
        if (k.fn && k.mod->name != "Platform.NET") k.fn(k.user, k.key.c_str());
    std::printf("[platform] --- every command runs ---\n");
    for (const auto& c : g_commands) {
        if (c.mod->name == "Platform.NET") continue;
        char reply[64];   // small on purpose: replies are cut to fit
        c.fn(c.user, c.name.c_str(), "world", reply, sizeof reply);
        std::printf("[platform] %s %s world -> \"%s\"\n", nm(c.mod), c.name.c_str(), reply);
    }
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc < 3) {
        std::fprintf(stderr, "usage: fake_platform <azimuth_dir> <mod.dll>...\n");
        return 2;
    }
    setvbuf(stdout, nullptr, _IONBF, 0);
    g_azimuth           = argv[1];
    static FH2ModApi api = make_api();

    int failed = 0;
    for (int i = 2; i < argc; ++i) {
        if (std::wstring(argv[i]) == L"--") break;
        std::printf("[platform] loading %s\n", narrow(argv[i]).c_str());
        HMODULE h = LoadLibraryExW(argv[i], nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (!h) {
            std::printf("[platform] FAILED to load (error %lu)\n", GetLastError());
            ++failed;
            continue;
        }
        auto init = reinterpret_cast<FH2ModInitFn>(reinterpret_cast<void*>(GetProcAddress(h, "fh2mod_init")));
        if (!init) {
            std::printf("[platform] no fh2mod_init\n");
            ++failed;
            continue;
        }
        const int rc = init(&api);
        std::printf("[platform] fh2mod_init returned %d\n", rc);
        if (rc) ++failed;
    }

    exercise();

    // After "--": a script. "<mod> <command> [args]" runs a command; "!exercise" uses everything
    // again; "!set <mod> <key> <value>" changes a setting as the player would; "!touch <file>"
    // rewrites a file (as a build copying it in would); "!sleep <ms>" waits.
    for (int i = 2; i < argc; ++i) {
        if (std::wstring(argv[i]) != L"--") continue;
        for (int j = i + 1; j < argc; ++j) {
            const std::string line = narrow(argv[j]);
            std::printf("[platform] > %s\n", line.c_str());
            if (line == "!exercise") {
                exercise();
            } else if (line.rfind("!sleep ", 0) == 0) {
                Sleep(static_cast<DWORD>(std::atoi(line.c_str() + 7)));
            } else if (line.rfind("!touch ", 0) == 0) {
                const std::wstring f = argv[j] + 7;
                std::vector<char> bytes;
                if (FILE* in = _wfopen(f.c_str(), L"rb")) {
                    char b[65536];
                    size_t n;
                    while ((n = std::fread(b, 1, sizeof b, in)) > 0) bytes.insert(bytes.end(), b, b + n);
                    std::fclose(in);
                }
                if (FILE* out = _wfopen(f.c_str(), L"wb")) {
                    std::fwrite(bytes.data(), 1, bytes.size(), out);
                    std::fclose(out);
                }
            } else if (line.rfind("!open ", 0) == 0 || line.rfind("!select ", 0) == 0) {
                // "!open <mod> <page>" opens a page; "!select <mod> <page> <row>" presses A on a row.
                char mod[64], page[64], row[64] = "";
                const bool open = line[1] == 'o';
                if (std::sscanf(line.c_str() + (open ? 6 : 8), "%63s %63s %63s", mod, page, row) >= 2)
                    for (const auto& pg : g_pages)
                        if (pg.mod->name == mod && pg.key == page) {
                            if (open && pg.on_open) pg.on_open(pg.user, page);
                            if (!open && pg.on_select) pg.on_select(pg.user, page, row);
                        }
            } else if (line.rfind("!set ", 0) == 0) {
                char mod[64], key[64];
                int value = 0;
                if (std::sscanf(line.c_str() + 5, "%63s %63s %d", mod, key, &value) == 3)
                    for (const auto& st : g_settings)
                        if (st.mod->name == mod && st.key == key && st.on_change) st.on_change(st.user, key, value);
            } else {
                const auto sp1  = line.find(' ');
                const auto mod  = line.substr(0, sp1);
                const auto rest = sp1 == std::string::npos ? std::string() : line.substr(sp1 + 1);
                const auto sp2  = rest.find(' ');
                const auto cmd  = rest.substr(0, sp2);
                const auto args = sp2 == std::string::npos ? std::string() : rest.substr(sp2 + 1);
                bool found      = false;
                for (const auto& c : g_commands)
                    if (c.mod->name == mod && c.name == cmd) {
                        char reply[4096];
                        c.fn(c.user, c.name.c_str(), args.c_str(), reply, sizeof reply);
                        std::printf("[platform] %s\n", reply);
                        found = true;
                        break;
                    }
                if (!found) std::printf("[platform] no command %s %s\n", mod.c_str(), cmd.c_str());
            }
        }
        break;
    }
    Sleep(500);   // let the mods' own threads log
    std::printf("[platform] done: %d failed\n", failed);
    return failed ? 1 : 0;
}
