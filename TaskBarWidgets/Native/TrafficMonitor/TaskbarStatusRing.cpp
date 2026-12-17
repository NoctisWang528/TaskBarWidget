#include "TaskbarStatusRing.h"
#include <windows.h>
#include <wincrypt.h>
#include <gdiplus.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cwchar>
#include <vector>

#pragma comment(lib, "gdiplus.lib")
#pragma comment(lib, "crypt32.lib")

namespace TaskbarStatusRing
{
    namespace
    {
        constexpr float kPi = 3.14159265358979323846f;

        inline std::uint32_t WithAlpha(std::uint32_t argb, int alpha)
        {
            return (static_cast<std::uint32_t>(static_cast<std::uint8_t>(alpha)) << 24) | (argb & 0x00ffffffu);
        }

        inline std::uint32_t Effective(std::uint32_t color, std::uint32_t fallback)
        {
            return (color & 0xff000000u) ? color : fallback;
        }

        inline float ClampFill(int fill)
        {
            if (fill < 0) return 0.0f;
            return static_cast<float>((std::clamp)(fill, 0, 1000)) / 1000.0f;
        }

        inline std::uint32_t Lighten(std::uint32_t argb, float amount)
        {
            const int r = (argb >> 16) & 0xff;
            const int g = (argb >> 8) & 0xff;
            const int b = argb & 0xff;
            const int nr = static_cast<int>(r + (255 - r) * amount);
            const int ng = static_cast<int>(g + (255 - g) * amount);
            const int nb = static_cast<int>(b + (255 - b) * amount);
            return (argb & 0xff000000u)
                | (static_cast<std::uint32_t>(nr) << 16)
                | (static_cast<std::uint32_t>(ng) << 8)
                | static_cast<std::uint32_t>(nb);
        }

        bool ContainsPua(const std::wstring& text)
        {
            for (std::size_t i = 0; i < text.size(); ++i)
            {
                std::uint32_t cp = static_cast<std::uint32_t>(text[i]);
                if (cp >= 0xD800u && cp <= 0xDBFFu && i + 1 < text.size())
                {
                    const std::uint32_t lo = static_cast<std::uint32_t>(text[i + 1]);
                    if (lo >= 0xDC00u && lo <= 0xDFFFu)
                    {
                        cp = 0x10000u + ((cp - 0xD800u) << 10) + (lo - 0xDC00u);
                        ++i;
                    }
                }
                if ((cp >= 0xE000u && cp <= 0xF8FFu)
                    || (cp >= 0xF0000u && cp <= 0xFFFFDu)
                    || (cp >= 0x100000u && cp <= 0x10FFFD))
                    return true;
            }
            return false;
        }

        inline bool IsDigits(const std::wstring& text)
        {
            return !text.empty() && std::all_of(text.begin(), text.end(), [](wchar_t c)
                {
                    return c >= L'0' && c <= L'9';
                });
        }

        const Gdiplus::FontFamily* PickFamily(bool symbol,
            Gdiplus::FontFamily& fluent, Gdiplus::FontFamily& mdl2, Gdiplus::FontFamily& ui)
        {
            if (symbol)
            {
                if (fluent.IsAvailable()) return &fluent;
                if (mdl2.IsAvailable()) return &mdl2;
                return ui.IsAvailable() ? &ui : Gdiplus::FontFamily::GenericSansSerif();
            }
            return ui.IsAvailable() ? &ui : Gdiplus::FontFamily::GenericSansSerif();
        }

        bool BuildTextPath(const std::wstring& text, float em, Gdiplus::GraphicsPath& path, Gdiplus::RectF& bounds)
        {
            const bool symbol = ContainsPua(text);
            Gdiplus::FontFamily fluent(L"Segoe Fluent Icons");
            Gdiplus::FontFamily mdl2(L"Segoe MDL2 Assets");
            Gdiplus::FontFamily ui(L"Segoe UI");
            const Gdiplus::FontFamily* family = PickFamily(symbol, fluent, mdl2, ui);
            const int style = symbol ? Gdiplus::FontStyleRegular : Gdiplus::FontStyleBold;
            if (path.AddString(text.c_str(), -1, family, style, em, Gdiplus::PointF(0, 0),
                Gdiplus::StringFormat::GenericTypographic()) != Gdiplus::Ok)
                return false;
            if (path.GetBounds(&bounds) != Gdiplus::Ok) return false;
            return bounds.Width > 0.0f && bounds.Height > 0.0f;
        }

