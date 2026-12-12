#include <windows.h>
#include <shellscalingapi.h>
#include <wtsapi32.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <vector>
#include "desktop_layout.h"

namespace {
constexpr ULONG_PTR InjectedMark = 0x4c4445534bULL;
constexpr UINT CommandMessage = WM_APP + 1;
constexpr UINT WorkMessage = WM_APP + 2;
constexpr UINT EdgeMessage = WM_APP + 3;
constexpr auto LeaseMilliseconds = 1800ULL;
constexpr int KeySlots = 512;

// Symmetric peer input modes
constexpr int ModeIdle      = 0;
constexpr int ModeCapturing = 1; // Local user is controlling a remote peer
constexpr int ModeInjecting = 2; // A remote peer is controlling this local desktop

enum EventKind : int { Edge = 1, Motion, Button, Wheel, Key, Returned, Applied };
enum Command : int { Activate = 1, Renew, Release, Quit, Prepare, Configure };
struct Event {
    int kind, a, b, c;
    std::uint64_t sequence;
    std::int64_t captured;
};
static_assert(sizeof(Event) == 32);

struct LiveConfig {
    int neighbor_mask = 0; // Bitmask: LD_MASK_LEFT | LD_MASK_RIGHT | LD_MASK_TOP | LD_MASK_BOTTOM
    bool lock_local = false;
    int edge_delay_ms = 60;
    int corner_deadzone_dip = 48;
    int sensitivity_percent = 100;
    int hotkey_preset = 1; // 0: Ctrl+Alt+F12, 1: Ctrl+Alt+Home, 2: Ctrl+Alt+End, 3: Ctrl+Alt+Pause
};

template <typename T, unsigned Size> struct Ring {
    static_assert((Size & (Size - 1)) == 0);
    std::array<T, Size> entries{};
    std::atomic<unsigned> head{}, tail{};
    bool push(T const& item) {
        auto write = head.load(std::memory_order_relaxed);
        if (write - tail.load(std::memory_order_acquire) >= Size) return false;
        entries[write & (Size - 1)] = item;
        head.store(write + 1, std::memory_order_release);
        return true;
    }
    bool pop(T& item) {
        auto read = tail.load(std::memory_order_relaxed);
        if (read == head.load(std::memory_order_acquire)) return false;
        item = entries[read & (Size - 1)];
        tail.store(read + 1, std::memory_order_release);
        return true;
    }
};

Ring<Event, 2048> capture;
Ring<Event, 1024> injection;
std::atomic<HWND> window{};
std::atomic<int> active_mode{ModeIdle};
std::atomic<bool> hotkey_available{};
std::atomic<ULONGLONG> incident{};
std::mutex config_mutex;
LiveConfig pending_config{};
HANDLE ready{}, output{}, thread{};
HHOOK keyboard{}, mouse{};
int neighbor_mask = 0;
bool lock_local = false;
int edge_delay_ms = 60, corner_deadzone_dip = 48, sensitivity_percent = 100, hotkey_preset = 1;
double move_rem_x = 0.0, move_rem_y = 0.0;
RECT screen{}, primary{};
std::vector<RECT> monitors;
std::vector<std::pair<int, int>> monitor_dpis;
POINT parked{}, cursor{};
int exit_pos = 32768, exit_dir = LD_DIR_RIGHT;
int inject_entry_dir = LD_DIR_LEFT, inject_exit_mask = LD_MASK_LEFT;
int injected_buttons{}, return_pressure{}, return_dir = -1, inject_fail_streak{};
bool edge_ready = true, work_posted = false, restore_pending = false, require_inward_motion = false;
bool return_armed = false, has_raw_absolute = false;
ULONGLONG reenter_after{}, return_after{};
ULONGLONG retry_edge_after{}, edge_dwell_since{}, edge_sent_tick{};
int edge_dwell_dir = -1;
POINT raw_absolute{};
HANDLE raw_absolute_device{};
std::atomic<bool> work_pending{};
std::array<bool, KeySlots> physical_keys{}, injected_keys{};
ULONGLONG deadline{}, mouse_hook_tick{}, keyboard_hook_tick{}, raw_mouse_tick{}, raw_keyboard_tick{};
ULONGLONG next_desktop_check{};
bool awaiting_user_desktop{};
unsigned raw_mouse_count{}, raw_keyboard_count{};

UINT recovery_vk(int preset) {
    switch (preset) {
    case 1: return VK_HOME;
    case 2: return VK_END;
    case 3: return VK_PAUSE;
    default: return VK_F12;
    }
}

// Zero-syscall cached DPI lookup (safe inside WH_MOUSE_LL at 1000Hz!)
LONG scaled_deadzone(RECT const& area, bool vertical_edge) {
    if (corner_deadzone_dip <= 0) return 0;
    int dpi = 96;
    for (std::size_t i = 0; i < monitors.size() && i < monitor_dpis.size(); ++i) {
        if (monitors[i].left == area.left && monitors[i].top == area.top &&
            monitors[i].right == area.right && monitors[i].bottom == area.bottom) {
            dpi = vertical_edge ? monitor_dpis[i].first : monitor_dpis[i].second;
            break;
        }
    }
    LONG span = vertical_edge ? (area.right - area.left) : (area.bottom - area.top);
    LONG px = MulDiv(corner_deadzone_dip, dpi, 96);
    LONG max_dz = std::max(0L, span / 4);
    return std::clamp(px, 0L, max_dz);
}

std::int64_t counter() {
    LARGE_INTEGER value;
    QueryPerformanceCounter(&value);
    return value.QuadPart;
}
bool any_key(std::array<bool, KeySlots> const& keys) {
    return std::find(keys.begin(), keys.end(), true) != keys.end();
}
bool local_input_is_released() {
    // Only check actual mouse buttons and standard modifiers -- never stuck by missed hook key-ups or OEM/Fn phantom VK codes!
    constexpr int check_vks[] = {
        VK_LBUTTON, VK_RBUTTON, VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2,
        VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN
    };
    for (int vk : check_vks) {
        if (GetAsyncKeyState(vk) < 0) return false;
    }
    return true;
}
int normalize_axis(LONG v, LONG lo, LONG hi) {
    return static_cast<int>((static_cast<std::int64_t>(std::clamp(v, lo, hi - 1) - lo) *
        65535) / std::max(1L, hi - lo - 1));
}
LONG expand_axis(int value, LONG lo, LONG hi) {
    return static_cast<LONG>(lo + (static_cast<std::int64_t>(std::clamp(value, 0, 65535)) *
        (hi - lo - 1) + 32767) / 65535);
}
int normalize_for_dir(POINT pt, int dir) {
    return (dir == LD_DIR_TOP || dir == LD_DIR_BOTTOM)
        ? normalize_axis(pt.x, screen.left, screen.right)
        : normalize_axis(pt.y, screen.top, screen.bottom);
}
LONG expand_for_dir(int value, int dir) {
    return (dir == LD_DIR_TOP || dir == LD_DIR_BOTTOM)
        ? expand_axis(value, screen.left, screen.right)
        : expand_axis(value, screen.top, screen.bottom);
}

bool emit(Event item) {
    item.captured = item.captured ? item.captured : counter();
    if (capture.push(item)) {
        SetEvent(output);
        return true;
    }
    return false;
}
bool send(INPUT& event) {
    return SendInput(1, &event, sizeof(event)) == 1;
}
bool move_to(POINT point) {
    int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
    int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
    int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
    int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    if (w <= 0 || h <= 0) return false;
    INPUT event{};
    event.type = INPUT_MOUSE;
    event.mi = {static_cast<LONG>((2LL * (point.x - x) + 1) * 65536 / (2LL * w)),
        static_cast<LONG>((2LL * (point.y - y) + 1) * 65536 / (2LL * h)),
        0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0, InjectedMark};
    return send(event);
}

int normalize_key_slot(KBDLLHOOKSTRUCT const& event) {
    switch (event.vkCode) {
    case VK_LSHIFT:   return 0x2A;
    case VK_RSHIFT:   return 0x36;
    case VK_LCONTROL: return 0x1D;
    case VK_RCONTROL: return 0x11D;
    case VK_LMENU:    return 0x38;
    case VK_RMENU:    return 0x138;
    case VK_LWIN:     return 0x15B;
    case VK_RWIN:     return 0x15C;
    case VK_NUMLOCK:  return 0x45;
    case VK_SNAPSHOT: return 0x137;
    default: break;
    }
    int scan = static_cast<int>(event.scanCode & 255);
    bool ext = (event.flags & LLKHF_EXTENDED) != 0;
    if (scan == 0 || (ext && (scan == 0x2A || scan == 0x36))) return 0;
    return scan + (ext ? 256 : 0);
}

WORD explicit_vk_for_slot(int slot) {
    switch (slot) {
    case 0x2A:  return VK_LSHIFT;
    case 0x36:  return VK_RSHIFT;
    case 0x1D:  return VK_LCONTROL;
    case 0x11D: return VK_RCONTROL;
    case 0x38:  return VK_LMENU;
    case 0x138: return VK_RMENU;
    case 0x15B: return VK_LWIN;
    case 0x15C: return VK_RWIN;
    case 0x15D: return VK_APPS;
    case 0x45:  return VK_NUMLOCK;
    case 0x137: return VK_SNAPSHOT;
    case 0x147: return VK_HOME;
    case 0x148: return VK_UP;
    case 0x149: return VK_PRIOR;
    case 0x14B: return VK_LEFT;
    case 0x14D: return VK_RIGHT;
    case 0x14F: return VK_END;
    case 0x150: return VK_DOWN;
    case 0x151: return VK_NEXT;
    case 0x152: return VK_INSERT;
    case 0x153: return VK_DELETE;
    default:    return 0;
    }
}

bool send_key(int slot, bool down) {
    INPUT event{};
    event.type = INPUT_KEYBOARD;
    event.ki.wScan = static_cast<WORD>(slot & 255);
    bool extended = (slot & 256) != 0 && slot != 0x36 && slot != 0x2A && slot != 0x45;
    WORD explicit_vk = explicit_vk_for_slot(slot);
    if (explicit_vk != 0) {
        event.ki.wVk = explicit_vk;
        event.ki.dwFlags = (extended ? KEYEVENTF_EXTENDEDKEY : 0) | (down ? 0 : KEYEVENTF_KEYUP);
    } else {
        event.ki.dwFlags = KEYEVENTF_SCANCODE | (extended ? KEYEVENTF_EXTENDEDKEY : 0) |
            (down ? 0 : KEYEVENTF_KEYUP);
    }
    event.ki.dwExtraInfo = InjectedMark;
    return send(event);
}
bool send_button(int code, bool down) {
    constexpr DWORD downs[] = {MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_XDOWN, MOUSEEVENTF_XDOWN};
    constexpr DWORD ups[] = {MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_XUP, MOUSEEVENTF_XUP};
    INPUT event{};
    event.type = INPUT_MOUSE;
    event.mi.dwFlags = down ? downs[code] : ups[code];
    event.mi.mouseData = code < 3 ? 0 : code == 3 ? XBUTTON1 : XBUTTON2;
    event.mi.dwExtraInfo = InjectedMark;
    return send(event);
}
void discard_injection() {
    Event discarded{};
    while (injection.pop(discarded)) {}
}
void clear_local() {
    move_rem_x = move_rem_y = 0.0;
    inject_fail_streak = 0;
    edge_dwell_since = 0;
    edge_dwell_dir = -1;
    if (restore_pending) {
        restore_pending = false;
        edge_ready = false;
        reenter_after = GetTickCount64() + 250;
        const LONG inset = require_inward_motion ? 48 : 24;
        move_to(inside_edge_dir(monitors, expand_for_dir(exit_pos, exit_dir), exit_dir, inset));
    }
    for (int i = 0; i < KeySlots; ++i) {
        if (injected_keys[i] && send_key(i, false)) injected_keys[i] = false;
    }
    for (int i = 0; i < 5; ++i) {
        if ((injected_buttons & (1 << i)) && send_button(i, false))
            injected_buttons &= ~(1 << i);
    }
    discard_injection();
}
void end_input(int reason, bool inside_hook = false, bool returned_at_edge = false) {
    int prev = active_mode.exchange(ModeIdle);
    if (prev == ModeCapturing) {
        require_inward_motion = !returned_at_edge;
        restore_pending = true;
    }
    if (reason != 0) {
        incident.store((GetTickCount64() << 8) | static_cast<ULONGLONG>(reason));
        SetEvent(output);
    }
    if (inside_hook) {
        if (!work_posted) work_posted = PostMessageW(window.load(), WorkMessage, 1, 0) != FALSE;
    } else {
        clear_local();
    }
}
int current_live_mode() {
    int m = active_mode.load();
    if (m == ModeIdle) return ModeIdle;
    if (GetTickCount64() < deadline) return m;
    end_input(1, true);
    return ModeIdle;
}
bool output_or_release(Event event) {
    if (emit(event)) return true;
    end_input(2, true);
    return false;
}

void register_recovery_hotkey(HWND hwnd) {
    if (hotkey_available.exchange(false)) UnregisterHotKey(hwnd, 1);
    hotkey_available.store(RegisterHotKey(hwnd, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, recovery_vk(hotkey_preset)) != FALSE);
}

int hit_test_crossing_edge(POINT pt, int mask) {
    if (mask == 0 || monitors.empty()) return -1;
    for (int dir = 0; dir < 4; ++dir) {
        if ((mask & (1 << dir)) == 0) continue;
        bool vert = (dir == LD_DIR_TOP || dir == LD_DIR_BOTTOM);
        const auto& area = outer_monitor_dir(monitors, vert ? pt.x : pt.y, dir);
        LONG dz = scaled_deadzone(area, vert);
        bool at_edge = false;
        bool in_band = false;
        switch (dir) {
        case LD_DIR_LEFT:
            at_edge = pt.x <= area.left;
            in_band = pt.y >= area.top + dz && pt.y < area.bottom - dz;
            break;
        case LD_DIR_RIGHT:
            at_edge = pt.x >= area.right - 1;
            in_band = pt.y >= area.top + dz && pt.y < area.bottom - dz;
            break;
        case LD_DIR_TOP:
            at_edge = pt.y <= area.top;
            in_band = pt.x >= area.left + dz && pt.x < area.right - dz;
            break;
        default:
            at_edge = pt.y >= area.bottom - 1;
            in_band = pt.x >= area.left + dz && pt.x < area.right - dz;
            break;
        }
        if (at_edge && in_band) return dir;
    }
    return -1;
}

bool is_away_from_all_edges(POINT pt, int mask, LONG rearm_distance) {
    if (mask == 0 || monitors.empty()) return true;
    for (int dir = 0; dir < 4; ++dir) {
        if ((mask & (1 << dir)) == 0) continue;
        bool vert = (dir == LD_DIR_TOP || dir == LD_DIR_BOTTOM);
        const auto& area = outer_monitor_dir(monitors, vert ? pt.x : pt.y, dir);
        switch (dir) {
        case LD_DIR_LEFT:   if (pt.x < area.left + rearm_distance) return false; break;
        case LD_DIR_RIGHT:  if (pt.x > area.right - rearm_distance) return false; break;
        case LD_DIR_TOP:    if (pt.y < area.top + rearm_distance) return false; break;
        default:            if (pt.y > area.bottom - rearm_distance) return false; break;
        }
    }
    return true;
}

LRESULT CALLBACK keyboard_proc(int code, WPARAM wparam, LPARAM value) {
    if (code == HC_ACTION) {
        auto const& event = *reinterpret_cast<KBDLLHOOKSTRUCT const*>(value);
        keyboard_hook_tick = GetTickCount64();
        raw_keyboard_count = 0;
        if ((event.flags & LLKHF_INJECTED) == 0) {
            bool down = (event.flags & LLKHF_UP) == 0;
            int slot = normalize_key_slot(event);
            if (slot > 0 && slot < KeySlots) physical_keys[slot] = down;
            int m = current_live_mode();
            if (m != ModeIdle) {
                bool ctrl_alt = (physical_keys[0x1d] || physical_keys[0x11d]) &&
                    (physical_keys[0x38] || physical_keys[0x138]);
                if (m == ModeInjecting || (ctrl_alt && (event.vkCode == recovery_vk(hotkey_preset) || event.vkCode == VK_F12))) {
                    end_input(3, true);
                    if (m == ModeCapturing) return 1;
                } else if (slot > 0 && slot < KeySlots) {
                    if (output_or_release({Key, slot, down, 0, 0, 0})) return 1;
                } else if (m == ModeCapturing) {
                    return 1;
                }
            }
        }
    }
    return CallNextHookEx(nullptr, code, wparam, value);
}

int mouse_button(WPARAM message, DWORD data) {
    switch (message) {
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: return 0;
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: return 1;
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: return 2;
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: return HIWORD(data) == XBUTTON1 ? 3 : 4;
    default: return -1;
    }
}

LRESULT CALLBACK mouse_proc(int code, WPARAM message, LPARAM value) {
    if (code != HC_ACTION) return CallNextHookEx(nullptr, code, message, value);
    auto const& event = *reinterpret_cast<MSLLHOOKSTRUCT const*>(value);
    mouse_hook_tick = GetTickCount64();
    raw_mouse_count = 0;
    if ((event.flags & LLMHF_INJECTED) != 0)
        return CallNextHookEx(nullptr, code, message, value);
    int button = mouse_button(message, event.mouseData);
    int m = current_live_mode();
    if (m == ModeInjecting) {
        end_input(3, true);
    } else if (m == ModeCapturing) {
        if (message == WM_MOUSEMOVE || button >= 0 || message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL)
            return 1;
    } else if (!lock_local && neighbor_mask != 0 && message == WM_MOUSEMOVE) {
        const LONG rearm_distance = require_inward_motion ? 96 : 12;
        if (is_away_from_all_edges(event.pt, neighbor_mask, rearm_distance)) {
            edge_ready = true;
            require_inward_motion = false;
        }
        int hit = hit_test_crossing_edge(event.pt, neighbor_mask);
        if (hit < 0) {
            edge_dwell_since = 0;
            edge_dwell_dir = -1;
        } else if (edge_ready && mouse_hook_tick >= reenter_after && mouse_hook_tick >= retry_edge_after) {
            if (edge_delay_ms <= 0) {
                edge_ready = !PostMessageW(window.load(), EdgeMessage, normalize_for_dir(event.pt, hit), hit);
            } else {
                if (edge_dwell_dir != hit || edge_dwell_since == 0) {
                    edge_dwell_dir = hit;
                    edge_dwell_since = mouse_hook_tick;
                } else if (mouse_hook_tick - edge_dwell_since >= static_cast<ULONGLONG>(edge_delay_ms)) {
                    edge_dwell_since = 0;
                    edge_dwell_dir = -1;
                    edge_ready = !PostMessageW(window.load(), EdgeMessage, normalize_for_dir(event.pt, hit), hit);
                }
            }
        }
    }
    return CallNextHookEx(nullptr, code, message, value);
}

bool on_default_desktop() {
    auto desktop = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!desktop) return false;
    wchar_t name[32]{};
    DWORD bytes = 0;
    auto okay = GetUserObjectInformationW(desktop, UOI_NAME, name, sizeof(name), &bytes);
    CloseDesktop(desktop);
    return okay && CompareStringOrdinal(name, -1, L"Default", -1, TRUE) == CSTR_EQUAL;
}
bool install_hooks() {
    if (mouse) UnhookWindowsHookEx(mouse);
    if (keyboard) UnhookWindowsHookEx(keyboard);
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(&keyboard_proc), &module)) return false;
    mouse = SetWindowsHookExW(WH_MOUSE_LL, mouse_proc, module, 0);
    keyboard = SetWindowsHookExW(WH_KEYBOARD_LL, keyboard_proc, module, 0);
    mouse_hook_tick = keyboard_hook_tick = GetTickCount64();
    raw_mouse_count = raw_keyboard_count = 0;
    return mouse && keyboard;
}

