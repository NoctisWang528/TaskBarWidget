#include "CardPch.h"
#include "CardDraw.h"

namespace Cards::Paint
{
    namespace
    {
        constexpr float HeaderHeight{ 28.0f };
        constexpr float StatusHeight{ 20.0f };
        constexpr float LinkedToggleRow{ 30.0f };
        constexpr float SummaryHeight{ 16.0f };
        constexpr float ExpanderHeight{ 26.0f };
        constexpr float IndividualRow{ 28.0f };
        constexpr float MonitorHeaderHeight{ 22.0f };
        constexpr float SliderRowHeight{ 30.0f };
        constexpr float ChipHeight{ 30.0f };
        constexpr float ChipGap{ 6.0f };
        constexpr float MonitorGap{ 10.0f };
        constexpr float EmptyStateHeight{ 54.0f };

        bool ShowsBrightnessSlider(const DisplayState& state, const DisplayMonitorState& monitor)
        {
            return monitor.showBrightness &&
                !(state.linked && monitor.supportsBrightness && !monitor.excludedFromSync);
        }

        int SelectorCount(const DisplayMonitorState& monitor)
        {
            return (monitor.showInputSource ? 1 : 0) + (monitor.showColorTemperature ? 1 : 0) +
                (monitor.showPowerState ? 1 : 0) + (monitor.showRotation ? 1 : 0) +
                (monitor.showRefreshRate ? 1 : 0);
        }

        int BrightnessMonitorCount(const DisplayState& state)
        {
            int count = 0;
            for (const auto& monitor : state.monitors) if (monitor.supportsBrightness) ++count;
            return count;
        }

        std::wstring OrientationLabel(int orientation)
        {
            switch (orientation)
            {
            case 0: return L"横向";
            case 1: return L"纵向";
            case 2: return L"横向翻转";
            case 3: return L"纵向翻转";
            default: return L"未知";
            }
        }

        std::wstring PercentText(int value, bool known)
        {
            return known ? FormatPercent(value) + L"%" : L"—";
        }

        void DrawSwitch(ID2D1DeviceContext* context, const CardEnvironment& environment, const Draw::Palette& palette,
            const Interaction& interaction, Layout::Table& regions, int id, float left, float top,
            bool on, bool enabled, const std::wstring& action, const std::wstring& name)
        {
            const auto track = Draw::Rect(left, top + 5.0f, left + 36.0f, top + 25.0f);
            if (interaction.glass && interaction.compositedGlass)
            {
                if (interaction.glassControls)
                {
                    GlassControl control;
                    control.id = id;
                    control.kind = GlassControl::Kind::Toggle;
                    control.on = on;
                    const float knobX = left + (on ? 27.0f : 9.0f);
                    control.bounds = Draw::Rect(knobX - 9.0f, top + 1.0f, knobX + 9.0f, top + 19.0f);
                    control.radius = 9.0f;
                    control.track = track;
                    control.trackColor = palette.track;
                    control.fillColor = palette.accent;
                    control.ratio = on ? 1.0f : 0.0f;
                    control.enabled = enabled;
                    control.hover = enabled ? interaction.Hover(id) : 0.0f;
                    control.pressed = enabled && interaction.pressed == id;
                    control.focused = enabled && interaction.focused == id;
                    control.ink = palette.accent;
                    interaction.glassControls->push_back(control);
                }
            }
            else
            {
                const auto trackColor = on ? Mix(palette.accent, palette.primary, 0.08f) : palette.track;
                const auto opacity = enabled ? 1.0f : 0.45f;
                Draw::FillRound(context, track, 10.0f, WithAlpha(trackColor, trackColor.a * opacity));
                const float knobX = on ? track.right - 10.0f : track.left + 10.0f;
                const float hover = enabled ? interaction.Hover(id) : 0.0f;
                const float radius = 7.0f + 0.5f * hover;
                Draw::FillRound(context, Draw::Rect(knobX - radius, track.top + 10.0f - radius,
                    knobX + radius, track.top + 10.0f + radius), radius,
                    WithAlpha(environment.highContrast ? palette.primary : Color{ 1, 1, 1, 1 }, opacity));
                if (enabled && interaction.focused == id)
                    Draw::StrokeRound(context, Draw::Rect(left - 1, top + 4, left + 37, top + 26), 11.0f,
                        palette.accent, 1.5f);
            }
            Draw::AddButton(regions, id, Draw::Rect(left - 2.0f, top + 3.0f, left + 38.0f, top + 27.0f),
                action, name, enabled);
        }