        float InkWidth(const std::wstring& text, float em)
        {
            Gdiplus::GraphicsPath path;
            Gdiplus::RectF bounds;
            if (!BuildTextPath(text, em, path, bounds)) return 0.0f;
            return bounds.Width;
        }

        struct RingGeometry
        {
            std::vector<Gdiplus::PointF> pts;
            std::vector<float> cum;
            float length = 0.0f;

            Gdiplus::PointF At(float distance) const
            {
                if (pts.empty() || length <= 0.0f) return Gdiplus::PointF();
                float d = std::fmod(distance, length);
                if (d < 0.0f) d += length;
                std::size_t lo = 0;
                std::size_t hi = cum.size() - 1;
                while (lo + 1 < hi)
                {
                    const std::size_t mid = (lo + hi) / 2;
                    if (cum[mid] <= d) lo = mid;
                    else hi = mid;
                }
                const float span = cum[hi] - cum[lo];
                const float t = span > 0.0f ? (d - cum[lo]) / span : 0.0f;
                return Gdiplus::PointF(
                    pts[lo].X + (pts[hi].X - pts[lo].X) * t,
                    pts[lo].Y + (pts[hi].Y - pts[lo].Y) * t);
            }
        };

        bool BuildRing(int shape, float cx, float cy, float half, float corner, RingGeometry& ring)
        {
            ring = {};
            std::vector<Gdiplus::PointF> pts;
            if (shape == 0)
            {
                const float circumference = 2.0f * kPi * half;
                const int samples = (std::max)(180, (std::min)(720, static_cast<int>(circumference + 0.5f)));
                pts.reserve(static_cast<std::size_t>(samples) + 1);
                for (int i = 0; i <= samples; ++i)
                {
                    const float ang = kPi / 2.0f + 2.0f * kPi * (static_cast<float>(i) / samples);
                    pts.push_back(Gdiplus::PointF(cx + half * std::cos(ang), cy + half * std::sin(ang)));
                }
            }
            else
            {
                const float left = cx - half;
                const float right = cx + half;
                const float top = cy - half;
                const float bottom = cy + half;
                const float r = shape == 1 ? (std::max)(0.0f, (std::min)(corner, half)) : 0.0f;
                if (r <= 0.01f)
                {
                    pts = {
                        Gdiplus::PointF(cx, bottom), Gdiplus::PointF(left, bottom),
                        Gdiplus::PointF(left, top), Gdiplus::PointF(right, top),
                        Gdiplus::PointF(right, bottom), Gdiplus::PointF(cx, bottom)
                    };
                }
                else
                {
                    const int arcSamples = 32;
                    const auto addArc = [&](float acx, float acy, float startDeg, float endDeg)
                    {
                        for (int i = 1; i <= arcSamples; ++i)
                        {
                            const float t = static_cast<float>(i) / arcSamples;
                            const float a = startDeg * kPi / 180.0f + t * (endDeg - startDeg) * kPi / 180.0f;
                            pts.push_back(Gdiplus::PointF(acx + r * std::cos(a), acy + r * std::sin(a)));
                        }
                    };
                    pts.push_back(Gdiplus::PointF(cx, bottom));
                    pts.push_back(Gdiplus::PointF(left + r, bottom));
                    addArc(left + r, bottom - r, 90.0f, 180.0f);
                    pts.push_back(Gdiplus::PointF(left, top + r));
                    addArc(left + r, top + r, 180.0f, 270.0f);
                    pts.push_back(Gdiplus::PointF(right - r, top));
                    addArc(right - r, top + r, 270.0f, 360.0f);
                    pts.push_back(Gdiplus::PointF(right, bottom - r));
                    addArc(right - r, bottom - r, 0.0f, 90.0f);
                    pts.push_back(Gdiplus::PointF(cx, bottom));
                }
            }
            ring.pts = std::move(pts);
            ring.cum.assign(ring.pts.size(), 0.0f);
            for (std::size_t i = 1; i < ring.pts.size(); ++i)
            {
                const float dx = ring.pts[i].X - ring.pts[i - 1].X;
                const float dy = ring.pts[i].Y - ring.pts[i - 1].Y;
                ring.cum[i] = ring.cum[i - 1] + std::hypot(dx, dy);
            }
            ring.length = ring.cum.empty() ? 0.0f : ring.cum.back();
            return ring.length > 0.0f;
        }

