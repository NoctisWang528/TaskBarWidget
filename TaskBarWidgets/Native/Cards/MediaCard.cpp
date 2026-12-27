#include "CardPch.h"
#include "CardDraw.h"
#include "CardWindow.h"

namespace Cards::Paint
{
    namespace
    {
        constexpr float Cover{ Layout::MediaCover };
        constexpr float Gap{ 12.0f };
        constexpr float LyricHeight{ 46.0f };

        void Text(ID2D1DeviceContext* context, Graphics& graphics, const std::wstring& value,
            const std::wstring& family, float size, int weight, Color color, D2D1_RECT_F rect,
            DWRITE_TEXT_ALIGNMENT alignment = DWRITE_TEXT_ALIGNMENT_LEADING)
        {
            if (!context || value.empty()) return;
            D2D1_MATRIX_3X2_F transform{};
            context->GetTransform(&transform);
            const auto layout = graphics.TextLayout(value, family, size, weight,
                rect.right - rect.left, rect.bottom - rect.top, false, false, false,
                true, transform._11, alignment, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            const auto brush = graphics.Brush(context, color);
            if (layout && brush) context->DrawTextLayout(D2D1::Point2F(rect.left, rect.top),
                layout.Get(), brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }

        const MediaSource* SelectedSource(const MediaState& media)
        {
            for (const auto& source : media.sources)
                if (source.id == media.selectedSourceId) return &source;
            return nullptr;
        }

        void DrawTransport(ID2D1DeviceContext* context, const Draw::Palette& palette,
            const Snapshot& snapshot, Layout::Table& regions,
            float centerX, float centerY, const Interaction& interaction, bool rebuildRegions)
        {
            const float radius = 21.0f;
            const float smallSize = 16.0f;
            const struct { float offset; Glyph glyph; const wchar_t* action; const wchar_t* name; bool enabled; } buttons[] = {
                { -62.0f, Glyph::Previous, L"previous", L"上一首", snapshot.media.canPrevious },
                { 0.0f, snapshot.media.isPlaying ? Glyph::Pause : Glyph::Play, L"playPause", L"播放/暂停", snapshot.media.canPlayPause },
                { 62.0f, Glyph::Next, L"next", L"下一首", snapshot.media.canNext },
            };
            for (const auto& button : buttons)
            {
                const bool primary = button.offset == 0.0f;
                const float size = primary ? radius * 2.0f : 32.0f;
                const float left = centerX + button.offset - size / 2.0f;
                const float top = centerY - size / 2.0f;
                const D2D1_RECT_F rect = Draw::Rect(left, top, left + size, top + size);
                const int id = 100 + static_cast<int>(button.offset);
                Draw::ControlBackground(context, rect, size / 2.0f,
                    primary ? WithAlpha(palette.primary, 0.14f) : palette.fill, palette.accent,
                    interaction, id, button.enabled);
                const float glyphSize = primary ? 20.0f : smallSize;
                DrawGlyph(context, button.glyph, WithAlpha(palette.primary, button.enabled ? 1.0f : 0.4f),
                    left + (size - glyphSize) / 2.0f, top + (size - glyphSize) / 2.0f, glyphSize);
                if (rebuildRegions) Draw::AddButton(regions, id, rect, button.action,
                    button.name, button.enabled);
            }
        }

        void DrawLyrics(ID2D1DeviceContext* context, Graphics& graphics, const Draw::Palette& palette,
            const CardEnvironment& environment, const Snapshot& snapshot,
            const LyricTransition& transition, float left, float top, float width)
        {
            const auto& lyrics = snapshot.lyrics;
            const bool displayable = lyrics.available && !lyrics.isPureMusic &&
                (!lyrics.current.empty() || !lyrics.next.empty() || lyrics.currentLineIndex >= 0);
            // Borrow the snapshot strings for scan frames, including long translations.
            std::wstring status;
            if (!displayable)
            {
                if (snapshot.media.title.empty()) status = L"等待播放...";
                else if (lyrics.scene == L"searching") status = L"正在检索歌词...";
                else status = L"暂未找到歌词";
            }
            const auto& main = displayable ? lyrics.current : status;
            const std::wstring ellipsis{ L"\u2026" };
            const auto& secondary = lyrics.translationMode
                ? (lyrics.currentTranslation.empty() ? ellipsis : lyrics.currentTranslation) : lyrics.next;
            const float layoutScale = std::clamp(static_cast<float>(lyrics.layoutScalePercent) / 100.0f,
                0.25f, 4.0f);
            const float requestedSize = std::clamp(static_cast<float>(lyrics.fontSize), 5.0f, 72.0f);
            // Keep the playing-line baseline fixed while next/translated text
            // arrives or disappears. Empty-state messages still use one row.
            const bool twoRows = displayable && LyricHeight >= requestedSize * 2.4f;
            const float rowHeight = LyricHeight / (twoRows ? 2.0f : 1.0f);
            const float mainSize = std::min(requestedSize, std::max(11.2f * layoutScale, rowHeight * 0.92f));
            const float secondarySize = std::max(9.0f * layoutScale, mainSize * 0.92f);
            const auto& family = lyrics.fontFamily.empty() ? environment.fontFamily : lyrics.fontFamily;
            const auto primary = palette.primary;
            auto secondaryColor = palette.secondary;
            if (!environment.highContrast && lyrics.translationMode && lyrics.currentTranslation.empty())
                secondaryColor.a *= 0.55f;
            Color shadowColor = WithAlpha(Color{ 0, 0, 0, 1 }, 0.36f);
            if (lyrics.textShadow.empty() || lyrics.textShadow == L"none" || environment.highContrast)
                shadowColor.a = 0.0f;

            const auto row = [&](const std::wstring& text, float size, Color color, float rowTop,
                float scan)
            {
                if (text.empty() || width <= 0.0f || !graphics.DWrite()) return;
                const bool scanning = std::isfinite(scan) && scan >= 0.0f;
                D2D1_MATRIX_3X2_F transform{};
                context->GetTransform(&transform);
                const auto layout = graphics.TextLayout(text, family, size, lyrics.fontWeight,
                    width, rowHeight, lyrics.fontItalic, lyrics.fontUnderline, lyrics.fontStrikeOut,
                    !scanning, transform._11);
                if (!layout) return;
                DWRITE_TEXT_METRICS metrics{};
                if (FAILED(layout->GetMetrics(&metrics))) return;
                const float textWidth = metrics.widthIncludingTrailingWhitespace;
                const float progress = scanning ? std::clamp(scan, 0.0f, 1.0f) : 0.0f;
                const float overflow = std::max(0.0f, textWidth - width);
                const float shift = scanning ? -std::clamp(progress * textWidth - width * 0.65f,
                    0.0f, overflow) : 0.0f;
                const float alignedLeft = lyrics.textAlignment == L"Right" ? std::max(0.0f, width - textWidth)
                    : lyrics.textAlignment == L"Center" ? std::max(0.0f, (width - textWidth) / 2.0f) : 0.0f;
                const float textLeft = left + (overflow > 0.5f ? shift : alignedLeft);
                // Keep one measured layout for the base, shadow and scan. Scan width
                // belongs to the full line, not to the viewport or an ellipsized copy.
                const auto draw = [&](Color ink, float y)
                {
                    const auto brush = graphics.Brush(context, ink);
                    if (brush) context->DrawTextLayout(D2D1::Point2F(textLeft, y), layout.Get(), brush.Get());
                };
                const auto rect = Draw::Rect(left, rowTop, left + width, rowTop + rowHeight);
                context->PushAxisAlignedClip(rect, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
                if (shadowColor.a > 0.0f) draw(shadowColor, rowTop + 1.0f);
                draw(scanning && !environment.highContrast ? palette.secondary : color, rowTop);
                if (scanning && progress > 0.0f)
                {
                    const float scanRight = std::clamp(textLeft + textWidth * progress, left, left + width);
                    context->PushAxisAlignedClip(Draw::Rect(left, rowTop, scanRight, rect.bottom),
                        D2D1_ANTIALIAS_MODE_ALIASED);
                    draw(palette.primary, rowTop);
                    context->PopAxisAlignedClip();
                }
                context->PopAxisAlignedClip();
            };

            // Clip the rolling rows so they cannot paint over metadata or transport.
            const float wrap = environment.reducedMotion || !lyrics.animateTransition ? 1.0f
                : std::clamp(transition.progress, 0.0f, 1.0f);
            context->PushAxisAlignedClip(Draw::Rect(left, top, left + width, top + LyricHeight),
                D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            if (wrap < 0.999f && !transition.previous.empty())
            {
                const float shift = wrap * rowHeight;
                const float alpha = 1.0f - wrap;
                row(transition.previous, mainSize, WithAlpha(primary, primary.a * alpha),
                    top - shift, -1.0f);
                if (twoRows && !transition.previousSecondary.empty())
                    row(transition.previousSecondary, secondarySize,
                        WithAlpha(secondaryColor, secondaryColor.a * alpha), top + rowHeight - shift, -1.0f);
            }
            const float enter = (1.0f - wrap) * rowHeight;
            row(main, mainSize, WithAlpha(primary, primary.a * (0.35f + 0.65f * wrap)), top + enter,
                displayable ? static_cast<float>(lyrics.wordScan) : -1.0f);
            if (twoRows && !secondary.empty()) row(secondary, secondarySize,
                WithAlpha(secondaryColor, secondaryColor.a * (0.35f + 0.65f * wrap)),
                top + rowHeight + enter, -1.0f);
            context->PopAxisAlignedClip();
        }
    }

    void Media(ID2D1DeviceContext* context, const Snapshot& snapshot, const CoverTransition& transition,
        const LyricTransition& lyricTransition, const CardEnvironment& environment,
        Layout::Table& regions, float widthDip, float heightDip, const Interaction& interaction,
        MediaLayer layer, bool rebuildRegions)
    {
        if (!context || !environment.graphics) return;
        Graphics& graphics = *environment.graphics;
        const Draw::Palette palette = Draw::Colors(environment);
        const float left = Layout::Padding;
        const float top = Layout::Padding;
        const float contentWidth = widthDip - Layout::Padding * 2.0f;

        const bool stable = layer != MediaLayer::Dynamic;
        const bool dynamic = layer != MediaLayer::Stable;

        if (dynamic)
        {
            const D2D1_RECT_F cover = Draw::Rect(left, top, left + Cover, top + Cover);
            // One bitmap brush replaces the solid backing and rectangular clips.
            // Both images use the same rounded silhouette during a crossfade.
            const auto shape = D2D1::RoundedRect(cover, 9.0f, 9.0f);
            Microsoft::WRL::ComPtr<ID2D1BitmapBrush1> brush;
            const auto drawCover = [&](ID2D1Bitmap1* bitmap, float opacity)
            {
                const auto size = bitmap->GetSize();
                const D2D1_BRUSH_PROPERTIES properties{ opacity, D2D1::Matrix3x2F(
                    Cover / size.width, 0, 0, Cover / size.height, cover.left, cover.top) };
                if (brush)
                {
                    brush->SetBitmap(bitmap);
                    brush->SetOpacity(opacity);
                    brush->SetTransform(properties.transform);
                }
                else if (FAILED(context->CreateBitmapBrush(bitmap, nullptr, &properties, brush.GetAddressOf())))
                {
                    context->DrawBitmap(bitmap, cover, opacity, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
                    return;
                }
                context->FillRoundedRectangle(shape, brush.Get());
            };
            if (auto* bitmap = graphics.DecodeImage(snapshot.media.coverDataUrl,
                static_cast<int>(Cover * 2.0f), static_cast<int>(Cover * 2.0f)))
                drawCover(bitmap, 1.0f);
            else
            {
                // Keep the cover silhouette even when the chosen text font lacks music symbols.
                Draw::FillRound(context, cover, shape.radiusX, palette.fill);
                Text(context, graphics, L"\u266B", L"Segoe UI Symbol", 32.0f, 400,
                    palette.secondary, cover, DWRITE_TEXT_ALIGNMENT_CENTER);
            }
            if (transition.previous && transition.previousOpacity > 0.01f)
                drawCover(transition.previous, transition.previousOpacity);
            if (rebuildRegions) Draw::AddButton(regions, 1, cover, L"cover", L"封面", false, false);
        }

        if (stable)
        {
            // Metadata column.
            const float metadataLeft = left + Cover + Gap;
            const float metadataWidth = contentWidth - Cover - Gap - 44.0f;
            Text(context, graphics, snapshot.media.title.empty() ? L"未在播放" : snapshot.media.title,
                environment.fontFamily, 15.0f, 600, palette.primary,
                Draw::Rect(metadataLeft, top, metadataLeft + metadataWidth,
                    top + (snapshot.media.artist.empty() ? 40.0f : 22.0f)));
            Text(context, graphics, snapshot.media.artist, environment.fontFamily, 12.0f, 400,
                palette.secondary, Draw::Rect(metadataLeft, top + 22.0f, metadataLeft + metadataWidth, top + 40.0f));

            // Source selector with its icon and chevron.
            const float sourceTop = top + Cover - 34.0f;
            const D2D1_RECT_F sourceRect = Draw::Rect(metadataLeft, sourceTop,
                metadataLeft + metadataWidth, sourceTop + 34.0f);
            Draw::ControlBackground(context, sourceRect, 9.0f, palette.fill,
                palette.accent, interaction, 2, !snapshot.media.sources.empty());
            if (rebuildRegions) Draw::AddButton(regions, 2, sourceRect, L"showSources", L"选择播放来源",
                !snapshot.media.sources.empty());
            const auto* source = SelectedSource(snapshot.media);
            float labelLeft = sourceRect.left + 10.0f;
            if (source && !source->iconDataUrl.empty())
            {
                if (auto* icon = graphics.DecodeImage(source->iconDataUrl, 20, 20))
                {
                    const float iconLeft = sourceRect.left + 8.0f;
                    context->DrawBitmap(icon, Draw::Rect(iconLeft, sourceTop + 7.0f, iconLeft + 20.0f, sourceTop + 27.0f),
                        1.0f, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
                    labelLeft = iconLeft + 28.0f;
                }
            }
            const auto& label = source ? source->label : snapshot.media.source;
            Text(context, graphics, label.empty() ? L"暂无播放来源" : label, environment.fontFamily, 12.0f,
                400, snapshot.media.sources.empty() ? palette.secondary : palette.primary,
                Draw::Rect(labelLeft, sourceTop, sourceRect.right - 32.0f, sourceRect.bottom));
            DrawGlyph(context, Glyph::Chevron, palette.secondary,
                sourceRect.right - 24.0f, sourceTop + 10.0f, 12.0f);

            // Settings gear pinned top-right.
            const D2D1_RECT_F gear = Draw::Rect(left + contentWidth - 32.0f, top,
                left + contentWidth, top + 32.0f);
            Draw::ControlBackground(context, gear, 16.0f, palette.fill,
                palette.accent, interaction, 3);
            DrawGlyph(context, Glyph::Settings, WithAlpha(palette.primary, 0.85f), gear.left + 8.0f,
                gear.top + 8.0f, 16.0f);
            if (rebuildRegions) Draw::AddButton(regions, 3, gear, L"openSettings", L"设置");
        }

        // Lyrics viewport.
        const float lyricTop = top + Cover + 10.0f;
        if (dynamic) DrawLyrics(context, graphics, palette, environment, snapshot, lyricTransition, left, lyricTop,
            contentWidth);

        // Share one centre line and leave equal gaps to the lyric and time rows.
        const float progressTop = heightDip - Layout::Padding - 18.0f;
        const float transportCenter = (lyricTop + LyricHeight + progressTop) / 2.0f;
        if (stable) DrawTransport(context, palette, snapshot, regions,
            widthDip / 2.0f, transportCenter, interaction, rebuildRegions);

        if (dynamic)
        {
            // Progress + times.
            const double elapsed = snapshot.media.canSeek
                ? interaction.SliderValue(4, snapshot.media.position, snapshot.media.duration)
                : snapshot.media.position;
            const std::wstring position = FormatDuration(elapsed);
            const std::wstring duration = FormatDuration(snapshot.media.duration);
            // Keep the hour form within the same 40 DIP slots on either side of the rail.
            const float timeSize = duration.size() > 5 || position.size() > 5 ? 10.0f : 11.0f;
            Text(context, graphics, position, environment.fontFamily, timeSize, 400, palette.secondary,
                Draw::Rect(left, progressTop, left + 40.0f, progressTop + 17.0f));
            const float railLeft = left + 44.0f;
            const float railRight = left + contentWidth - 44.0f;
            const float railTop = progressTop + 7.0f;
            const float ratio = snapshot.media.duration > 0.0
                ? static_cast<float>(elapsed / snapshot.media.duration) : 0.0f;
            const float feedback = !snapshot.media.canSeek ? 0.0f
                : interaction.pressed == 4 ? 0.18f : 0.10f * interaction.Hover(4);
            Draw::Progress(context, Draw::Rect(railLeft, railTop, railRight, railTop + 3.0f), ratio,
                Mix(palette.track, palette.accent, feedback), Mix(palette.accent, palette.primary, feedback),
                true, snapshot.media.canSeek && interaction.focused == 4, palette.accent,
                snapshot.media.canSeek ? &interaction : nullptr, 4);
            Text(context, graphics, duration, environment.fontFamily, timeSize, 400, palette.secondary,
                Draw::Rect(railRight + 4.0f, progressTop, left + contentWidth, progressTop + 17.0f),
                DWRITE_TEXT_ALIGNMENT_TRAILING);
            if (rebuildRegions) Draw::AddSlider(regions, 4, Draw::Rect(railLeft, railTop - 8.0f, railRight, railTop + 11.0f),
                L"seek", L"播放进度", snapshot.media.canSeek);
        }
    }
}
