#pragma once

#include "CardGraphics.h"
#include "CardRefraction.h"

#include <memory>

namespace Cards
{
    struct BackdropFrame;
    // Owned by the card thread. Count optical passes, including paints.
    // A shared calendar atlas counts once, plus any interactive lenses.
    struct GlassRenderStatistics
    {
        uint64_t cardUs{}, cardCount{}, controlUs{}, controlCount{}, lastControlRefresh{};
        uint64_t tileViewChanges{}; // Surface/offset binding changes, independent of optical refreshes.
    };
    GlassRenderStatistics& GlassRenderStats();
    // Private captured-pixel refraction, with supported backdrop blur as fallback.
    class LiquidGlassBrush
    {
    public:
        bool Update(const winrt::Windows::UI::Composition::Compositor& compositor,
            float width, float height, float scale, const MaterialSettings& material, bool dark);
        void Release();
        bool RenderBackdrop(Graphics& graphics,
            const winrt::Windows::UI::Composition::Compositor& compositor,
            const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
            const BackdropFrame& frame, RECT bounds);
        void ClearBackdrop();
        void FreezeBackdrop() { refraction.DiscardSource(); frameSerial = 0; }
        ID2D1Bitmap1* Scene() const { return redrawPending ? nullptr : refraction.Scene(); }
        uint64_t SceneRevision() const { return sceneRevision; }
        bool LiveActive() const { return liveActive; }
        uint64_t RenderedFrames() const { return renderedFrames; }
        winrt::Windows::UI::Composition::ContainerVisual Visual() const { return visual; }
        winrt::Windows::UI::Composition::CompositionBrush Brush() const { return backdrop; }
        HRESULT LastResult() const { return result; }
        const std::wstring& Diagnostic() const { return diagnostic; }
        static bool EffectsEnabled();
        static int SamplingMargin(float scale);

    private:
        void MakeEffect(const winrt::Windows::UI::Composition::Compositor& compositor);

        RefractionSurface refraction;
        winrt::Windows::UI::Composition::SpriteVisual base{nullptr};
        RECT frameBounds{};
        uint64_t frameSerial{}, sceneRevision{};
        GlassOptics optics;
        winrt::Windows::UI::Composition::ShapeVisual fallback{nullptr};
        winrt::Windows::UI::Composition::CompositionRoundedRectangleGeometry outline{nullptr};
        winrt::Windows::UI::Composition::CompositionSpriteShape highlight{nullptr};
        winrt::Windows::UI::Composition::ContainerVisual visual{ nullptr };
        winrt::Windows::UI::Composition::CompositionColorBrush tint{ nullptr };
        winrt::Windows::UI::Composition::CompositionEffectBrush backdrop{ nullptr };
        float cachedScale{};
        bool cachedDark{};
        bool liveActive{}, redrawPending{};
        uint64_t renderedFrames{};
        HRESULT result{ S_OK };
        std::wstring diagnostic;
    };

    // Labels stay crisp above the app-owned, refracted control surfaces.
    struct GlassControl
    {
        enum class Kind { Button, Thumb, Segment, Toggle, Cell };
        int id{};
        Kind kind{ Kind::Button };
        D2D1_RECT_F bounds{};
        float radius{}, hover{};
        bool pressed{}, focused{}, on{};
        bool enabled{true};
        D2D1_RECT_F track{};
        float ratio{};
        Color trackColor{}, fillColor{}, ink{};
        int glyph{ -1 };
    };

    class GlassControls
    {
    public:
        GlassControls();
        ~GlassControls();
        void Update(Graphics& graphics, const winrt::Windows::UI::Composition::Compositor& compositor,
            const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
            const std::vector<GlassControl>& controls, float scale, bool dark, bool reducedMotion,
            const MaterialSettings& material = {});
        void Release();
        bool RenderBackdrop(Graphics& graphics, const winrt::Windows::UI::Composition::Compositor& compositor,
            const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
            ID2D1Bitmap1* source, uint64_t revision);
        void ClearBackdrop();
        winrt::Windows::UI::Composition::ContainerVisual Visual() const;
    private:
        struct Impl;
        std::unique_ptr<Impl> impl;
    };
}