        void AppendSegment(Gdiplus::GraphicsPath& path, const RingGeometry& ring, float d0, float d1)
        {
            if (d1 <= d0 || ring.length <= 0.0f) return;
            Gdiplus::PointF prev = ring.At(d0);
            path.StartFigure();
            path.AddLine(prev, prev);
            for (std::size_t i = 0; i < ring.pts.size(); ++i)
            {
                const float d = ring.cum[i];
                if (d > d0 && d < d1)
                {
                    path.AddLine(prev, ring.pts[i]);
                    prev = ring.pts[i];
                }
            }
            path.AddLine(prev, ring.At(d1));
        }

        void DrawMark(Gdiplus::Graphics& g, const std::wstring& text, float em, Gdiplus::PointF center,
            std::uint32_t color, float side, float maxWidth, float maxHeight)
        {
            Gdiplus::GraphicsPath path;
            Gdiplus::RectF bounds;
            if (!BuildTextPath(text, em, path, bounds)) return;
            if (maxWidth > 0.0f && maxHeight > 0.0f)
            {
                const float sx = bounds.Width > maxWidth ? maxWidth / bounds.Width : 1.0f;
                const float sy = bounds.Height > maxHeight ? maxHeight / bounds.Height : 1.0f;
                const float scale = (std::min)(sx, sy);
                if (scale < 1.0f)
                {
                    Gdiplus::Matrix matrix;
                    matrix.Scale(scale, scale);
                    path.Transform(&matrix);
                    path.GetBounds(&bounds);
                }
            }
            Gdiplus::Matrix align;
            align.Translate(center.X - bounds.X - bounds.Width * 0.5f,
                center.Y - bounds.Y - bounds.Height * 0.5f);
            path.Transform(&align);
            path.GetBounds(&bounds);
            float dx = 0.0f;
            float dy = 0.0f;
            if (bounds.X < 0.5f) dx = 0.5f - bounds.X;
            else if (bounds.GetRight() > side - 0.5f) dx = side - 0.5f - bounds.GetRight();
            if (bounds.Y < 0.5f) dy = 0.5f - bounds.Y;
            else if (bounds.GetBottom() > side - 0.5f) dy = side - 0.5f - bounds.GetBottom();
            if (dx != 0.0f || dy != 0.0f)
            {
                Gdiplus::Matrix matrix;
                matrix.Translate(dx, dy);
                path.Transform(&matrix);
            }
            Gdiplus::SolidBrush brush(Gdiplus::Color(static_cast<Gdiplus::ARGB>(color)));
            g.FillPath(&brush, &path);
        }

        Gdiplus::PointF FooterPoint(int shape, float cx, float cy, float half, float bottomOpen, float frac)
        {
            if (shape == 0)
            {
                const float gapHalfAngle = bottomOpen / (2.0f * half) * (180.0f / kPi);
                const float angle = (90.0f + gapHalfAngle - frac * 2.0f * gapHalfAngle) * kPi / 180.0f;
                return Gdiplus::PointF(cx + half * std::cos(angle), cy + half * std::sin(angle));
            }
            const float gapHalf = bottomOpen * 0.5f;
            return Gdiplus::PointF(cx - gapHalf + frac * 2.0f * gapHalf, cy + half);
        }

