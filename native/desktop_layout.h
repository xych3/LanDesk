#pragma once

#include <windows.h>
#include <algorithm>
#include <cstdint>
#include <cstdlib>
#include <limits>
#include <span>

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
