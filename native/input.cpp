#include <windows.h>
#include <wtsapi32.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <vector>
#include "desktop_layout.h"

namespace {
constexpr ULONG_PTR InjectedMark = 0x4c4445534bULL;
constexpr UINT CommandMessage = WM_APP + 1;
constexpr UINT WorkMessage = WM_APP + 2;
constexpr UINT EdgeMessage = WM_APP + 3;
constexpr auto LeaseMilliseconds = 1500ULL;
constexpr int KeySlots = 512;

enum EventKind : int { Edge = 1, Motion, Button, Wheel, Key, Returned, Applied };
enum Command : int { Activate = 1, Renew, Release, Quit, Prepare };
struct Event {
    int kind, a, b, c;
    std::uint64_t sequence;
    std::int64_t captured;
};
static_assert(sizeof(Event) == 32);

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

Ring<Event, 1024> capture;
Ring<Event, 512> injection;
std::atomic<HWND> window{};
std::atomic<bool> active{};
std::atomic<bool> hotkey_available{};
std::atomic<ULONGLONG> incident{};
HANDLE ready{}, output{}, thread{};
HHOOK keyboard{}, mouse{};
bool controller{}, right_side{}, elevated_input{};
RECT screen{}, primary{};
std::vector<RECT> monitors;
HWND last_foreground{};
bool foreground_checked{};
POINT parked{}, cursor{};
int exit_y{}, injected_buttons{}, return_pressure{};
bool edge_ready = true, work_posted = false, restore_pending = false, require_inward_motion = false;
bool return_armed = false, has_raw_absolute = false;
ULONGLONG reenter_after{}, return_after{};
ULONGLONG retry_edge_after{};
POINT raw_absolute{};
HANDLE raw_absolute_device{};
std::atomic<bool> work_pending{};
std::array<bool, KeySlots> physical_keys{}, injected_keys{};
ULONGLONG deadline{}, mouse_hook_tick{}, keyboard_hook_tick{}, raw_mouse_tick{}, raw_keyboard_tick{};
ULONGLONG next_desktop_check{};
unsigned raw_mouse_count{}, raw_keyboard_count{};

std::int64_t counter() {
    LARGE_INTEGER value;
    QueryPerformanceCounter(&value);
    return value.QuadPart;
}
bool any_key(std::array<bool, KeySlots> const& keys) {
    return std::find(keys.begin(), keys.end(), true) != keys.end();
}
bool local_input_is_released() {
    // A release may have happened on another desktop while our hooks were paused.
    for (int key = 1; key < 255; ++key) {
        if (GetAsyncKeyState(key) < 0) return false;
    }
    return true;
}
int normalize_y(LONG y) {
    return static_cast<int>((static_cast<std::int64_t>(std::clamp(y, screen.top, screen.bottom - 1) - screen.top) *
        65535) / std::max(1L, screen.bottom - screen.top - 1));
}
int expand_y(int value) {
    return static_cast<int>(screen.top + (static_cast<std::int64_t>(std::clamp(value, 0, 65535)) *
        (screen.bottom - screen.top - 1) + 32767) / 65535);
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
bool send_key(int slot, bool down) {
    INPUT event{};
    event.type = INPUT_KEYBOARD;
    event.ki.wScan = static_cast<WORD>(slot & 255);
    event.ki.dwFlags = KEYEVENTF_SCANCODE | (slot & 256 ? KEYEVENTF_EXTENDEDKEY : 0) |
        (down ? 0 : KEYEVENTF_KEYUP);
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
    if (controller && restore_pending) {
        restore_pending = false;
        edge_ready = false;
        reenter_after = GetTickCount64() + 250;
        const LONG inset = require_inward_motion ? 48 : 24;
        move_to(inside_edge(monitors, expand_y(exit_y), right_side, inset));
    }
    if (!controller) {
        foreground_checked = false;
        last_foreground = nullptr;
        for (int i = 0; i < KeySlots; ++i) {
            if (injected_keys[i] && send_key(i, false)) injected_keys[i] = false;
        }
        for (int i = 0; i < 5; ++i) {
            if ((injected_buttons & (1 << i)) && send_button(i, false))
                injected_buttons &= ~(1 << i);
        }
    }
    discard_injection();
}
void end_input(int reason, bool inside_hook = false, bool returned_at_edge = false) {
    if (active.exchange(false) && controller) {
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
bool lease_alive() {
    if (!active.load()) return false;
    if (GetTickCount64() < deadline) return true;
    end_input(1, true);
    return false;
}
bool output_or_release(Event event) {
    if (emit(event)) return true;
    end_input(2, true);
    return false;
}

LRESULT CALLBACK keyboard_proc(int code, WPARAM wparam, LPARAM value) {
    if (code == HC_ACTION) {
        auto const& event = *reinterpret_cast<KBDLLHOOKSTRUCT const*>(value);
        // Injected input still proves Windows is calling this hook.
        keyboard_hook_tick = GetTickCount64();
        raw_keyboard_count = 0;
        if ((event.flags & LLKHF_INJECTED) == 0) {
            bool down = (event.flags & LLKHF_UP) == 0;
            int slot = static_cast<int>(event.scanCode & 255) + (event.flags & LLKHF_EXTENDED ? 256 : 0);
            physical_keys[slot] = down;
            if (lease_alive()) {
                if (!controller || (event.vkCode == VK_F12 &&
                    (physical_keys[0x1d] || physical_keys[0x11d]) &&
                    (physical_keys[0x38] || physical_keys[0x138]))) {
                    end_input(3, true);
                    if (controller) return 1;
                } else if (event.scanCode > 0 && event.scanCode <= 255) {
                    if (output_or_release({Key, slot, down, 0, 0, 0})) return 1;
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
    if (lease_alive()) {
        if (!controller) {
            end_input(3, true);
        } else if (message == WM_MOUSEMOVE || button >= 0 ||
            message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL)
            return 1; // The corresponding Raw Input event supplies deltas and button order.
    } else if (controller && message == WM_MOUSEMOVE) {
        const auto& area = outer_monitor(monitors, event.pt.y, right_side);
        bool at_edge = right_side ? event.pt.x >= area.right - 1 : event.pt.x <= area.left;
        const LONG rearm_distance = require_inward_motion ? 96 : 12;
        bool away_from_edge = right_side ? event.pt.x < area.right - rearm_distance : event.pt.x >= area.left + rearm_distance;
        if (away_from_edge) {
            edge_ready = true;
            require_inward_motion = false;
        }
        if (at_edge && edge_ready && mouse_hook_tick >= reenter_after && mouse_hook_tick >= retry_edge_after &&
            event.pt.y >= area.top + 12 && event.pt.y < area.bottom - 12) {
            edge_ready = !PostMessageW(window.load(), EdgeMessage, normalize_y(event.pt.y), 0);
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
bool foreground_allows_input() {
    // A granted broker relies on SendInput's actual UIPI check. Foreground HWNDs can be transient.
    if (elevated_input) return true;
    auto hwnd = GetForegroundWindow();
    DWORD pid = 0;
    if (!hwnd || !GetWindowThreadProcessId(hwnd, &pid) || !pid) return false;
    if (pid == GetCurrentProcessId()) return true;
    auto process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) return false;
    HANDLE token = nullptr;
    auto opened = OpenProcessToken(process, TOKEN_QUERY, &token);
    CloseHandle(process);
    if (!opened) return false;
    alignas(TOKEN_MANDATORY_LABEL) std::array<unsigned char, 256> storage{};
    DWORD size = 0;
    auto queried = GetTokenInformation(token, TokenIntegrityLevel, storage.data(),
        static_cast<DWORD>(storage.size()), &size);
    CloseHandle(token);
    if (!queried) return false;
    auto sid = reinterpret_cast<TOKEN_MANDATORY_LABEL*>(storage.data())->Label.Sid;
    auto count = *GetSidSubAuthorityCount(sid);
    return count != 0 && *GetSidSubAuthority(sid, count - 1) < SECURITY_MANDATORY_HIGH_RID;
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
        auto x = cursor.x + event.a;
        auto y = std::clamp(cursor.y + event.b, screen.top, screen.bottom - 1);
        const auto& area = outer_monitor(monitors, y, !right_side);
        auto wall = right_side ? area.left : area.right - 1;
        auto inside = right_side ? x - wall : wall - x;
        auto required_inward = std::min(48L, (area.right - area.left) / 4);
        if (inside >= required_inward) return_armed = true;
        if (inside > 0 || !return_armed || GetTickCount64() < return_after ||
            injected_buttons || any_key(injected_keys) || y < area.top + 12 || y >= area.bottom - 12 ||
            (right_side ? event.a >= 0 : event.a <= 0))
            return_pressure = 0;
        else if (inside < 0)
            return_pressure += -inside;
        if (return_pressure > 6) {
            auto queued = emit({Returned, normalize_y(y), 0, 0, event.sequence, 0});
            end_input(queued ? 0 : 2);
            return true;
        }
        cursor = on_desktop(monitors, {x, y});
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
    while (lease_alive() && injection.pop(item)) {
        // Windows still enforces UIPI. Check on foreground changes to end the gesture cleanly.
        auto foreground = GetForegroundWindow();
        if (!foreground_checked || foreground != last_foreground) {
            if (!foreground_allows_input()) {
                end_input(4);
                break;
            }
            last_foreground = foreground;
            foreground_checked = true;
        }
        if (!apply(item)) {
            end_input(10);
            break;
        }
        if (active && !emit({Applied, 0, 0, 0, item.sequence, item.captured})) {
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
    monitors.swap(updated);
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
        // On the receiving side an unidentified report alone cannot diagnose a missing hook.
        if (controller || raw.header.hDevice) ++raw_mouse_count;
        if (controller && lease_alive()) capture_raw_mouse(raw.data.mouse, raw.header.hDevice);
    } else if (raw.header.dwType == RIM_TYPEKEYBOARD) {
        if (raw.data.keyboard.ExtraInformation == static_cast<ULONG>(InjectedMark)) return;
        raw_keyboard_tick = now;
        if (controller || raw.header.hDevice) ++raw_keyboard_count;
    }
}
LRESULT CALLBACK procedure(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    switch (message) {
    case CommandMessage:
        switch (wparam) {
        case Prepare:
            return !controller && !active && on_default_desktop() && foreground_allows_input();
        case Activate:
            if (!mouse || !keyboard || active || !refresh_screen() || !on_default_desktop()) return 0;
            if (controller && !local_input_is_released()) return 0;
            if (!controller && (injected_buttons || any_key(injected_keys) || !foreground_allows_input())) return 0;
            discard_injection();
            exit_y = std::clamp(static_cast<int>(lparam), 0, 65535);
            parked = {(primary.left + primary.right) / 2, (primary.top + primary.bottom) / 2};
            cursor = inside_edge(monitors, expand_y(exit_y), !right_side, 13);
            if (!move_to(controller ? parked : cursor)) return 0;
            foreground_checked = false;
            last_foreground = nullptr;
            physical_keys.fill(false);
            has_raw_absolute = false;
            return_armed = false;
            return_pressure = 0;
            return_after = GetTickCount64() + 180;
            deadline = GetTickCount64() + LeaseMilliseconds;
            next_desktop_check = GetTickCount64() + 100;
            active.store(true);
            return 1;
        case Renew:
            if (!lease_alive()) return 0;
            deadline = GetTickCount64() + LeaseMilliseconds;
            return 1;
        case Release:
            if (controller && lparam >= 0) exit_y = static_cast<int>(lparam);
            end_input(0, false, lparam >= 0);
            return 1;
        case Quit:
            end_input(0);
            PostQuitMessage(0);
            return 1;
        }
        break;
    case EdgeMessage:
        if (!active && on_default_desktop() && local_input_is_released()) {
            output_or_release({Edge, static_cast<int>(wparam), 0, 0, 0, 0});
        } else {
            edge_ready = true;
            retry_edge_after = GetTickCount64() + 100;
        }
        return 0;
    case WorkMessage:
        if (wparam == 1) {
            work_posted = false;
            if (!active) clear_local();
        }
        else handle_injection();
        return 0;
    case WM_INPUT: read_raw(lparam); break;
    case WM_TIMER: {
        lease_alive();
        if (!active && (restore_pending || injected_buttons || any_key(injected_keys))) clear_local();
        auto now = GetTickCount64();
        if (active && now >= next_desktop_check) {
            next_desktop_check = now + 100;
            if (!on_default_desktop()) end_input(6);
        }
        auto mouse_missing = raw_mouse_count >= 4 && now - raw_mouse_tick < 100 && now - mouse_hook_tick > 150;
        auto keyboard_missing = raw_keyboard_count >= 3 && now - raw_keyboard_tick < 100 && now - keyboard_hook_tick > 150;
        if (mouse_missing || keyboard_missing) {
            if (active) end_input(mouse_missing ? 8 : 9);
            install_hooks();
        }
        return 0;
    }
    case WM_DISPLAYCHANGE:
        end_input(6);
        refresh_screen();
        break;
    case WM_HOTKEY:
        if (active) end_input(3);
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
    // Hidden top-level window also receives session and display-change broadcasts.
    HWND hwnd = CreateWindowExW(0, cls.lpszClassName, L"", 0, 0, 0, 0, 0, nullptr, nullptr, instance, nullptr);
    RAWINPUTDEVICE devices[] = {{1, 2, RIDEV_INPUTSINK, hwnd}, {1, 6, RIDEV_INPUTSINK, hwnd}};
    if (!hwnd || !RegisterRawInputDevices(devices, 2, sizeof(RAWINPUTDEVICE)) ||
        !WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION) ||
        !refresh_screen() || !install_hooks() || !SetTimer(hwnd, 1, 20, nullptr)) {
        if (mouse) { UnhookWindowsHookEx(mouse); mouse = nullptr; }
        if (keyboard) { UnhookWindowsHookEx(keyboard); keyboard = nullptr; }
        if (hwnd) DestroyWindow(hwnd);
        SetEvent(ready);
        return 1;
    }
    hotkey_available.store(RegisterHotKey(hwnd, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_F12) != FALSE);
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
        SMTO_ABORTIFHUNG | SMTO_BLOCK, 250, &reply) && reply == 1;
}
}

#define LD_EXPORT extern "C" __declspec(dllexport)
LD_EXPORT int ld_start_mode(int is_controller, int secondary_on_right, int request_elevated) {
    if (thread) return 0;
    if (request_elevated) {
        HANDLE token = nullptr;
        TOKEN_ELEVATION elevated{};
        DWORD used = 0;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return 0;
        auto okay = GetTokenInformation(token, TokenElevation, &elevated, sizeof(elevated), &used);
        CloseHandle(token);
        if (!okay || !elevated.TokenIsElevated) return 0;
    }
    elevated_input = request_elevated != 0;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    controller = is_controller != 0;
    right_side = secondary_on_right != 0;
    ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    output = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!ready || !output) return 0;
    thread = CreateThread(nullptr, 0, worker, nullptr, 0, nullptr);
    if (!thread) return 0;
    return WaitForSingleObject(ready, 2000) == WAIT_OBJECT_0 && window.load();
}
LD_EXPORT int ld_start(int is_controller, int secondary_on_right) {
    return ld_start_mode(is_controller, secondary_on_right, 0);
}
LD_EXPORT void ld_stop() {
    if (!thread) return;
    command(Quit);
    if (WaitForSingleObject(thread, 2000) == WAIT_OBJECT_0) {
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
LD_EXPORT int ld_activate(int y) { return command(Activate, y); }
LD_EXPORT int ld_renew() { return command(Renew); }
LD_EXPORT int ld_prepare() { return command(Prepare); }
LD_EXPORT int ld_release(int y) { return command(Release, y); }
LD_EXPORT int ld_is_active() { return active.load(); }
LD_EXPORT int ld_hotkey_available() { return hotkey_available.load(); }
LD_EXPORT int ld_inject(Event const* event) {
    if (!event || controller || event->a < -65535 || event->a > 65535 || event->b < -65535 || event->b > 65535)
        return -1;
    if (!active) return 0;
    if (!injection.push(*event)) return -1;
    if (work_pending.exchange(true) || PostMessageW(window.load(), WorkMessage, 0, 0)) return 1;
    work_pending.store(false);
    return -1;
}