        void DrawFooter(Gdiplus::Graphics& g, const Design& design, const Scene& scene, Palette colors,
            std::uint32_t muted, float stroke, float cx, float cy, float half, int shape, float bottomOpen)
        {
            const std::uint32_t active = Effective(scene.bottom.color, colors.text);
            const float scale = static_cast<float>((std::clamp)(design.footerStroke, 50, 150)) / 100.0f;
            const int activeCount = scene.bottom.fill < 0 ? 0
                : (std::clamp)(static_cast<int>(std::lround(scene.bottom.fill / 1000.0f * 4.0f)), 0, 4);

            if (design.FooterStyle() == 0)
            {
                const float dotR = (std::max)(0.4f, (std::min)(stroke * 0.45f * scale, bottomOpen * 0.101f));
                const float fractions[4] = { 0.125f, 0.375f, 0.625f, 0.875f };
                for (int i = 0; i < 4; ++i)
                {
                    const bool on = i < activeCount;
                    const Gdiplus::PointF p = FooterPoint(shape, cx, cy, half, bottomOpen, fractions[i]);
                    Gdiplus::SolidBrush brush(Gdiplus::Color(static_cast<Gdiplus::ARGB>(on ? active : muted)));
                    g.FillEllipse(&brush, p.X - dotR, p.Y - dotR, dotR * 2.0f, dotR * 2.0f);
                }
                return;
            }

            const float width = (std::max)(0.5f, stroke * scale);
            const float fill = ClampFill(scene.bottom.fill);
            if (shape == 0)
            {
                const float gapHalfAngle = bottomOpen / (2.0f * half) * (180.0f / kPi);
                const Gdiplus::RectF rc(cx - half, cy - half, half * 2.0f, half * 2.0f);
                Gdiplus::Pen trackPen(Gdiplus::Color(static_cast<Gdiplus::ARGB>(muted)), width);
                trackPen.SetLineCap(Gdiplus::LineCapRound, Gdiplus::LineCapRound, Gdiplus::DashCapRound);
                g.DrawArc(&trackPen, rc, 90.0f + gapHalfAngle, -2.0f * gapHalfAngle);
                if (fill > 0.0f)
                {
                    Gdiplus::Pen fillPen(Gdiplus::Color(static_cast<Gdiplus::ARGB>(active)), width);
                    fillPen.SetLineCap(Gdiplus::LineCapRound, Gdiplus::LineCapRound, Gdiplus::DashCapRound);
                    g.DrawArc(&fillPen, rc, 90.0f + gapHalfAngle, -2.0f * gapHalfAngle * fill);
                }
            }
            else
            {
                const float gapHalf = bottomOpen * 0.5f;
                const float left = cx - gapHalf;
                const float right = cx + gapHalf;
                const float y = cy + half;
                Gdiplus::Pen trackPen(Gdiplus::Color(static_cast<Gdiplus::ARGB>(muted)), width);
                trackPen.SetLineCap(Gdiplus::LineCapFlat, Gdiplus::LineCapFlat, Gdiplus::DashCapFlat);
                g.DrawLine(&trackPen, left, y, right, y);
                if (fill > 0.0f)
                {
                    Gdiplus::Pen fillPen(Gdiplus::Color(static_cast<Gdiplus::ARGB>(active)), width);
                    fillPen.SetLineCap(Gdiplus::LineCapFlat, Gdiplus::LineCapFlat, Gdiplus::DashCapFlat);
                    g.DrawLine(&fillPen, left, y, left + (right - left) * fill, y);
                }
            }
        }

        void DrawGlowTip(Gdiplus::Graphics& g, const RingGeometry& ring, float d0, float d1,
            float stroke, std::uint32_t color, float glow, int shape)
        {
            if (glow <= 0.0f || d1 <= d0) return;
            const float span = d1 - d0;
            const float tail = span * 0.16f;
            const float start = d1 - tail;
            if (start < d0) return;
            const std::uint32_t bright = Lighten(color, 0.45f);
            const float alpha = glow / 100.0f;
            const int a = static_cast<int>(alpha * 255.0f + 0.5f);
            const float width = stroke * 1.2f;
            const Gdiplus::LineCap cap = shape == 2 ? Gdiplus::LineCapFlat : Gdiplus::LineCapRound;
            Gdiplus::Pen pen(Gdiplus::Color(static_cast<Gdiplus::ARGB>(WithAlpha(bright, a))), width);
            pen.SetLineCap(cap, cap, Gdiplus::DashCapRound);
            Gdiplus::GraphicsPath path;
            AppendSegment(path, ring, start, d1);
            g.DrawPath(&pen, &path);
            const Gdiplus::PointF tip = ring.At(d1);
            const float radius = width * 0.5f * 1.15f;
            Gdiplus::SolidBrush brush(Gdiplus::Color(static_cast<Gdiplus::ARGB>(WithAlpha(bright, a))));
            g.FillEllipse(&brush, tip.X - radius, tip.Y - radius, radius * 2.0f, radius * 2.0f);
        }

