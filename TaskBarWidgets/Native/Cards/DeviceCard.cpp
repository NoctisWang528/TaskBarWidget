#include "CardPch.h"
#include "CardDraw.h"

namespace Cards::Paint
{
    namespace
    {
        constexpr float SectionGap{ 8.0f };
        constexpr float LabelHeight{ 16.0f };
        constexpr float SelectorHeight{ 32.0f };
        constexpr float SliderRowHeight{ 32.0f };

        const AudioEndpoint* Default(const std::vector<AudioEndpoint>& endpoints)
        {
            for (const auto& endpoint : endpoints)
                if (endpoint.isDefault) return &endpoint;
            return endpoints.empty() ? nullptr : &endpoints.front();
        }

        std::wstring VolumeText(const AudioEndpoint* endpoint)
        {
            if (!endpoint || !endpoint->canControl) return L"\u2014";
            return FormatPercent(static_cast<int>(std::lround(endpoint->volume * 100.0)));
        }

        // A footer row appears only when the audio service reports a message or
        // when the current device exposes no volume control. Both the painter and
        // the height measurement derive from this so they can never diverge.
        bool HasFooter(const AudioState& audio)
        {
            if (!audio.message.empty()) return true;
            const auto* output = Default(audio.outputs);
            const auto* input = Default(audio.inputs);
            return (output && !output->canControl) || (input && !input->canControl);
        }

