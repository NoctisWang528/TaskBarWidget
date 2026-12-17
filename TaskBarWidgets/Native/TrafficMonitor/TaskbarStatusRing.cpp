#include "TaskbarStatusRing.h"
#include <windows.h>
#include <gdiplus.h>
#include <algorithm>
#include <cmath>
#include <cwchar>

#pragma comment(lib, "gdiplus.lib")

namespace TaskbarStatusRing
{
    Placement Place(bool enabled, bool horizontal, int height, int gap, int availableWidth)
    {
        if (!enabled) return {};
        const int side = horizontal ? height : (std::min)(height, availableWidth);
        if (side <= 0) return {};
        return horizontal ? Placement{ 0, 0, side, side + gap, 0 }
            : Placement{ (availableWidth - side) / 2, 0, side, 0, side + gap };
    }

    Reading Sample(int cpu, int memory, std::uint64_t incoming, std::uint64_t outgoing)
    {
        constexpr std::uint64_t KiB = 1024, MiB = 1024 * KiB;
        // Saturate before summing, including the first sample after an adapter change.
        const auto speed = (std::min)(incoming, 10 * MiB) + (std::min)(outgoing, 10 * MiB);
        const int activity = (speed >= KiB) + (speed >= 100 * KiB) + (speed >= MiB) + (speed >= 10 * MiB);
        return { std::clamp(cpu, -1, 100), std::clamp(memory, -1, 100), activity };
    }

    Palette Colors(bool light)
    {
        return light ? Palette{ 0xff16212b, 0xff0065b2, 0xff00784e }
            : Palette{ 0xfff6f9ff, 0xff5dcaff, 0xff61e3a2 };
    }

    bool Image::Update(int side, Reading sample, Palette colors)
    {
        if (side <= 0 || side > 512) return false;
        if (side == size && sample == reading && colors == palette) return true;
        size = 0;
        pixels.resize(static_cast<size_t>(side) * side);
        using namespace Gdiplus;
        Bitmap bitmap(side, side, side * 4, PixelFormat32bppPARGB, reinterpret_cast<BYTE*>(pixels.data()));
        if (bitmap.GetLastStatus() != Ok) return false;
        Graphics g(&bitmap);
        if (g.Clear(Color(0u)) != Ok) return false;
        g.SetPageUnit(UnitPixel);
        g.SetSmoothingMode(SmoothingModeAntiAlias);
        g.SetPixelOffsetMode(PixelOffsetModeHalf);
        const float c = side * .5f;
        const float radius = side * .407f;
        const float stroke = (std::max)(1.65f, side * .088f);
        const RectF bounds(c - radius, c - radius, 2 * radius, 2 * radius);
        const Color muted(colors.highContrast ? 0x88000000u | (colors.text & 0xffffffu)
                                             : 0x42000000u | (colors.text & 0xffffffu));
        const auto arc = [&](int value, ARGB tint, float start, float direction) {
            const float sweep = direction * 110.f;
            Pen pen(muted, colors.highContrast ? stroke * .5f : stroke);
            pen.SetLineCap(LineCapRound, LineCapRound, DashCapRound);
            g.DrawArc(&pen, bounds, start, sweep);
            if (value <= 0) return;
            pen.SetWidth(stroke);
            pen.SetColor(Color(tint));
            g.DrawArc(&pen, bounds, start, sweep * value / 100.f);
        };
        arc(sample.cpu, colors.cpu, 147, 1);
        arc(sample.memory, colors.memory, 33, -1);

        const float dot = side * .092f;
        for (int i = 0; i < 4; ++i)
        {
            const float angle = (117 - i * 18) * 0.01745329252f;
            const bool active = i < sample.activity;
            const float d = colors.highContrast && !active ? dot * .55f : dot;
            SolidBrush ink(active ? Color(colors.text) : muted);
            g.FillEllipse(&ink, c + radius * std::cos(angle) - d / 2,
                c + radius * std::sin(angle) - d / 2, d, d);
        }

        wchar_t label[5] = L"\u2014";
        if (sample.cpu >= 0) swprintf_s(label, L"%d", sample.cpu);
        FontFamily font(L"Segoe UI");
        GraphicsPath digits;
        const float em = side * (sample.cpu >= 100 ? .295f : .375f);
        if (digits.AddString(label, -1, font.IsAvailable() ? &font : FontFamily::GenericSansSerif(),
            FontStyleBold, em, PointF(0, 0), StringFormat::GenericTypographic()) != Ok) return false;
        RectF inkBounds;
        if (digits.GetBounds(&inkBounds) != Ok) return false;
        Matrix align;
        align.Translate(c - inkBounds.X - inkBounds.Width / 2, c - inkBounds.Y - inkBounds.Height / 2);
        digits.Transform(&align);
        SolidBrush text(Color(colors.text));
        if (g.FillPath(&text, &digits) != Ok) return false;
        size = side;
        reading = sample;
        palette = colors;
        return true;
    }
}