bool apply(Event const& event) {
    switch (event.kind) {
    case Motion: {
        int dx = event.a;
        int dy = event.b;
        if (sensitivity_percent != 100) {
            double sx = event.a * (sensitivity_percent / 100.0) + move_rem_x;
            double sy = event.b * (sensitivity_percent / 100.0) + move_rem_y;
            dx = static_cast<int>(std::trunc(sx));
            dy = static_cast<int>(std::trunc(sy));
            move_rem_x = sx - dx;
            move_rem_y = sy - dy;
        }
        LONG raw_x = cursor.x + dx;
        LONG raw_y = cursor.y + dy;
        LONG clamped_x = std::clamp(raw_x, screen.left, screen.right - 1);
        LONG clamped_y = std::clamp(raw_y, screen.top, screen.bottom - 1);

        // Arm return once cursor moves inward from entry edge
        {
            bool entry_vert = (inject_entry_dir == LD_DIR_TOP || inject_entry_dir == LD_DIR_BOTTOM);
            const auto& entry_area = outer_monitor_dir(monitors, entry_vert ? clamped_x : clamped_y, inject_entry_dir);
            LONG inward = 0;
            LONG span = entry_vert ? (entry_area.bottom - entry_area.top) : (entry_area.right - entry_area.left);
            switch (inject_entry_dir) {
            case LD_DIR_LEFT:   inward = raw_x - entry_area.left; break;
            case LD_DIR_RIGHT:  inward = (entry_area.right - 1) - raw_x; break;
            case LD_DIR_TOP:    inward = raw_y - entry_area.top; break;
            default:            inward = (entry_area.bottom - 1) - raw_y; break;
            }
            if (inward >= std::min(48L, span / 4)) return_armed = true;
        }

        // Check all allowed exit edges (returning home OR crossing onward to a 3rd adjacent peer on the 3x4 grid!)
        int pushed_dir = -1;
        LONG pushed_amt = 0;
        if (GetTickCount64() >= return_after && injected_buttons == 0 && !any_key(injected_keys)) {
            for (int dir = 0; dir < 4; ++dir) {
                if ((inject_exit_mask & (1 << dir)) == 0) continue;
                if (dir == inject_entry_dir && !return_armed) continue;
                bool vert = (dir == LD_DIR_TOP || dir == LD_DIR_BOTTOM);
                const auto& area = outer_monitor_dir(monitors, vert ? clamped_x : clamped_y, dir);
                LONG dz = scaled_deadzone(area, vert);
                LONG overflow = 0;
                bool moving_out = false;
                bool in_band = false;
                switch (dir) {
                case LD_DIR_LEFT:
                    overflow = area.left - raw_x;
                    moving_out = dx < 0;
                    in_band = clamped_y >= area.top + dz && clamped_y < area.bottom - dz;
                    break;
                case LD_DIR_RIGHT:
                    overflow = raw_x - (area.right - 1);
                    moving_out = dx > 0;
                    in_band = clamped_y >= area.top + dz && clamped_y < area.bottom - dz;
                    break;
                case LD_DIR_TOP:
                    overflow = area.top - raw_y;
                    moving_out = dy < 0;
                    in_band = clamped_x >= area.left + dz && clamped_x < area.right - dz;
                    break;
                default:
                    overflow = raw_y - (area.bottom - 1);
                    moving_out = dy > 0;
                    in_band = clamped_x >= area.left + dz && clamped_x < area.right - dz;
                    break;
                }
                if (overflow > 0 && moving_out && in_band && overflow > pushed_amt) {
                    pushed_amt = overflow;
                    pushed_dir = dir;
                }
            }
        }

        if (pushed_dir >= 0) {
            if (return_dir != pushed_dir) { return_dir = pushed_dir; return_pressure = 0; }
            return_pressure += static_cast<int>(pushed_amt);
            if (return_pressure > 6) {
                POINT exitPt{clamped_x, clamped_y};
                auto queued = emit({Returned, normalize_for_dir(exitPt, pushed_dir), pushed_dir, 0, event.sequence, 0});
                end_input(queued ? 0 : 2);
                return true;
            }
        } else {
            return_pressure = 0;
            return_dir = -1;
        }

        cursor = on_desktop(monitors, {clamped_x, clamped_y});
        return move_to(cursor);
    }
    case Key:
        if (event.a <= 0 || event.a >= KeySlots || (event.a & 255) == 0 || (event.b != 0 && event.b != 1))
            return false;
        if (!send_key(event.a, event.b != 0)) return false;
        injected_keys[event.a] = event.b != 0;
        return true;
    case Button:
        if (event.a < 0 || event.a >= 5 || (event.b != 0 && event.b != 1)) return false;
        if (!send_button(event.a, event.b != 0)) return false;
        if (event.b) injected_buttons |= 1 << event.a;
        else injected_buttons &= ~(1 << event.a);
        return true;
    case Wheel: {
        INPUT wheel{};
        wheel.type = INPUT_MOUSE;
        wheel.mi.mouseData = static_cast<DWORD>(event.a);
        wheel.mi.dwFlags = event.b ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
        wheel.mi.dwExtraInfo = InjectedMark;
        return send(wheel);
    }
    default: return false;
    }
}

