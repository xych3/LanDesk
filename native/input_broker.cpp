#include <windows.h>
#include <shlobj.h>
#include <shellapi.h>
#include <algorithm>
#include <array>
#include <chrono>
#include <cstdint>
#include <cwchar>
#include <mutex>
#include <optional>
#include <string>
#include <thread>

namespace {
enum class Operation : int { Started = 1, Result, Event, Fault, Activate, Renew, Release, Inject, Prepare, Configure };
enum class Kind : int { Edge = 1, Motion, Button, Wheel, Key, Returned, Applied };
struct Event {
    Kind kind;
    int a, b, c;
    std::uint64_t sequence;
    std::int64_t captured;
};
struct Packet {
    Operation operation;
    Kind kind;
    int a, b, c;
    int reserved;
    std::uint64_t sequence;
    std::int64_t captured;
};
static_assert(sizeof(Packet) == 40);
static_assert(sizeof(Event) == 32);

extern "C" __declspec(dllimport) int ld_start_granted(int, int);
extern "C" __declspec(dllimport) int ld_start_standard(int, int);
extern "C" __declspec(dllimport) int ld_configure(int, int, int, int, int, int);
extern "C" __declspec(dllimport) void ld_stop();
extern "C" __declspec(dllimport) int ld_wait(unsigned);
extern "C" __declspec(dllimport) int ld_next(Event*);
extern "C" __declspec(dllimport) int ld_fault(ULONGLONG*);
extern "C" __declspec(dllimport) int ld_hotkey_available();
extern "C" __declspec(dllimport) int ld_activate(int);
extern "C" __declspec(dllimport) int ld_renew();
extern "C" __declspec(dllimport) int ld_prepare();
extern "C" __declspec(dllimport) int ld_release(int);
extern "C" __declspec(dllimport) int ld_inject(Event const*);

struct Handle {
    HANDLE value{};
    explicit Handle(HANDLE input = nullptr) : value(input) {}
    ~Handle() { if (valid()) CloseHandle(value); }
    Handle(Handle const&) = delete;
    Handle& operator=(Handle const&) = delete;
    bool valid() const { return value && value != INVALID_HANDLE_VALUE; }
};

std::wstring own_directory() {
    std::array<wchar_t, 2048> own{};
    auto len = GetModuleFileNameW(nullptr, own.data(), static_cast<DWORD>(own.size()));
    if (!len || len >= own.size()) return {};
    std::wstring path(own.data(), len);
    auto slash = path.find_last_of(L"\\/");
    return slash == std::wstring::npos ? std::wstring{} : path.substr(0, slash + 1);
}
bool same_path(std::wstring const& expected, wchar_t const* actual) {
    return CompareStringOrdinal(expected.c_str(), -1, actual, -1, TRUE) == CSTR_EQUAL;
}
bool valid_pipe(std::wstring const& name) {
    std::wstring prefix = L"LanDesk.Input.";
    return name.starts_with(prefix) && name.size() == prefix.size() + 32 &&
        name.find_first_not_of(L"0123456789abcdef", prefix.size()) == std::wstring::npos;
}
bool same_user(HANDLE other_process, bool require_unprivileged_parent) {
    Handle own, other;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &own.value) ||
        !OpenProcessToken(other_process, TOKEN_QUERY, &other.value)) return false;
    alignas(TOKEN_USER) std::array<unsigned char, 512> local_sid{}, other_sid{};
    DWORD used = 0, elevated = 0;
    if (!GetTokenInformation(own.value, TokenUser, local_sid.data(), static_cast<DWORD>(local_sid.size()), &used) ||
        !GetTokenInformation(other.value, TokenUser, other_sid.data(), static_cast<DWORD>(other_sid.size()), &used) ||
        !GetTokenInformation(other.value, TokenElevation, &elevated, sizeof(elevated), &used)) return false;
    if (require_unprivileged_parent && elevated) return false;
    return EqualSid(reinterpret_cast<TOKEN_USER*>(local_sid.data())->User.Sid,
        reinterpret_cast<TOKEN_USER*>(other_sid.data())->User.Sid);
}
bool authorized_parent(DWORD id, HANDLE process, bool standard_mode) {
    auto root = own_directory();
    if (root.empty()) return false;
    std::array<wchar_t, 2048> actual{}, own{};
    DWORD length = static_cast<DWORD>(actual.size());
    if (!GetModuleFileNameW(nullptr, own.data(), static_cast<DWORD>(own.size())) ||
        !QueryFullProcessImageNameW(process, 0, actual.data(), &length) ||
        !same_path(root + L"LanDeskInputBroker.exe", own.data()) ||
        !same_path(root + L"LanDesk.exe", actual.data())) return false;
    DWORD self_session = 0, parent_session = 0;
    return ProcessIdToSessionId(GetCurrentProcessId(), &self_session) &&
        ProcessIdToSessionId(id, &parent_session) && self_session != 0 && self_session == parent_session &&
        WaitForSingleObject(process, 0) == WAIT_TIMEOUT && same_user(process, !standard_mode);
}
bool complete_io(BOOL completed, HANDLE pipe, OVERLAPPED& io, HANDLE stop, DWORD& count) {
    if (completed) return GetOverlappedResult(pipe, &io, &count, FALSE);
    if (GetLastError() != ERROR_IO_PENDING) return false;
    const HANDLE events[] = {io.hEvent, stop};
    if (WaitForMultipleObjects(2, events, FALSE, INFINITE) == WAIT_OBJECT_0)
        return GetOverlappedResult(pipe, &io, &count, FALSE);
    CancelIoEx(pipe, &io);
    GetOverlappedResult(pipe, &io, &count, TRUE);
    return false;
}
bool read_frame(HANDLE pipe, HANDLE ready, HANDLE stop, Packet& packet) {
    auto data = reinterpret_cast<unsigned char*>(&packet);
    DWORD remaining = sizeof(packet);
    while (remaining) {
        ResetEvent(ready);
        OVERLAPPED io{};
        io.hEvent = ready;
        DWORD count = 0;
        if (!complete_io(ReadFile(pipe, data, remaining, nullptr, &io), pipe, io, stop, count) || !count)
            return false;
        data += count;
        remaining -= count;
    }
    return packet.reserved == 0;
}
bool valid_injection(Packet const& p) {
    if (p.c || p.captured || !p.sequence) return false;
    switch (p.kind) {
    case Kind::Motion: return p.a >= -65535 && p.a <= 65535 && p.b >= -65535 && p.b <= 65535;
    case Kind::Wheel: return p.a >= -32768 && p.a <= 32767 && (p.b == 0 || p.b == 1);
    case Kind::Button: return p.a >= 0 && p.a < 5 && (p.b == 0 || p.b == 1);
    case Kind::Key: return p.a > 0 && p.a < 512 && (p.a & 255) && (p.b == 0 || p.b == 1);
    default: return false;
    }
}
int run_session(HANDLE pipe, int initial_mask, bool standard_mode) {
    Handle stop(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    Handle read_ready(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    Handle write_ready(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!stop.valid() || !read_ready.valid() || !write_ready.valid()) return 8;
    int started = standard_mode ? ld_start_standard(1, initial_mask) : ld_start_granted(1, initial_mask);
    if (!started) { ld_stop(); return 9; }
    std::mutex gate;
    auto send = [&](Packet const& packet) {
        std::scoped_lock lock(gate);
        if (WaitForSingleObject(stop.value, 0) != WAIT_TIMEOUT) return false;
        ResetEvent(write_ready.value);
        OVERLAPPED io{};
        io.hEvent = write_ready.value;
        DWORD count = 0;
        return complete_io(WriteFile(pipe, &packet, sizeof(packet), nullptr, &io), pipe, io, stop.value, count) &&
            count == sizeof(packet);
    };
    auto send_event = [&](Event const& event) {
        return send({Operation::Event, event.kind, event.a, event.b, event.c, 0, event.sequence, event.captured});
    };
    if (!send({Operation::Started, {}, ld_hotkey_available()})) { ld_stop(); return 10; }
    std::thread output([&] {
        std::optional<Event> motion;
        std::chrono::steady_clock::time_point motion_time{};
        while (WaitForSingleObject(stop.value, 0) == WAIT_TIMEOUT) {
            ld_wait(motion ? 4 : 20);
            ULONGLONG fault_tick = 0;
            if (auto fault = ld_fault(&fault_tick)) {
                motion.reset();
                if (!send({Operation::Fault, {}, fault, 0, 0, 0, 0, static_cast<std::int64_t>(fault_tick)})) break;
            }
            Event event{};
            while (ld_next(&event)) {
                if (event.kind == Kind::Motion) {
                    if (motion) {
                        motion->a = std::clamp(motion->a + event.a, -65535, 65535);
                        motion->b = std::clamp(motion->b + event.b, -65535, 65535);
                    } else {
                        motion = event;
                        motion_time = std::chrono::steady_clock::now();
                    }
                    continue;
                }
                if (motion && !send_event(*motion)) { SetEvent(stop.value); break; }
                motion.reset();
                if (!send_event(event)) { SetEvent(stop.value); break; }
            }
            if (motion && std::chrono::steady_clock::now() - motion_time >= std::chrono::milliseconds(4)) {
                if (!send_event(*motion)) break;
                motion.reset();
            }
        }
        SetEvent(stop.value);
        ld_release(-1);
    });
    Packet p{};
    while (WaitForSingleObject(stop.value, 0) == WAIT_TIMEOUT && read_frame(pipe, read_ready.value, stop.value, p)) {
        if (p.operation == Operation::Inject) {
            if (!valid_injection(p)) break;
            Event event{p.kind, p.a, p.b, p.c, p.sequence, p.captured};
            if (ld_inject(&event) >= 0) continue;
            ld_release(-1);
            if (!send({Operation::Fault, {}, 7})) break;
            continue;
        }
        if (p.operation == Operation::Configure) {
            if (static_cast<int>(p.kind) || p.captured || !p.sequence) break;
            int mask = p.a & 15;
            int lock_local = (p.a >> 4) & 1;
            int hotkey = (p.a >> 5) & 7;
            int delay = p.b & 0xFFFF;
            int deadzone = (p.b >> 16) & 0xFFFF;
            int sensitivity = p.c;
            int status = ld_configure(mask, lock_local, delay, deadzone, sensitivity, hotkey);
            if (!send({Operation::Result, {}, status, ld_hotkey_available(), 0, 0, p.sequence, 0})) break;
            continue;
        }
        if (static_cast<int>(p.kind) || p.b || p.c || p.captured || !p.sequence) break;
        int status = 0;
        switch (p.operation) {
        case Operation::Prepare: if (p.a != 0) goto done; status = ld_prepare(); break;
        case Operation::Activate: status = ld_activate(p.a); break;
        case Operation::Renew: if (p.a != 0) goto done; status = ld_renew(); break;
        case Operation::Release: status = ld_release(p.a); break;
        default: goto done;
        }
        if (!send({Operation::Result, {}, status, 0, 0, 0, p.sequence, 0})) break;
    }
done:
    SetEvent(stop.value);
    ld_release(-1);
    output.join();
    ld_stop();
    return 0;
}
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int count = 0;
    auto argv = CommandLineToArgvW(GetCommandLineW(), &count);
    if (!argv) return 2;
    if (count != 5 && count != 6) { LocalFree(argv); return 2; }
    std::wstring name(argv[1]), pid(argv[2]), role(argv[3]), side(argv[4]);
    bool standard_mode = count == 6 && std::wstring(argv[5]) == L"--standard";
    bool bad_extra = count == 6 && !standard_mode;
    LocalFree(argv);
    if (bad_extra || !valid_pipe(name) || pid.empty() || pid.size() > 10 ||
        pid.find_first_not_of(L"0123456789") != std::wstring::npos ||
        (role != L"peer" && role != L"host" && role != L"guest")) return 2;
    int initial_mask = 0;
    if (side == L"right") initial_mask = 2;
    else if (side == L"left") initial_mask = 1;
    else if (!side.empty() && side.size() <= 2 && side.find_first_not_of(L"0123456789") == std::wstring::npos) {
        initial_mask = static_cast<int>(wcstoul(side.c_str(), nullptr, 10)) & 15;
    } else return 2;
    auto parent_id = wcstoul(pid.c_str(), nullptr, 10);
    Handle parent(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, parent_id));
    if (!parent.valid() || !authorized_parent(parent_id, parent.value, standard_mode)) return 3;

    auto pipe_path = L"\\\\.\\pipe\\" + name;
    if (!WaitNamedPipeW(pipe_path.c_str(), 5000)) return 4;
    // Identification prevents the medium-integrity server from impersonating this broker process.
    Handle pipe(CreateFileW(pipe_path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr));
    ULONG actual_pid = 0;
    if (!pipe.valid() || !GetNamedPipeServerProcessId(pipe.value, &actual_pid) ||
        actual_pid != parent_id || WaitForSingleObject(parent.value, 0) != WAIT_TIMEOUT) return 5;
    // A background launcher can pass BelowNormal to its children. Keep the
    // broker responsive without putting the hook thread in the High class.
    const auto priority = GetPriorityClass(GetCurrentProcess());
    if (priority == BELOW_NORMAL_PRIORITY_CLASS || priority == IDLE_PRIORITY_CLASS)
        SetPriorityClass(GetCurrentProcess(), NORMAL_PRIORITY_CLASS);
    return run_session(pipe.value, initial_mask, standard_mode);
}