        float Section(float top, const std::wstring& title, const std::vector<AudioEndpoint>& endpoints,
            const std::wstring& flow, int baseId, ID2D1DeviceContext* context,
            const CardEnvironment& environment, Layout::Table& regions, float left, float width,
            const Draw::Palette& palette, bool busy, const Interaction& interaction, bool last = false)
        {
            Graphics& graphics = *environment.graphics;
            Draw::Text(context, graphics, title, environment.fontFamily, 11.0f, 600, palette.secondary,
                Draw::Rect(left, top, left + width, top + LabelHeight), DWRITE_TEXT_ALIGNMENT_LEADING,
                false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            top += LabelHeight + 3.0f;

            const auto* current = Default(endpoints);
            const D2D1_RECT_F selector = Draw::Rect(left, top, left + width, top + SelectorHeight);
            Draw::ControlBackground(context, selector, 9.0f, palette.fill,
                palette.accent, interaction, baseId, !endpoints.empty() && !busy);
            const std::wstring name = current ? current->name : L"没有可用设备";
            Draw::Text(context, graphics, name, environment.fontFamily, 13.0f, 400, palette.primary,
                Draw::Rect(selector.left + 10.0f, selector.top, selector.right - 32.0f,
                    selector.bottom), DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false,
                DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            DrawGlyph(context, Glyph::Chevron, palette.secondary, selector.right - 24.0f,
                selector.top + 9.0f, 12.0f);
            Draw::AddButton(regions, baseId, selector, L"showDevices:" + flow, title + L"选择设备",
                !endpoints.empty() && !busy);
            top += SelectorHeight + 4.0f;

            const float muteSize = SliderRowHeight;
            const float muteWidth = 46.f;
            const D2D1_RECT_F mute = Draw::Rect(left, top, left + muteWidth, top + muteSize);
            const bool muted = current && current->isMuted;
            const bool controllable = current && current->canControl;
            const bool input = flow == L"input";
            const auto glyph = input ? (muted ? Glyph::MicrophoneMuted : Glyph::Microphone)
                : (muted ? Glyph::SpeakerMuted : Glyph::Speaker);
            if (interaction.glass && interaction.compositedGlass)
            {
                if (interaction.glassControls)
                {
                    GlassControl control;
                    control.id = baseId + 1; control.kind = GlassControl::Kind::Toggle;
                    const float x = left + (muted ? 13.f : 33.f);
                    control.bounds = Draw::Rect(x - 13, top + 3, x + 13, top + 29);
                    control.radius = 13; control.track = Draw::Rect(left, top + 4, left + 46, top + 28);
                    control.trackColor = palette.track; control.fillColor = palette.accent; control.ratio = muted ? 0.f : 1.f;
                    control.enabled = controllable && !busy;
                    control.hover = control.enabled ? interaction.Hover(baseId + 1) : 0.0f;
                    control.pressed = control.enabled && interaction.pressed == baseId + 1;
                    control.focused = control.enabled && interaction.focused == baseId + 1; control.ink = palette.accent;
                    control.glyph = static_cast<int>(glyph);
                    interaction.glassControls->push_back(control);
                }
            }
            else
            {
                Draw::ControlBackground(context, mute, muteSize / 2.0f,
                    muted ? WithAlpha(palette.primary, 0.18f) : palette.fill, palette.accent,
                    interaction, baseId + 1, controllable && !busy);
                const float opacity = !controllable ? 0.4f : (muted || environment.highContrast ? 1.0f : 0.9f);
                DrawGlyph(context, glyph, WithAlpha(palette.primary, opacity),
                    mute.left + (muteWidth - 16) / 2, mute.top + 8, 16);
            }
            Draw::AddButton(regions, baseId + 1, mute, L"toggleMute:" + flow,
                title + (muted ? L"取消静音" : L"静音"), controllable && !busy);

            const float sliderLeft = left + muteWidth + 16.0f;
            // A full three-digit volume must fit beside the enlarged glass thumb.
            const float sliderRight = left + width - (interaction.glass ? 40.0f : 34.0f);
            const float railTop = top + muteSize / 2.0f - 1.5f;
            const float ratio = controllable ? static_cast<float>(current->volume) : 0.0f;
            const float feedback = !controllable || busy ? 0.0f
                : interaction.pressed == baseId + 2 ? 0.18f : 0.10f * interaction.Hover(baseId + 2);
            // Muting preserves the saved level. Keep it visible without the active accent.
            const bool neutral = muted && !environment.highContrast;
            const auto fill = neutral ? Mix(palette.secondary, palette.accent, feedback)
                : Mix(palette.accent, palette.primary, feedback);
            Draw::Progress(context, Draw::Rect(sliderLeft, railTop, sliderRight, railTop + 3.0f), ratio,
                Mix(palette.track, palette.accent, feedback), fill,
                true, controllable && !busy && interaction.focused == baseId + 2, palette.accent,
                controllable && !busy ? &interaction : nullptr, baseId + 2);
            Draw::AddSlider(regions, baseId + 2,
                Draw::Rect(sliderLeft, railTop - 9.0f, sliderRight, railTop + 12.0f),
                L"setVolume:" + flow, title + L"音量", controllable && !busy);
            // Reserve the focused or pressed thumb at 100% without moving the rail or its hit bounds.
            const float valueLeft = sliderRight + (interaction.glass ? 13.0f : 8.0f);
            const auto value = Draw::FittedValueLayout(graphics, VolumeText(current), environment.fontFamily,
                12.0f, 600, left + width - valueLeft, SliderRowHeight, DWRITE_TEXT_ALIGNMENT_TRAILING);
            const auto brush = graphics.Brush(context, controllable ? palette.primary : palette.secondary);
            if (value && brush)
                context->DrawTextLayout(D2D1::Point2F(valueLeft, top), value.Get(), brush.Get(),
                    D2D1_DRAW_TEXT_OPTIONS_CLIP);
            top += muteSize + (last ? 0.0f : SectionGap);
            return top;
        }
    }

    float DeviceHeight(const Snapshot& snapshot, const CardEnvironment&, float)
    {
        const float section = LabelHeight + 3.0f + SelectorHeight + 4.0f + SliderRowHeight;
        float height = Layout::Padding * 2.0f + section * 2.0f + SectionGap;
        if (HasFooter(snapshot.audio)) height += 22.0f;
        return height;
    }

    void Device(ID2D1DeviceContext* context, const Snapshot& snapshot, const CardEnvironment& environment,
        Layout::Table& regions, float widthDip, float heightDip, const Interaction& interaction)
    {
        UNREFERENCED_PARAMETER(heightDip);
        if (!context || !environment.graphics) return;
        Graphics& graphics = *environment.graphics;
        const Draw::Palette palette = Draw::Colors(environment);
        const float left = Layout::Padding;
        const float width = widthDip - Layout::Padding * 2.0f;
        // A status/error message is persistent data, not an in-flight command flag.
        // Disabling selectors here would prevent recovery by switching devices.
        const bool busy = false;

        float top = Layout::Padding;
        top = Section(top, L"输出设备", snapshot.audio.outputs, L"output", 200, context, environment,
            regions, left, width, palette, busy, interaction);
        top = Section(top, L"输入设备", snapshot.audio.inputs, L"input", 210, context, environment,
            regions, left, width, palette, busy, interaction, true);

        if (!snapshot.audio.message.empty())
        {
            Draw::Text(context, graphics, snapshot.audio.message, environment.fontFamily, 11.0f, 400,
                palette.secondary, Draw::Rect(left, top, left + width, top + 22.0f),
                DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        }
        else if (HasFooter(snapshot.audio))
        {
            Draw::Text(context, graphics, L"设备音量暂不可用，仍可选择其他设备。",
                environment.fontFamily, 11.0f, 400, palette.secondary,
                Draw::Rect(left, top, left + width, top + 22.0f),
                DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        }
    }
}