void handle_injection() {
    work_pending.store(false);
    Event item{};
    while (current_live_mode() == ModeInjecting && injection.pop(item)) {
        if (!apply(item)) {
            if (++inject_fail_streak >= 4) {
                awaiting_user_desktop = !on_default_desktop();
                end_input(awaiting_user_desktop ? 11 : 10);
                break;
            }
            continue;
        }
        inject_fail_streak = 0;
        if (active_mode.load() == ModeInjecting && !emit({Applied, 0, 0, 0, item.sequence, item.captured})) {
            end_input(2);
            break;
        }
    }
}

BOOL CALLBACK collect_monitor(HMONITOR, HDC, LPRECT bounds, LPARAM state) {
    reinterpret_cast<std::vector<RECT>*>(state)->push_back(*bounds);
    return TRUE;
}
bool refresh_screen() {
    std::vector<RECT> updated;
    MONITORINFO info{sizeof(info)};
    if (!EnumDisplayMonitors(nullptr, nullptr, collect_monitor, reinterpret_cast<LPARAM>(&updated)) ||
        updated.empty() || !GetMonitorInfoW(MonitorFromPoint(POINT{0, 0}, MONITOR_DEFAULTTOPRIMARY), &info))
        return false;
    std::vector<std::pair<int, int>> dpis;
    dpis.reserve(updated.size());
    for (const auto& area : updated) {
        POINT mid{(area.left + area.right) / 2, (area.top + area.bottom) / 2};
        UINT dx = 96, dy = 96;
        if (auto mon = MonitorFromPoint(mid, MONITOR_DEFAULTTONEAREST)) {
            if (FAILED(GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, &dx, &dy))) { dx = 96; dy = 96; }
        }
        dpis.emplace_back(static_cast<int>(dx), static_cast<int>(dy));
    }
    monitors.swap(updated);
    monitor_dpis.swap(dpis);
    primary = info.rcMonitor;
    screen = primary;
    for (const auto& area : monitors) UnionRect(&screen, &screen, &area);
    return true;
}

