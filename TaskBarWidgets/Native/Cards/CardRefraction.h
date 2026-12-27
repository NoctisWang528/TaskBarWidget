#pragma once
#include "CardGraphics.h"

#include <algorithm>

namespace Cards
{
    struct GlassControl;

    // Equal, resting cells share a padded optical input and one compact
    // output. Origins stay in physical pixels, including fractional DPI phase.
    struct CellLensGrid
    {
        int width{}, height{};
        float radius{}, scale{};
        bool dark{};
        std::vector<D2D1_POINT_2F> origins;

        int Columns() const { return static_cast<int>((origins.size() + 6) / 7); }
        int Rows() const { return (std::min)(7, static_cast<int>(origins.size())); }
        D2D1_POINT_2F Tile(int index, int padding = 1) const
        {
            return D2D1::Point2F(static_cast<float>(index / 7 * (width + 2 * padding) + padding),
                static_cast<float>(index % 7 * (height + 2 * padding) + padding));
        }
    };

    // Private Direct2D rendering. Composition receives only a completed surface,
    // never a displacement effect or a transformed backdrop brush.
    class RefractionSurface
    {
    public:
        // Maximum displacement across the seven spectral samples, in source pixels.
        static float Spread(float amount, float dispersion);
        bool Render(Graphics& graphics,
            const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
            ID2D1Image* source, const D2D1_MATRIX_3X2_F& sourceToLocal,
            int width, int height, float radius, float lensHeight, float lensAmount,
            float blur, float scale, bool dark, const GlassControl* control = nullptr,
            float depthEffect = 0.f, float chromaticAberration = 0.f);
        bool RenderCells(Graphics& graphics,
            const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
            ID2D1Bitmap1* source, const CellLensGrid& grid);
        winrt::Windows::UI::Composition::CompositionBrush Brush(
            const winrt::Windows::UI::Composition::Compositor& compositor);
        SurfaceHandle Handle() const { return surface.Handle(); }
        ID2D1Bitmap1* Scene() const { return scene.Get(); }
        bool LiveActive() const { return scene != nullptr; }
        void Release();
        void DiscardSource(); // Keep completed surfaces while capture is retried.
        HRESULT LastResult() const { return result; }
        const wchar_t* LastStage() const { return stage; }

    private:
        void EnsureEffects(ID2D1DeviceContext* context);
        void Upload(const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
            int width, int height);
        DrawingSurface surface;
        SurfaceHandle bound{nullptr};
        winrt::Windows::UI::Composition::CompositionSurfaceBrush brush{nullptr};
        Microsoft::WRL::ComPtr<ID2D1Bitmap1> scene, input;
        Microsoft::WRL::ComPtr<ID2D1Effect> border, transform, colorMatrix, gaussian, lens;
        HRESULT result{S_OK};
        const wchar_t* stage{L"inactive"};
    };
}
