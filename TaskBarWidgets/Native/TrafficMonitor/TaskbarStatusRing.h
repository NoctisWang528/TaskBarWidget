#pragma once
#include <cstdint>
#include <vector>

// One monitoring sample, shared by the GDI and Direct2D taskbar paths.
// The optional leading column never consumes an item ID or a row slot.
namespace TaskbarStatusRing
{
    struct Placement
    {
        int x{}, y{}, side{}, offsetX{}, offsetY{};
    };
    Placement Place(bool enabled, bool horizontal, int height, int gap, int availableWidth);

    struct Reading
    {
        int cpu{ -1 }, memory{ -1 }, activity{};
        bool operator==(const Reading&) const = default;
    };
    constexpr Reading Preview{37, 72, 3};
    Reading Sample(int cpu, int memory, std::uint64_t incoming, std::uint64_t outgoing);

    struct Palette
    {
        // Opaque ARGB. Track opacity is set by the painter.
        std::uint32_t text{}, cpu{}, memory{};
        bool highContrast{};
        bool operator==(const Palette&) const = default;
    };
    Palette Colors(bool light);

    class Image
    {
    public:
        bool Update(int side, Reading sample, Palette colors);
        int Side() const { return size; }
        const std::uint32_t* Pixels() const { return pixels.data(); }
        void Clear() { *this = {}; }

    private:
        int size{};
        Reading reading;
        Palette palette;
        std::vector<std::uint32_t> pixels; // premultiplied BGRA, only the last sample
    };
}