void capture_raw_mouse(RAWMOUSE const& raw, HANDLE device) {
    int dx = raw.lLastX;
    int dy = raw.lLastY;
    if (raw.usFlags & MOUSE_MOVE_ABSOLUTE) {
        const auto& area = (raw.usFlags & MOUSE_VIRTUAL_DESKTOP) ? screen : primary;
        auto x = area.left + static_cast<LONG>(raw.lLastX * static_cast<std::int64_t>(area.right - area.left - 1) / 65535);
        auto y = area.top + static_cast<LONG>(raw.lLastY * static_cast<std::int64_t>(area.bottom - area.top - 1) / 65535);
        if (has_raw_absolute && device == raw_absolute_device) {
            dx = x - raw_absolute.x;
            dy = y - raw_absolute.y;
        } else dx = dy = 0;
        raw_absolute = {x, y};
        raw_absolute_device = device;
        has_raw_absolute = true;
    }
    if ((dx || dy) && !output_or_release({Motion, dx, dy, 0, 0, 0})) return;
    constexpr USHORT down[] = {RI_MOUSE_LEFT_BUTTON_DOWN, RI_MOUSE_RIGHT_BUTTON_DOWN, RI_MOUSE_MIDDLE_BUTTON_DOWN,
        RI_MOUSE_BUTTON_4_DOWN, RI_MOUSE_BUTTON_5_DOWN};
    constexpr USHORT up[] = {RI_MOUSE_LEFT_BUTTON_UP, RI_MOUSE_RIGHT_BUTTON_UP, RI_MOUSE_MIDDLE_BUTTON_UP,
        RI_MOUSE_BUTTON_4_UP, RI_MOUSE_BUTTON_5_UP};
    auto flags = raw.usButtonFlags;
    for (int i = 0; i < 5; ++i) {
        if ((flags & down[i]) && !output_or_release({Button, i, 1, 0, 0, 0})) return;
        if ((flags & up[i]) && !output_or_release({Button, i, 0, 0, 0, 0})) return;
    }
    if (flags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL))
        output_or_release({Wheel, static_cast<SHORT>(raw.usButtonData), (flags & RI_MOUSE_HWHEEL) != 0, 0, 0, 0});
}

