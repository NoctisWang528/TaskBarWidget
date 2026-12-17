#pragma once
#include "TaskbarRingDesign.h"

namespace TaskbarStatusRing
{
    struct Placement
    {
        int x{}, y{}, side{}, offsetX{}, offsetY{};
    };
    Placement Place(bool enabled, bool horizontal, int height, int gap, int availableWidth);

    struct Palette
    {
        std::uint32_t text{}, cpu{}, memory{};
        bool highContrast{};
        bool operator==(const Palette&) const = default;
    };
    Palette Colors(bool light);
    struct Mark
    {
        std::wstring text; // literal text or Segoe Fluent Icons PUA
        std::uint32_t color{};
        int scale{100};
        bool operator==(const Mark&) const = default;
    };
    struct Arc
    {
        int fill{-1}; // 0..1000, -1 unknown
        std::uint32_t color{};
        bool operator==(const Arc&) const = default;
    };
    struct Scene
    {
        bool outer{true}, dual{true}, footer{true};
        Arc left, right, bottom;
        Mark center, top;
        int glow{}; // 0..100, only on charging arcs
        bool animating{};
        bool bitmap{}; // center uses Design::bitmap (32x32 premultiplied BGRA in base64)
        bool operator==(const Scene&) const = default;
    };
    Scene Resolve(const Design&, const Frame&, Palette);
    class Image
    {
    public:
        bool Update(int side, const Design& design, const Scene& scene, Palette colors);
        int Side() const { return size; }
        const std::uint32_t* Pixels() const { return pixels.data(); }
        void Clear() { *this = {}; }
    private:
        int size{};
        Design lastDesign;
        Scene lastScene;
        Palette palette;
        std::vector<std::uint32_t> pixels; // premultiplied BGRA, only the last sample
    };
}