        bool DecodeBase64(const std::wstring& text, std::array<std::uint8_t, 4096>& out)
        {
            if (text.empty()) return false;
            DWORD need = 0;
            if (!CryptStringToBinaryW(text.c_str(), static_cast<DWORD>(text.size()), CRYPT_STRING_BASE64,
                nullptr, &need, nullptr, nullptr))
                return false;
            if (need != 4096) return false;
            if (!CryptStringToBinaryW(text.c_str(), static_cast<DWORD>(text.size()), CRYPT_STRING_BASE64,
                out.data(), &need, nullptr, nullptr))
                return false;
            return need == 4096;
        }

        void DrawCenterBitmap(Gdiplus::Graphics& g, const Design& design, const Scene& scene, Palette colors,
            float cx, float cy, float side)
        {
            std::array<std::uint8_t, 4096> raw{};
            if (!DecodeBase64(design.bitmap, raw)) return;
            std::array<std::uint32_t, 1024> tex{};
            for (int i = 0; i < 1024; ++i)
            {
                tex[i] = static_cast<std::uint32_t>(raw[i * 4])
                    | (static_cast<std::uint32_t>(raw[i * 4 + 1]) << 8)
                    | (static_cast<std::uint32_t>(raw[i * 4 + 2]) << 16)
                    | (static_cast<std::uint32_t>(raw[i * 4 + 3]) << 24);
            }
            if (design.tint || colors.highContrast)
            {
                const std::uint32_t tintColor = Effective(scene.center.color, colors.text);
                const std::uint32_t r = (tintColor >> 16) & 0xffu;
                const std::uint32_t green = (tintColor >> 8) & 0xffu;
                const std::uint32_t b = tintColor & 0xffu;
                for (int i = 0; i < 1024; ++i)
                {
                    const std::uint32_t a = tex[i] >> 24;
                    tex[i] = (a << 24)
                        | ((r * a / 255u) << 16)
                        | ((green * a / 255u) << 8)
                        | (b * a / 255u);
                }
            }
            Gdiplus::Bitmap icon(32, 32, 32 * 4, PixelFormat32bppPARGB, reinterpret_cast<BYTE*>(tex.data()));
            if (icon.GetLastStatus() != Gdiplus::Ok) return;
            const float dsize = (std::clamp)(side * 0.42f * (scene.center.scale / 100.0f), side * 0.08f, side * (scene.outer ? .52f : .9f));
            const Gdiplus::InterpolationMode previous = g.GetInterpolationMode();
            g.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
            g.DrawImage(&icon, Gdiplus::RectF(cx - dsize * 0.5f, cy - dsize * 0.5f, dsize, dsize),
                0, 0, 32, 32, Gdiplus::UnitPixel, nullptr);
            g.SetInterpolationMode(previous);
        }
    }

    Placement Place(bool enabled, bool horizontal, int height, int gap, int availableWidth)
    {
        if (!enabled) return {};
        const int side = horizontal ? height : (std::min)(height, availableWidth);
        if (side <= 0) return {};
        return horizontal ? Placement{ 0, 0, side, side + gap, 0 }
            : Placement{ (availableWidth - side) / 2, 0, side, 0, side + gap };
    }

    Palette Colors(bool light)
    {
        return light ? Palette{ 0xff16212b, 0xff0065b2, 0xff00784e }
            : Palette{ 0xfff6f9ff, 0xff5dcaff, 0xff61e3a2 };
    }

