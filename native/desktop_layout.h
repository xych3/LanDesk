#pragma once

#include <windows.h>
#include <algorithm>
#include <cstdint>
#include <cstdlib>
#include <limits>
#include <span>

// 4-way edge directions matching managed EdgeDirection enum
constexpr int LD_DIR_LEFT   = 0;
constexpr int LD_DIR_RIGHT  = 1;
constexpr int LD_DIR_TOP    = 2;
constexpr int LD_DIR_BOTTOM = 3;

constexpr int LD_MASK_LEFT   = 1 << LD_DIR_LEFT;
constexpr int LD_MASK_RIGHT  = 1 << LD_DIR_RIGHT;
constexpr int LD_MASK_TOP    = 1 << LD_DIR_TOP;
constexpr int LD_MASK_BOTTOM = 1 << LD_DIR_BOTTOM;

inline int ld_opposite_dir(int dir) { return (dir & 3) ^ 1; }

inline const RECT& outer_monitor(std::span<const RECT> monitors, LONG y, bool right) {
    auto closest = &monitors.front();
    auto distance = [y](const RECT& area) { return y - std::clamp(y, area.top, area.bottom - 1); };
    auto best = std::abs(static_cast<std::int64_t>(distance(*closest)));
    for (const auto& area : monitors) {
        auto gap = std::abs(static_cast<std::int64_t>(distance(area)));
        auto farther = right ? area.right > closest->right : area.left < closest->left;
        if (gap < best || (gap == best && farther)) {
            closest = &area;
            best = gap;
        }
    }
    return *closest;
}

inline const RECT& outer_monitor_vertical(std::span<const RECT> monitors, LONG x, bool bottom) {
    auto closest = &monitors.front();
    auto distance = [x](const RECT& area) { return x - std::clamp(x, area.left, area.right - 1); };
    auto best = std::abs(static_cast<std::int64_t>(distance(*closest)));
    for (const auto& area : monitors) {
        auto gap = std::abs(static_cast<std::int64_t>(distance(area)));
        auto farther = bottom ? area.bottom > closest->bottom : area.top < closest->top;
        if (gap < best || (gap == best && farther)) {
            closest = &area;
            best = gap;
        }
    }
    return *closest;
}

inline const RECT& outer_monitor_dir(std::span<const RECT> monitors, LONG coord, int dir) {
    switch (dir & 3) {
    case LD_DIR_LEFT:   return outer_monitor(monitors, coord, false);
    case LD_DIR_RIGHT:  return outer_monitor(monitors, coord, true);
    case LD_DIR_TOP:    return outer_monitor_vertical(monitors, coord, false);
    default:            return outer_monitor_vertical(monitors, coord, true);
    }
}

inline POINT on_desktop(std::span<const RECT> monitors, POINT target) {
    POINT closest{};
    auto best = std::numeric_limits<std::int64_t>::max();
    for (const auto& area : monitors) {
        POINT point{ std::clamp(target.x, area.left, area.right - 1),
            std::clamp(target.y, area.top, area.bottom - 1) };
        auto dx = static_cast<std::int64_t>(point.x) - target.x;
        auto dy = static_cast<std::int64_t>(point.y) - target.y;
        auto gap = dx * dx + dy * dy;
        if (gap == 0) return target;
        if (gap < best) { closest = point; best = gap; }
    }
    return closest;
}

inline POINT inside_edge(std::span<const RECT> monitors, LONG y, bool right, LONG inset) {
    const auto& area = outer_monitor(monitors, y, right);
    return { std::clamp(right ? area.right - inset : area.left + inset - 1, area.left, area.right - 1),
        std::clamp(y, area.top, area.bottom - 1) };
}

inline POINT inside_edge_dir(std::span<const RECT> monitors, LONG coord, int dir, LONG inset) {
    const auto& area = outer_monitor_dir(monitors, coord, dir);
    switch (dir & 3) {
    case LD_DIR_LEFT:
        return { std::clamp(area.left + inset - 1, area.left, area.right - 1),
                 std::clamp(coord, area.top, area.bottom - 1) };
    case LD_DIR_RIGHT:
        return { std::clamp(area.right - inset, area.left, area.right - 1),
                 std::clamp(coord, area.top, area.bottom - 1) };
    case LD_DIR_TOP:
        return { std::clamp(coord, area.left, area.right - 1),
                 std::clamp(area.top + inset - 1, area.top, area.bottom - 1) };
    default:
        return { std::clamp(coord, area.left, area.right - 1),
                 std::clamp(area.bottom - inset, area.top, area.bottom - 1) };
    }
}