void read_raw(LPARAM value) {
    RAWINPUT raw{};
    UINT size = sizeof(raw);
    if (GetRawInputData(reinterpret_cast<HRAWINPUT>(value), RID_INPUT, &raw, &size,
        sizeof(RAWINPUTHEADER)) == static_cast<UINT>(-1)) return;
    auto now = GetTickCount64();
    if (raw.header.dwType == RIM_TYPEMOUSE) {
        if (raw.data.mouse.ulExtraInformation == static_cast<ULONG>(InjectedMark)) return;
        raw_mouse_tick = now;
        if (raw.header.hDevice) ++raw_mouse_count;
        if (current_live_mode() == ModeCapturing) capture_raw_mouse(raw.data.mouse, raw.header.hDevice);
    } else if (raw.header.dwType == RIM_TYPEKEYBOARD) {
        if (raw.data.keyboard.ExtraInformation == static_cast<ULONG>(InjectedMark)) return;
        raw_keyboard_tick = now;
        if (raw.header.hDevice) ++raw_keyboard_count;
    }
}

LRESULT CALLBACK procedure(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    switch (message) {
    case CommandMessage:
        switch (wparam) {
        case Prepare:
            return active_mode.load() == ModeIdle && !lock_local && !awaiting_user_desktop && on_default_desktop();
        case Activate: {
            if (!mouse || !keyboard || active_mode.load() != ModeIdle || lock_local ||
                awaiting_user_desktop || !refresh_screen() || !on_default_desktop()) return 0;
            std::uint32_t packed = static_cast<std::uint32_t>(lparam);
            int target_mode = static_cast<int>((packed >> 20) & 3);
            int dir = static_cast<int>((packed >> 16) & 3);
            int pos = static_cast<int>(packed & 0xFFFF);
            int emask = static_cast<int>((packed >> 24) & 15);
            if (target_mode == 0) target_mode = ModeInjecting; // Backward compatibility for tests calling ld_activate(pos)
            if (target_mode == ModeCapturing) {
                if (!local_input_is_released()) return 0;
                discard_injection();
                move_rem_x = move_rem_y = 0.0;
                edge_dwell_since = 0;
                edge_dwell_dir = -1;
                exit_dir = dir;
                exit_pos = std::clamp(pos, 0, 65535);
                parked = {(primary.left + primary.right) / 2, (primary.top + primary.bottom) / 2};
                if (!move_to(parked) && !SetCursorPos(parked.x, parked.y)) return 0;
                physical_keys.fill(false);
                has_raw_absolute = false;
                edge_sent_tick = 0;
                deadline = GetTickCount64() + LeaseMilliseconds;
                next_desktop_check = GetTickCount64() + 100;
                active_mode.store(ModeCapturing);
                return 1;
            } else {
                if (injected_buttons || any_key(injected_keys)) return 0;
                discard_injection();
                move_rem_x = move_rem_y = 0.0;
                inject_fail_streak = 0;
                edge_dwell_since = 0;
                edge_dwell_dir = -1;
                inject_entry_dir = dir;
                inject_exit_mask = (emask != 0 ? emask : (1 << dir)) | (1 << dir);
                cursor = inside_edge_dir(monitors, expand_for_dir(std::clamp(pos, 0, 65535), dir), dir, 13);
                if (!move_to(cursor)) return 0;
                physical_keys.fill(false);
                has_raw_absolute = false;
                return_armed = false;
                return_pressure = 0;
                return_dir = -1;
                return_after = GetTickCount64() + 180;
                deadline = GetTickCount64() + LeaseMilliseconds;
                next_desktop_check = GetTickCount64() + 100;
                active_mode.store(ModeInjecting);
                return 1;
            }
        }
        case Renew:
            if (current_live_mode() == ModeIdle) return 0;
            deadline = GetTickCount64() + LeaseMilliseconds;
            return 1;
        case Release: {
            int arg = static_cast<int>(lparam);
            bool was_capturing = active_mode.load() == ModeCapturing;
            if (was_capturing && arg >= 0) {
                exit_pos = std::clamp(arg & 0xFFFF, 0, 65535);
                if (arg > 0xFFFF) exit_dir = (arg >> 16) & 3;
            }
            end_input(0, false, arg >= 0);
            if (!was_capturing) {
                // Failed/aborted crossing release while still ModeIdle: NEVER leave edge_ready wedged!
                edge_ready = true;
                require_inward_motion = false;
                edge_dwell_since = 0;
                edge_dwell_dir = -1;
                edge_sent_tick = 0;
                retry_edge_after = GetTickCount64() + 150;
            }
            return 1;
        }
        case Configure: {
            LiveConfig next;
            {
                std::scoped_lock lock(config_mutex);
                next = pending_config;
            }
            if (next.lock_local && active_mode.load() != ModeIdle) {
                end_input(0);
            }
            refresh_screen();
            neighbor_mask = next.neighbor_mask & 15;
            lock_local = next.lock_local;
            edge_delay_ms = next.edge_delay_ms;
            corner_deadzone_dip = next.corner_deadzone_dip;
            sensitivity_percent = next.sensitivity_percent;
            edge_dwell_since = 0;
            edge_dwell_dir = -1;
            edge_sent_tick = 0;
            edge_ready = true;
            require_inward_motion = false;
            if (hotkey_preset != next.hotkey_preset) {
                hotkey_preset = next.hotkey_preset;
                register_recovery_hotkey(hwnd);
            }
            return 1;
        }
        case Quit:
            end_input(0);
            PostQuitMessage(0);
            return 1;
        }
        break;
    case EdgeMessage:
        if (active_mode.load() == ModeIdle && !lock_local && on_default_desktop() && local_input_is_released()) {
            edge_sent_tick = GetTickCount64();
            output_or_release({Edge, static_cast<int>(wparam), static_cast<int>(lparam) & 3, 0, 0, 0});
        } else {
            edge_ready = true;
            edge_sent_tick = 0;
            retry_edge_after = GetTickCount64() + 100;
        }
        return 0;
    case WorkMessage:
        if (wparam == 1) {
            work_posted = false;
            if (active_mode.load() == ModeIdle) clear_local();
        }
        else handle_injection();
        return 0;
    case WM_INPUT: read_raw(lparam); break;
    case WM_TIMER: {
        int m = current_live_mode();
        if (m == ModeIdle && (restore_pending || injected_buttons || any_key(injected_keys))) clear_local();
        auto now = GetTickCount64();
        // Self-healing watchdog: if an Edge event did not transition into ModeCapturing within 900ms, never leave edge_ready wedged!
        if (m == ModeIdle && !edge_ready && edge_sent_tick != 0 && now - edge_sent_tick >= 900) {
            edge_ready = true;
            edge_sent_tick = 0;
        }
        if (m == ModeIdle && !lock_local && neighbor_mask != 0 && edge_ready && edge_dwell_since != 0 &&
            edge_dwell_dir >= 0 && edge_delay_ms > 0 && now - edge_dwell_since >= static_cast<ULONGLONG>(edge_delay_ms) &&
            now >= reenter_after && now >= retry_edge_after) {
            POINT pt{};
            if (GetCursorPos(&pt)) {
                int hit = hit_test_crossing_edge(pt, neighbor_mask);
                if (hit == edge_dwell_dir) {
                    edge_dwell_since = 0;
                    edge_dwell_dir = -1;
                    edge_ready = !PostMessageW(hwnd, EdgeMessage, normalize_for_dir(pt, hit), hit);
                } else {
                    edge_dwell_since = 0;
                    edge_dwell_dir = -1;
                }
            }
        }
        // Secure prompts and session changes must never receive queued remote input.
        // Keep the broker alive. Re-arm the normal desktop for a fresh edge crossing.
        if ((m != ModeIdle || awaiting_user_desktop) && now >= next_desktop_check) {
            next_desktop_check = now + 150;
            if (!on_default_desktop()) {
                awaiting_user_desktop = true;
                if (m != ModeIdle) end_input(11);
                return 0;
            }
            if (awaiting_user_desktop && m == ModeIdle) {
                clear_local();
                refresh_screen();
                awaiting_user_desktop = !install_hooks();
                edge_ready = !awaiting_user_desktop;
                edge_dwell_since = edge_sent_tick = 0;
                edge_dwell_dir = -1;
                reenter_after = now + 250;
            }
        }
        auto mouse_missing = raw_mouse_count >= 6 && now - raw_mouse_tick < 150 && now - mouse_hook_tick > 300;
        auto keyboard_missing = raw_keyboard_count >= 4 && now - raw_keyboard_tick < 150 && now - keyboard_hook_tick > 300;
        if (mouse_missing || keyboard_missing) {
            if (m != ModeIdle) end_input(mouse_missing ? 8 : 9);
            install_hooks();
        }
        return 0;
    }
    case WM_DISPLAYCHANGE:
        end_input(6);
        refresh_screen();
        break;
    case WM_HOTKEY:
        if (active_mode.load() != ModeIdle) end_input(3);
        return 0;
    case WM_WTSSESSION_CHANGE:
        if (wparam == WTS_SESSION_LOCK || wparam == WTS_SESSION_LOGOFF ||
            wparam == WTS_CONSOLE_DISCONNECT || wparam == WTS_REMOTE_DISCONNECT)
            end_input(6);
        if (wparam == WTS_SESSION_UNLOCK || wparam == WTS_CONSOLE_CONNECT) {
            refresh_screen();
            install_hooks();
        }
        return 0;
    case WM_POWERBROADCAST:
        if (wparam == PBT_APMSUSPEND) end_input(6);
        break;
    }
    return DefWindowProcW(hwnd, message, wparam, lparam);
}

