#include "../TrafficMonitor/TaskbarStatusRing.h"
#include <windows.h>
#include <gdiplus.h>
#include <cassert>
#include <filesystem>
#include <iostream>
#include <limits>

using namespace TaskbarStatusRing;

static void Save(Gdiplus::Bitmap& image, const std::filesystem::path& path)
{
    const CLSID png{0x557cf406, 0x1a04, 0x11d3, {0x9a, 0x73, 0x00, 0x00, 0xf8, 0x1e, 0xf3, 0x2e}};
    assert(image.Save(path.c_str(), &png) == Gdiplus::Ok);
}

static void CheckArt(const std::filesystem::path& output)
{
    using namespace Gdiplus;
    TaskbarStatusRing::Image image;
    assert(!image.Update(0, {}, {}) && !image.Update(513, {}, {}));
    constexpr int tile = 104;
    Bitmap sheet(7 * tile, 4 * tile, PixelFormat32bppPARGB);
    Graphics gallery(&sheet);
    const int sizes[]{21, 32, 40, 48, 64, 80, 96};
    int row = 0;
    for (bool light : {false, true})
    for (bool contrast : {false, true})
    {
        Palette palette = Colors(light);
        if (contrast) palette = {palette.text, palette.text, palette.text, true};
        SolidBrush background(light ? Color(0xfff3f3f3) : Color(0xff202020));
        gallery.FillRectangle(&background, 0, row * tile, 7 * tile, tile);
        int col = 0;
        for (int side : sizes)
        {
            constexpr auto input = Preview;
            assert(image.Update(side, input, palette));
            auto* pixels = image.Pixels();
            assert(image.Side() == side && image.Update(side, input, palette) && pixels == image.Pixels());
            int ink = 0, center = 0;
            for (int y = 0; y < side; ++y)
            for (int x = 0; x < side; ++x)
            {
                const auto pixel = pixels[y * side + x];
                const unsigned alpha = pixel >> 24;
                assert((pixel & 255) <= alpha && ((pixel >> 8) & 255) <= alpha && ((pixel >> 16) & 255) <= alpha);
                if (x == 0 || x == side - 1 || y == 0 || y == side - 1) assert(alpha < 96);
                if (alpha < 128) continue;
                ++ink;
                if (x > side / 4 && x < side * 3 / 4 && y > side / 4 && y < side * 3 / 4) ++center;
            }
            assert(ink > side * side / 11 && center > side * side / 70);
            Bitmap art(side, side, side * 4, PixelFormat32bppPARGB, reinterpret_cast<BYTE*>(const_cast<std::uint32_t*>(pixels)));
            gallery.DrawImage(&art, col * tile + (tile - side) / 2, row * tile + (tile - side) / 2);
            if (!output.empty() && !contrast && side == 96)
                Save(art, output / (light ? L"StatusRingLight.png" : L"StatusRingDark.png"));
            ++col;
        }
        ++row;
    }
    if (!output.empty()) Save(sheet, output / L"ring-samples.png");
    for (int n : {-1, 0, 1, 9, 10, 50, 99, 100})
    {
        assert(image.Update(32, Sample(n, n, 0, 0), Colors(false)));
        std::vector<std::uint32_t> previous(image.Pixels(), image.Pixels() + 1024);
        assert(image.Update(32, Sample(n, n, 0, 10 * 1024 * 1024), Colors(false)));
        assert(!std::equal(previous.begin(), previous.end(), image.Pixels()));
    }
    image.Clear();
    assert(image.Side() == 0);
}

int wmain(int argc, wchar_t** argv)
{
    assert(Place(false, true, 32, 8, 200).offsetX == 0);
    const auto two = Place(true, true, 32, 8, 200);
    assert(two.x == 0 && two.y == 0 && two.side == 32 && two.offsetX == 40 && two.offsetY == 0);
    const auto one = Place(true, true, 21, 0, 200);
    assert(one.side == 21 && one.offsetX == 21);
    const auto rail = Place(true, false, 32, 4, 46);
    assert(rail.x == 7 && rail.y == 0 && rail.side == 32 && !rail.offsetX && rail.offsetY == 36);
    assert(Place(true, false, 32, 4, 22).side == 22);
    assert(Sample(-1, -1, 0, 0).cpu == -1 && Sample(120, 101, 0, 0).memory == 100);
    assert(Sample(0, 0, 500, 523).activity == 0 && Sample(0, 0, 500, 524).activity == 1);
    assert(Sample(0, 0, 102400, 0).activity == 2 && Sample(0, 0, 0, 1048576).activity == 3);
    assert(Sample(0, 0, UINT64_MAX, UINT64_MAX).activity == 4);
    ULONG_PTR token{};
    Gdiplus::GdiplusStartupInput input;
    assert(Gdiplus::GdiplusStartup(&token, &input, nullptr) == Gdiplus::Ok);
    CheckArt(argc == 2 ? std::filesystem::path(argv[1]) : std::filesystem::path{});
    Gdiplus::GdiplusShutdown(token);
    std::cout << "Taskbar ring layouts, network activity, cached premultiplied pixels, dark/light and contrast passed.\n";
}