        float DrawSliderRow(ID2D1DeviceContext* context, Graphics& graphics, const CardEnvironment& environment,
            const Draw::Palette& palette, Layout::Table& regions, const Interaction& interaction,
            float left, float top, float width, int id, const std::wstring& label, const std::wstring& valueText,
            float ratio, const std::wstring& action, const std::wstring& name, bool enabled)
        {
            Draw::Text(context, graphics, label, environment.fontFamily, 11.0f, 500, palette.secondary,
                Draw::Rect(left, top, left + 52.0f, top + SliderRowHeight), DWRITE_TEXT_ALIGNMENT_LEADING,
                false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            const float sliderLeft = left + 56.0f;
            const float sliderRight = left + width - 44.0f;
            const float railTop = top + SliderRowHeight / 2.0f - 1.5f;
            const float shown = enabled ? static_cast<float>(interaction.SliderValue(id, ratio)) : ratio;
            const float feedback = !enabled ? 0.0f :
                interaction.pressed == id ? 0.18f : 0.10f * interaction.Hover(id);
            const bool focused = enabled && interaction.focused == id;
            Draw::Progress(context, Draw::Rect(sliderLeft, railTop, sliderRight, railTop + 3.0f), shown,
                Mix(palette.track, palette.accent, feedback),
                Mix(palette.accent, palette.primary, feedback),
                true, focused, palette.accent, enabled ? &interaction : nullptr, id);
            Draw::AddSlider(regions, id, Draw::Rect(sliderLeft, railTop - 10.0f, sliderRight, railTop + 12.0f),
                action, name, enabled);
            const float valueLeft = sliderRight + (interaction.glass ? 13.0f : 8.0f);
            const auto layout = Draw::FittedValueLayout(graphics, valueText, environment.fontFamily, 11.5f,
                600, left + width - valueLeft, SliderRowHeight, DWRITE_TEXT_ALIGNMENT_TRAILING);
            const auto brush = graphics.Brush(context, enabled ? palette.primary : palette.secondary);
            if (layout && brush)
                context->DrawTextLayout(D2D1::Point2F(valueLeft, top), layout.Get(), brush.Get(),
                    D2D1_DRAW_TEXT_OPTIONS_CLIP);
            return top + SliderRowHeight;
        }

        void DrawChip(ID2D1DeviceContext* context, Graphics& graphics, const CardEnvironment& environment,
            const Draw::Palette& palette, Layout::Table& regions, const Interaction& interaction,
            float left, float top, float width, int id, const std::wstring& label, const std::wstring& value,
            const std::wstring& action, const std::wstring& name, bool enabled)
        {
            const auto chip = Draw::Rect(left, top, left + width, top + ChipHeight);
            Draw::ControlBackground(context, chip, 9.0f, palette.fill, palette.accent, interaction, id, enabled);
            const auto ink = enabled ? palette.primary : WithAlpha(palette.secondary, 0.75f);
            Draw::Text(context, graphics, label, environment.fontFamily, 10.0f, 500, palette.secondary,
                Draw::Rect(left + 9.0f, top, left + 44.0f, top + ChipHeight), DWRITE_TEXT_ALIGNMENT_LEADING,
                false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            Draw::Text(context, graphics, value, environment.fontFamily, 11.5f, 500, ink,
                Draw::Rect(left + 45.0f, top, left + width - 22.0f, top + ChipHeight),
                DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            DrawGlyph(context, Glyph::Chevron, WithAlpha(enabled ? palette.primary : palette.secondary, 0.75f),
                left + width - 18.0f, top + 9.0f, 12.0f);
            Draw::AddButton(regions, id, chip, action, name, enabled);
        }
    }

    float DisplayHeight(const Snapshot& snapshot, const CardEnvironment&, float widthDip,
        bool individualsExpanded)
    {
        UNREFERENCED_PARAMETER(widthDip);
        const auto& state = snapshot.display;
        float height = Layout::Padding + HeaderHeight + 4.0f;
        if (state.refreshing || !state.status.empty()) height += StatusHeight;
        if (state.linkedAvailable)
        {
            height += LinkedToggleRow;
            if (state.linked)
            {
                height += SliderRowHeight + SummaryHeight + ExpanderHeight;
                if (individualsExpanded)
                    height += BrightnessMonitorCount(state) * IndividualRow;
            }
            height += 8.0f;
        }
        if (state.monitors.empty())
        {
            height += EmptyStateHeight;
        }
        else
        {
            for (size_t index = 0; index < state.monitors.size(); ++index)
            {
                const auto& monitor = state.monitors[index];
                height += MonitorHeaderHeight;
                if (ShowsBrightnessSlider(state, monitor)) height += SliderRowHeight;
                if (monitor.showContrast) height += SliderRowHeight;
                if (monitor.showVolume) height += SliderRowHeight;
                const int chips = SelectorCount(monitor);
                if (chips > 0)
                {
                    const int rows = (chips + 1) / 2;
                    height += rows * ChipHeight + (rows - 1) * ChipGap;
                }
                if (index + 1 < state.monitors.size()) height += MonitorGap;
            }
        }
        height += Layout::Padding;
        return height;
    }

    void Display(ID2D1DeviceContext* context, const Snapshot& snapshot, const CardEnvironment& environment,
        Layout::Table& regions, float widthDip, float heightDip, const Interaction& interaction,
        bool individualsExpanded)
    {
        UNREFERENCED_PARAMETER(heightDip);
        if (!context || !environment.graphics) return;
        Graphics& graphics = *environment.graphics;
        const Draw::Palette palette = Draw::Colors(environment);
        const auto& state = snapshot.display;
        const float left = Layout::Padding;
        const float right = widthDip - Layout::Padding;
        const float width = right - left;
        float top = Layout::Padding;

        // Header: title and action buttons.
        const float headerTop = top;
        const float headerBottom = top + HeaderHeight;
        Draw::Text(context, graphics, L"显示器", environment.fontFamily, 14.0f, 600, palette.primary,
            Draw::Rect(left, headerTop, left + 90.0f, headerBottom), DWRITE_TEXT_ALIGNMENT_LEADING,
            false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        const auto settingsRect = Draw::Rect(right - 28.0f, headerTop, right, headerBottom);
        Draw::ControlBackground(context, settingsRect, 8.0f, palette.fill, palette.accent,
            interaction, 803);
        DrawGlyph(context, Glyph::Settings, WithAlpha(palette.primary, 0.9f),
            settingsRect.left + 6.0f, settingsRect.top + 6.0f, 16.0f);
        Draw::AddButton(regions, 803, settingsRect, L"display:settings", L"显示器控制设置");

        const auto refreshRect = Draw::Rect(right - 60.0f, headerTop, right - 32.0f, headerBottom);
        const bool canRefresh = !state.refreshing;
        Draw::ControlBackground(context, refreshRect, 8.0f, palette.fill, palette.accent,
            interaction, 802, canRefresh);
        DrawGlyph(context, Glyph::Refresh, WithAlpha(palette.primary, canRefresh ? 0.9f : 0.4f),
            refreshRect.left + 6.0f, refreshRect.top + 6.0f, 16.0f);
        Draw::AddButton(regions, 802, refreshRect, L"display:refresh",
            state.refreshing ? L"正在扫描显示器" : L"重新扫描显示器", canRefresh);

        float buttonsLeft = right - 64.0f;
        if (state.showIdentify)
        {
            const auto identify = Draw::Rect(buttonsLeft - 46.0f, headerTop, buttonsLeft, headerBottom);
            Draw::ControlBackground(context, identify, 8.0f, palette.fill, palette.accent,
                interaction, 800);
            Draw::Text(context, graphics, L"识别", environment.fontFamily, 11.0f, 500, palette.primary,
                identify, DWRITE_TEXT_ALIGNMENT_CENTER, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            Draw::AddButton(regions, 800, identify, L"display:identify", L"识别显示器");
            buttonsLeft -= 50.0f;
        }
        if (state.showProfileSwitcher && !state.profiles.empty())
        {
            const auto profiles = Draw::Rect(buttonsLeft - 46.0f, headerTop, buttonsLeft, headerBottom);
            Draw::ControlBackground(context, profiles, 8.0f, palette.fill, palette.accent,
                interaction, 801);
            Draw::Text(context, graphics, L"配置", environment.fontFamily, 11.0f, 500, palette.primary,
                profiles, DWRITE_TEXT_ALIGNMENT_CENTER, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            Draw::AddButton(regions, 801, profiles, L"displayMenu:profiles", L"切换显示器配置");
            buttonsLeft -= 50.0f;
        }
        top = headerBottom + 4.0f;

        if (state.refreshing || !state.status.empty())
        {
            const auto message = state.refreshing ? std::wstring(L"正在扫描显示器…") : state.status;
            Draw::Text(context, graphics, message, environment.fontFamily, 10.5f, 400, palette.secondary,
                Draw::Rect(left, top, right, top + StatusHeight), DWRITE_TEXT_ALIGNMENT_LEADING,
                false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            top += StatusHeight;
        }

        if (state.linkedAvailable)
        {
            Draw::Text(context, graphics, L"联动亮度", environment.fontFamily, 12.0f, 600, palette.primary,
                Draw::Rect(left, top, left + 120.0f, top + LinkedToggleRow),
                DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            DrawSwitch(context, environment, palette, interaction, regions, 810,
                right - 38.0f, top, state.linked, true, L"displayLinkedToggle",
                state.linked ? L"关闭联动亮度" : L"开启联动亮度");
            top += LinkedToggleRow;
            if (state.linked)
            {
                top = DrawSliderRow(context, graphics, environment, palette, regions, interaction,
                    left, top, width, 811, L"所有显示器", PercentText(state.linkedBrightness, true),
                    state.linkedBrightness / 100.0f, L"displayLinkedBrightness", L"所有显示器亮度",
                    state.linkedCount > 0);
                std::wstring summary = L"已联动 " + std::to_wstring(state.linkedCount) + L" 台";
                if (state.excludedCount > 0)
                    summary += L" · 已排除 " + std::to_wstring(state.excludedCount) + L" 台";
                Draw::Text(context, graphics, summary, environment.fontFamily, 10.5f, 400, palette.secondary,
                    Draw::Rect(left, top, right, top + SummaryHeight),
                    DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                top += SummaryHeight;
                const auto expander = Draw::Rect(left, top, right, top + ExpanderHeight);
                Draw::ControlBackground(context, expander, 8.0f, palette.fill, palette.accent,
                    interaction, 812);
                Draw::Text(context, graphics, L"单独显示器", environment.fontFamily, 11.0f, 500, palette.primary,
                    Draw::Rect(expander.left + 10.0f, expander.top, expander.right - 28.0f, expander.bottom),
                    DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                {
                    const float cx = expander.right - 16.0f;
                    const float cy = (expander.top + expander.bottom) / 2.0f;
                    D2D1_MATRIX_3X2_F previous{};
                    context->GetTransform(&previous);
                    context->SetTransform(D2D1::Matrix3x2F::Rotation(individualsExpanded ? 0.0f : -90.0f,
                        D2D1::Point2F(cx, cy)) * previous);
                    DrawGlyph(context, Glyph::Chevron, palette.secondary, cx - 6.0f, cy - 6.0f, 12.0f);
                    context->SetTransform(previous);
                }
                Draw::AddButton(regions, 812, expander, L"displayToggleIndividuals",
                    individualsExpanded ? L"收起单独显示器" : L"展开单独显示器");
                top += ExpanderHeight;
                if (individualsExpanded)
                {
                    int index = 0;
                    for (const auto& monitor : state.monitors)
                    {
                        if (!monitor.supportsBrightness) continue;
                        const std::wstring label = L"显示器 " + std::to_wstring(monitor.number) +
                            (monitor.name.empty() ? L"" : L" · " + monitor.name);
                        Draw::Text(context, graphics, label, environment.fontFamily, 11.0f, 400, palette.primary,
                            Draw::Rect(left + 4.0f, top, right - 44.0f, top + IndividualRow),
                            DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                        DrawSwitch(context, environment, palette, interaction, regions, 820 + index,
                            right - 38.0f, top, !monitor.excludedFromSync, true,
                            L"displayExclude:" + monitor.id,
                            monitor.excludedFromSync ? L"恢复参与联动亮度" : L"排除联动亮度");
                        top += IndividualRow;
                        ++index;
                    }
                }
            }
            top += 8.0f;
        }

        if (state.monitors.empty())
        {
            Draw::Text(context, graphics,
                state.refreshing ? L"正在扫描显示器…" : L"未发现支持 DDC/CI 的显示器",
                environment.fontFamily, 12.5f, 600, palette.primary,
                Draw::Rect(left, top, right, top + 22.0f), DWRITE_TEXT_ALIGNMENT_LEADING,
                false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            Draw::Text(context, graphics, L"连接外接显示器后点击刷新，可在设置中开启最大兼容模式。",
                environment.fontFamily, 10.5f, 400, palette.secondary,
                Draw::Rect(left, top + 24.0f, right, top + 44.0f), DWRITE_TEXT_ALIGNMENT_LEADING,
                false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            top += EmptyStateHeight;
        }
        else
        {
            for (size_t monitorIndex = 0; monitorIndex < state.monitors.size(); ++monitorIndex)
            {
                const auto& monitor = state.monitors[monitorIndex];
                const int baseId = 1000 + static_cast<int>(monitorIndex) * 32;
                // Monitor heading: number badge, name and transport tag.
                const float badgeSize = 18.0f;
                const auto badge = Draw::Rect(left, top + 2.0f, left + badgeSize, top + 2.0f + badgeSize);
                Draw::FillRound(context, badge, badgeSize / 2.0f, WithAlpha(palette.accent, 0.20f));
                const auto numberText = std::to_wstring(monitor.number);
                Draw::Text(context, graphics, numberText, environment.fontFamily, 10.0f, 600, palette.primary,
                    badge, DWRITE_TEXT_ALIGNMENT_CENTER, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                Draw::Text(context, graphics, monitor.name.empty() ? L"显示器" : monitor.name,
                    environment.fontFamily, 12.5f, 600, palette.primary,
                    Draw::Rect(left + 24.0f, top, right - 56.0f, top + MonitorHeaderHeight),
                    DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                if (!monitor.communication.empty())
                    Draw::Text(context, graphics, monitor.communication, environment.fontFamily, 10.0f, 400,
                        palette.secondary,
                        Draw::Rect(right - 54.0f, top, right, top + MonitorHeaderHeight),
                        DWRITE_TEXT_ALIGNMENT_TRAILING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                top += MonitorHeaderHeight;

                if (ShowsBrightnessSlider(state, monitor))
                {
                    top = DrawSliderRow(context, graphics, environment, palette, regions, interaction,
                        left, top, width, baseId + 1, L"亮度", PercentText(monitor.brightness, monitor.hasBrightness),
                        monitor.brightness / 100.0f, L"displayBrightness:" + monitor.id,
                        monitor.name + L" 亮度", monitor.showBrightness);
                }
                if (monitor.showContrast)
                {
                    top = DrawSliderRow(context, graphics, environment, palette, regions, interaction,
                        left, top, width, baseId + 2, L"对比度", PercentText(monitor.contrast, monitor.hasContrast),
                        monitor.contrast / 100.0f, L"displayContrast:" + monitor.id,
                        monitor.name + L" 对比度", true);
                }
                if (monitor.showVolume)
                {
                    top = DrawSliderRow(context, graphics, environment, palette, regions, interaction,
                        left, top, width, baseId + 3, L"音量", PercentText(monitor.volume, monitor.hasVolume),
                        monitor.volume / 100.0f, L"displayVolume:" + monitor.id,
                        monitor.name + L" 音量", true);
                }

                struct ChipDefinition
                {
                    std::wstring label;
                    std::wstring value;
                    std::wstring field;
                    bool enabled{ true };
                };
                std::vector<ChipDefinition> chips;
                if (monitor.showInputSource)
                    chips.push_back({ L"输入源", monitor.inputSourceLabel.empty() ? L"—" : monitor.inputSourceLabel,
                        L"inputSource", !monitor.inputSources.empty() });
                if (monitor.showColorTemperature)
                    chips.push_back({ L"色温", monitor.colorTemperatureLabel.empty() ? L"—" : monitor.colorTemperatureLabel,
                        L"colorTemperature", !monitor.colorTemperatures.empty() });
                if (monitor.showPowerState)
                    chips.push_back({ L"电源", monitor.powerStateLabel.empty() ? L"—" : monitor.powerStateLabel,
                        L"powerState", !monitor.powerStates.empty() });
                if (monitor.showRotation)
                    chips.push_back({ L"旋转", OrientationLabel(monitor.orientation), L"orientation", true });
                if (monitor.showRefreshRate)
                    chips.push_back({ L"刷新率",
                        monitor.refreshRate > 0 ? std::to_wstring(monitor.refreshRate) + L" Hz" : L"—",
                        L"refreshRate", monitor.refreshRates.size() > 1 });
                const float chipWidth = (width - ChipGap) / 2.0f;
                for (size_t chipIndex = 0; chipIndex < chips.size(); ++chipIndex)
                {
                    const int row = static_cast<int>(chipIndex) / 2;
                    const int column = static_cast<int>(chipIndex) % 2;
                    const float chipLeft = left + column * (chipWidth + ChipGap);
                    const float chipTop = top + row * (ChipHeight + ChipGap);
                    const auto& chip = chips[chipIndex];
                    DrawChip(context, graphics, environment, palette, regions, interaction,
                        chipLeft, chipTop, chipWidth, baseId + 4 + static_cast<int>(chipIndex),
                        chip.label, chip.value, L"displayMenu:" + monitor.id + L":" + chip.field,
                        monitor.name + L" " + chip.label, chip.enabled);
                }
                const int chipRows = (static_cast<int>(chips.size()) + 1) / 2;
                if (chipRows > 0) top += chipRows * ChipHeight + (chipRows - 1) * ChipGap;
                if (monitorIndex + 1 < state.monitors.size()) top += MonitorGap;
            }
        }
    }
}