DWORD WINAPI worker(void*) {
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    HINSTANCE instance = GetModuleHandleW(nullptr);
    WNDCLASSW cls{};
    cls.lpfnWndProc = procedure;
    cls.hInstance = instance;
    cls.lpszClassName = L"LanDesk.Input.MessageThread";
    if (!RegisterClassW(&cls) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS) {
        SetEvent(ready);
        return 1;
    }
    HWND hwnd = CreateWindowExW(0, cls.lpszClassName, L"", 0, 0, 0, 0, 0, nullptr, nullptr, instance, nullptr);
    RAWINPUTDEVICE devices[] = {{1, 2, RIDEV_INPUTSINK, hwnd}, {1, 6, RIDEV_INPUTSINK, hwnd}};
    if (!hwnd || !RegisterRawInputDevices(devices, 2, sizeof(RAWINPUTDEVICE)) ||
        !WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION) ||
        !refresh_screen() || !install_hooks() || !SetTimer(hwnd, 1, 25, nullptr)) {
        if (mouse) { UnhookWindowsHookEx(mouse); mouse = nullptr; }
        if (keyboard) { UnhookWindowsHookEx(keyboard); keyboard = nullptr; }
        if (hwnd) DestroyWindow(hwnd);
        SetEvent(ready);
        return 1;
    }
    register_recovery_hotkey(hwnd);
    window.store(hwnd);
    SetEvent(ready);
    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) DispatchMessageW(&msg);
    end_input(0);
    if (hotkey_available.exchange(false)) UnregisterHotKey(hwnd, 1);
    WTSUnRegisterSessionNotification(hwnd);
    UnhookWindowsHookEx(mouse);
    UnhookWindowsHookEx(keyboard);
    mouse = nullptr;
    keyboard = nullptr;
    window.store(nullptr);
    DestroyWindow(hwnd);
    return 0;
}

