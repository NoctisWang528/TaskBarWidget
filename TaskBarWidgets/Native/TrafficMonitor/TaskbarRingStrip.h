#pragma once
#include "TaskbarStatusRing.h"
#include <algorithm>

namespace TaskbarStatusRing
{
    // Geometry is also the sole hit-test map. Hidden items never receive a slot.
    struct Slot
    {
        int index, x, y, side;
    };

    struct Strip
    {
        std::vector<Slot> slots;
        int width{}, height{};

        void Arrange(const Dashboard& layout, bool horizontal, int cross, int spacing)
        {
            slots.clear();
            width = height = 0;
            if (cross <= 0 || cross > 512) return;
            auto& extent = horizontal ? width : height;
            (horizontal ? height : width) = cross;
            for (int i = 0; i < static_cast<int>(layout.items.size()); ++i)
            {
                const auto& d = layout.items[i];
                if (!d.enabled) continue;
                const int side = (std::max)(1, (cross * d.size + 50) / 100);
                const int margin = (cross - side) / 2;
                if (!slots.empty()) extent += spacing;
                slots.push_back({i, horizontal ? extent : margin, horizontal ? margin : extent, side});
                extent += side;
            }
        }

        int Hit(int x, int y) const
        {
            for (const auto& slot : slots)
                if (x >= slot.x && x < slot.x + slot.side && y >= slot.y && y < slot.y + slot.side)
                    return slot.index;
            return -1;
        }
    };
}