    bool Image::Update(int side, const Design& design, const Scene& scene, Palette colors)
    {
        if (side < 8 || side > 512) return false;
        if (side == size && design == lastDesign && scene == lastScene && colors == palette) return true;

        const std::size_t area = static_cast<std::size_t>(side) * side;
        size = 0;
        pixels.assign(area, 0u);

        using namespace Gdiplus;
        Bitmap bitmap(side, side, side * 4, PixelFormat32bppPARGB, reinterpret_cast<BYTE*>(pixels.data()));
        if (bitmap.GetLastStatus() != Ok) return false;
        Graphics g(&bitmap);
        if (g.Clear(Color(0u)) != Ok) return false;
        g.SetPageUnit(UnitPixel);
        g.SetSmoothingMode(SmoothingModeAntiAlias);
        g.SetPixelOffsetMode(PixelOffsetModeHalf);
        g.SetTextRenderingHint(TextRenderingHintAntiAliasGridFit);

        const float s = static_cast<float>(side);
        const float cx = s * 0.5f;
        const float cy = s * 0.5f;
        const float half = s * 0.40f;

        RingGeometry ring;
        if (!BuildRing(design.shape, cx, cy, half, s * 0.10f, ring))
        {
            size = 0;
            return false;
        }

        const float baseStroke = (std::max)(1.0f, s * 0.0704f);
        const float strokeScale = design.stroke == 0 ? 1.0f : (design.stroke == 1 ? 1.25f : 1.5f);
        const float stroke = baseStroke * strokeScale;

        const std::uint32_t textColor = colors.text ? colors.text : 0xff000000u;
        const int trackAlpha = colors.highContrast
            ? (std::max)(design.track, 50)
            : (std::clamp)(design.track, 0, 100);
        const std::uint32_t muted = WithAlpha(textColor, static_cast<int>(trackAlpha * 2.55f + 0.5f));

        const bool footerVisible = scene.footer;
        const bool topVisible = !scene.top.text.empty();
        const bool centerBitmap = scene.bitmap && !design.bitmap.empty();

        // The footer has its own ink bounds. Reserve room on both sides for the
        // rounded caps of the progress arcs, even at the heaviest stroke.
        const float footStroke = stroke * design.footerStroke / 100.f;
        const float footerSpan = (std::clamp)(4.f * (footStroke * .9f + s * .03f), s * .44f,
            design.shape != 0 ? s * .53f : s * .61f);
        const float footerClearance = design.FooterStyle() ? stroke + footStroke + s * .066f : stroke + s * .066f;
        const float bottomOpen = footerVisible ? (std::min)(footerSpan + footerClearance,
            design.shape == 0 ? s * .95f : s * .69f) : 0.f;
        const float trackStart = footerVisible ? bottomOpen * 0.5f : 0.0f;
        const float trackEnd = footerVisible ? ring.length - bottomOpen * 0.5f : ring.length;
        const float trackLength = (std::max)(1e-3f, trackEnd - trackStart);

        float topEm = 0.0f;
        float topOpen = 0.0f;
        if (topVisible)
        {
            topEm = (std::clamp)(s * 0.22f * (scene.top.scale / 100.0f), s * 0.05f, s * 0.35f);
            const float ink = (std::min)(s * .49f, InkWidth(scene.top.text, topEm));
            const float clearance = stroke * 0.5f + s * 0.04f;
            if (design.shape == 0)
            {
                const float ratio = (std::min)(1.0f, (ink * 0.5f + clearance) / half);
                topOpen = (std::max)(2.0f * half * std::asin(ratio), half * 0.55f);
            }
            else
            {
                topOpen = (std::max)(ink + 2.0f * clearance, half * 0.55f);
            }
        }
        else if (scene.dual)
        {
            topOpen = half * 0.42f;
        }
        topOpen = (std::min)(topOpen, trackLength * 0.5f);

        const float topCenter = ring.length * 0.5f;
        const float topStart = topOpen > 0.0f ? topCenter - topOpen * 0.5f : topCenter;
        const float topEnd = topOpen > 0.0f ? topCenter + topOpen * 0.5f : topCenter;
        const auto progressOf = [&](float d)
        {
            return (std::clamp)((d - trackStart) / trackLength, 0.0f, 1.0f);
        };
        const float pTopStart = progressOf(topStart);
        const float pTopEnd = progressOf(topEnd);

        const int shape = design.shape;
        const LineCap cap = shape == 2 ? LineCapFlat : LineCapRound;
        const LineJoin join = shape == 2 ? LineJoinMiter : LineJoinRound;
        const auto drawSegment = [&](float p0, float p1, const Pen& pen)
        {
            if (p1 <= p0) return;
            const float d0 = trackStart + p0 * trackLength;
            const float d1 = trackStart + p1 * trackLength;
            GraphicsPath path;
            AppendSegment(path, ring, d0, d1);
            g.DrawPath(&pen, &path);
        };

        if (scene.outer)
        {
            const float trackWidth = colors.highContrast ? stroke * 0.5f : stroke;
            Pen trackPen(Color(static_cast<ARGB>(muted)), trackWidth);
            trackPen.SetLineCap(cap, cap, DashCapRound);
            trackPen.SetLineJoin(join);
            if (topOpen > 0.0f)
            {
                drawSegment(0.0f, pTopStart, trackPen);
                drawSegment(pTopEnd, 1.0f, trackPen);
            }
            else
            {
                drawSegment(0.0f, 1.0f, trackPen);
            }

            if (scene.dual)
            {
                const float leftF = ClampFill(scene.left.fill);
                if (leftF > 0.0f)
                {
                    Pen pen(Color(Effective(scene.left.color, colors.cpu)), stroke);
                    pen.SetLineCap(cap, cap, DashCapRound);
                    pen.SetLineJoin(join);
                    drawSegment(0.0f, pTopStart * leftF, pen);
                    if (scene.glow > 0 && scene.left.fill < 1000)
                        DrawGlowTip(g, ring, trackStart, trackStart + pTopStart * leftF * trackLength,
                            stroke, Effective(scene.left.color, colors.cpu), static_cast<float>(scene.glow), shape);
                }
                const float rightF = ClampFill(scene.right.fill);
                if (rightF > 0.0f)
                {
                    Pen pen(Color(Effective(scene.right.color, colors.memory)), stroke);
                    pen.SetLineCap(cap, cap, DashCapRound);
                    pen.SetLineJoin(join);
                    const float pStart = pTopEnd + (1.0f - pTopEnd) * (1.0f - rightF);
                    drawSegment(pStart, 1.0f, pen);
                    if (scene.glow > 0 && scene.right.fill < 1000)
                        DrawGlowTip(g, ring, trackStart + pStart * trackLength, trackEnd,
                            stroke, Effective(scene.right.color, colors.memory), static_cast<float>(scene.glow), shape);
                }
            }
            else
            {
                const float f = ClampFill(scene.left.fill);
                if (f > 0.0f)
                {
                    Pen pen(Color(Effective(scene.left.color, colors.cpu)), stroke);
                    pen.SetLineCap(cap, cap, DashCapRound);
                    pen.SetLineJoin(join);
                    const float advance = f * (pTopStart + 1.f - pTopEnd);
                    const float tip = advance <= pTopStart ? advance : pTopEnd + advance - pTopStart;
                    drawSegment(0.f, (std::min)(advance, pTopStart), pen);
                    if (tip > pTopEnd) drawSegment(pTopEnd, tip, pen);
                    if (scene.glow > 0 && scene.left.fill < 1000)
                        DrawGlowTip(g, ring, advance > pTopStart ? topEnd : trackStart, trackStart + tip * trackLength,
                            stroke, Effective(scene.left.color, colors.cpu), static_cast<float>(scene.glow), shape);
                }
            }
        }

        if (footerVisible)
            DrawFooter(g, design, scene, colors, muted, stroke, cx, cy, half, shape, footerSpan);

        if (topVisible)
            DrawMark(g, scene.top.text, topEm, PointF(cx, cy - half), Effective(scene.top.color, textColor),
                s, s * .49f, s * .22f);

        if (centerBitmap)
        {
            DrawCenterBitmap(g, design, scene, colors, cx, cy, s);
        }
        else if (!scene.center.text.empty())
        {
            const bool symbol = ContainsPua(scene.center.text);
            float em = s * (symbol ? 0.32f : 0.38f) * (scene.center.scale / 100.0f);
            if (!symbol && IsDigits(scene.center.text) && scene.center.text.size() >= 3)
                em *= 0.79f;
            em = (std::clamp)(em, s * 0.06f, s * 0.72f);
            const float box = scene.outer ? s * (shape == 0 ? .57f : .62f) : s * .92f;
            DrawMark(g, scene.center.text, em, PointF(cx, cy), Effective(scene.center.color, textColor),
                s, box, topVisible ? s * .45f : box);
        }

        size = side;
        lastDesign = design;
        lastScene = scene;
        palette = colors;
        return true;
    }
}