bool command(Command operation, int value = 0) {
    auto hwnd = window.load();
    if (!hwnd) return false;
    DWORD_PTR reply = 0;
    return SendMessageTimeoutW(hwnd, CommandMessage, operation, value,
        SMTO_ABORTIFHUNG | SMTO_BLOCK, 1000, &reply) && reply == 1;
}

int start_internal(int /*unused_role*/, int initial_mask, bool require_elevated) {
    if (thread) return 0;
    if (require_elevated) {
        HANDLE token = nullptr;
        TOKEN_ELEVATION elevated{};
        DWORD used = 0;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return 0;
        auto okay = GetTokenInformation(token, TokenElevation, &elevated, sizeof(elevated), &used);
        CloseHandle(token);
        if (!okay || !elevated.TokenIsElevated) return 0;
    }
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    active_mode.store(ModeIdle);
    neighbor_mask = initial_mask & 15;
    lock_local = false;
    edge_delay_ms = 60;
    corner_deadzone_dip = 48;
    sensitivity_percent = 100;
    hotkey_preset = 1;
    edge_dwell_since = 0;
    edge_dwell_dir = -1;
    edge_sent_tick = 0;
    edge_ready = true;
    require_inward_motion = false;
    physical_keys.fill(false);
    injected_keys.fill(false);
    injected_buttons = 0;
    move_rem_x = move_rem_y = 0.0;
    {
        std::scoped_lock lock(config_mutex);
        pending_config = {neighbor_mask, lock_local, edge_delay_ms, corner_deadzone_dip, sensitivity_percent, hotkey_preset};
    }
    ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    output = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!ready || !output) return 0;
    thread = CreateThread(nullptr, 0, worker, nullptr, 0, nullptr);
    if (!thread) return 0;
    SetThreadPriority(thread, THREAD_PRIORITY_ABOVE_NORMAL);
    return WaitForSingleObject(ready, 3000) == WAIT_OBJECT_0 && window.load();
}
}

#define LD_EXPORT extern "C" __declspec(dllexport)
LD_EXPORT int ld_start_granted(int is_controller, int initial_mask) {
    return start_internal(is_controller, initial_mask, true);
}
LD_EXPORT int ld_start_standard(int is_controller, int initial_mask) {
    return start_internal(is_controller, initial_mask, false);
}
LD_EXPORT int ld_configure(int mask, int lock_local_mode, int delay_ms,
    int deadzone_dip, int sensitivity, int hotkey) {
    if (!thread || mask < 0 || mask > 15 || delay_ms < 0 || delay_ms > 500 || deadzone_dip < 0 || deadzone_dip > 160 ||
        sensitivity < 25 || sensitivity > 300 || hotkey < 0 || hotkey > 3)
        return 0;
    {
        std::scoped_lock lock(config_mutex);
        pending_config = {mask, lock_local_mode != 0, delay_ms, deadzone_dip, sensitivity, hotkey};
    }
    return command(Configure, 0);
}
LD_EXPORT void ld_stop() {
    if (!thread) return;
    command(Quit);
    if (WaitForSingleObject(thread, 2500) == WAIT_OBJECT_0) {
        CloseHandle(thread); thread = nullptr;
        CloseHandle(ready); ready = nullptr;
        CloseHandle(output); output = nullptr;
    }
}
LD_EXPORT int ld_wait(unsigned milliseconds) { return WaitForSingleObject(output, milliseconds) == WAIT_OBJECT_0; }
LD_EXPORT int ld_next(Event* event) { return event && capture.pop(*event); }
LD_EXPORT int ld_fault(ULONGLONG* tick) {
    const auto stamp = incident.exchange(0);
    if (tick) *tick = stamp >> 8;
    return static_cast<int>(stamp & 255);
}
LD_EXPORT int ld_activate(int packed) { return command(Activate, packed); }
LD_EXPORT int ld_renew() { return command(Renew); }
LD_EXPORT int ld_prepare() { return command(Prepare); }
LD_EXPORT int ld_release(int packed) { return command(Release, packed); }
LD_EXPORT int ld_is_active() { return active_mode.load(); }
LD_EXPORT int ld_hotkey_available() { return hotkey_available.load(); }
LD_EXPORT int ld_inject(Event const* event) {
    if (!event || event->a < -65535 || event->a > 65535 || event->b < -65535 || event->b > 65535)
        return -1;
    if (active_mode.load() != ModeInjecting) return 0;
    if (!injection.push(*event)) return -1;
    if (work_pending.exchange(true) || PostMessageW(window.load(), WorkMessage, 0, 0)) return 1;
    work_pending.store(false);
    return -1;
}
