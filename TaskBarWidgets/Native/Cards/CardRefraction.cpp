// Original rounded-rectangle lens and dispersion implementation
// adapted from AndroidLiquidGlass, Copyright 2025 Kyant (Apache-2.0).
// See licenses/Apache-2.0.txt.
#include "CardPch.h"
#include "CardRefraction.h"
#include "CardMaterial.h"

#include <d2d1effectauthor.h>
#include <d2d1effecthelpers.h>
#include <d2d1effects_2.h>
#include <d3dcompiler.h>

#include <cstring>
#include <limits>

namespace Cards
{
    namespace
    {
        using Microsoft::WRL::ComPtr;

        // {8D47D8B6-6F09-4C7A-A16E-2E47A0E3F101}
        constexpr CLSID ClsidLiquidLensEffect = {
            0x8d47d8b6, 0x6f09, 0x4c7a, { 0xa1, 0x6e, 0x2e, 0x47, 0xa0, 0xe3, 0xf1, 0x01 }
        };
        // {8D47D8B6-6F09-4C7A-A16E-2E47A0E3F102}
        constexpr GUID GuidLiquidLensShader = {
            0x8d47d8b6, 0x6f09, 0x4c7a, { 0xa1, 0x6e, 0x2e, 0x47, 0xa0, 0xe3, 0xf1, 0x02 }
        };

        struct alignas(16) LensParams
        {
            float width{}, height{}, scale{}, strength{};
            float cornerRadius{}, refractionHeight{}, refractionAmount{}, dispersion{};
            float blur{}, tilePadding{};
            int columns{}, rows{};
            float opacity{};
            int backdropTheme{}; // -1 dark, +1 light, 0 already adjusted by the parent

            bool operator==(const LensParams&) const = default;
        };
        static_assert(sizeof(LensParams) == 64);

        float TravelDip(float strength) { return 6.f + 30.f * strength; }
        float Fringe(float strength) { return .028f + .072f * strength; }

        float SampleSpread(float travel, float dispersion)
        {
            return travel * (1.f + 1.26f * dispersion);
        }

        LensParams Lens(float width, float height, float radius, float scale,
            GlassOptics optics, int theme, float interaction = 0.f)
        {
            LensParams p{};
            p.width = width; p.height = height; p.scale = scale;
            const float limit = .5f * std::min(width, height);
            p.cornerRadius = std::clamp(radius, 0.f, limit);
            p.backdropTheme = theme;
            p.strength = optics.strength;
            p.opacity = optics.opacity;
            p.blur = theme ? optics.blur : 0.f;
            // A cell or slider may be only a few DIPs tall. Bound both the
            // band and travel by its minor axis, even for a pressed thumb.
            const float band = (7.f + 12.f * p.strength) * scale;
            const float travel = TravelDip(p.strength) * scale;
            const float ratio = theme ? .78f : (.32f + .16f * p.strength + .12f * interaction) * p.opacity;
            p.refractionHeight = std::min(band, limit * (theme ? .72f : .48f));
            p.refractionAmount = std::min(travel, limit * ratio);
            p.dispersion = Fringe(p.strength);
            return p;
        }

        constexpr wchar_t kLensEffectXml[] = LR"(<?xml version='1.0'?>
<Effect>
    <Property name='DisplayName' type='string' value='LiquidLens'/>
    <Property name='Author' type='string' value='TaskBarWidgets'/>
    <Property name='Category' type='string' value='Stylize'/>
    <Property name='Description' type='string' value='Rounded rectangle lens refraction and spectral dispersion'/>
    <Inputs>
        <Input name='Source'/>
        <Input name='Detail'/>
    </Inputs>
    <Property name='Params' type='blob'>
        <Property name='DisplayName' type='string' value='Params'/>
    </Property>
</Effect>)";

        constexpr char kLensShaderSource[] = R"(
Texture2D<float4> InputTexture0 : register(t0);
SamplerState InputSampler0 : register(s0);
Texture2D<float4> InputTexture1 : register(t1);
SamplerState InputSampler1 : register(s1);

cbuffer constants : register(b0)
{
    float2 size;
    float scale;
    float strength;
    float cornerRadius;
    float refractionHeight;
    float refractionAmount;
    float dispersion;
    float blur;
    float tilePadding;
    int2 tileCount;
    float opacity;
    int backdropTheme;
};

float4 sampleGlass(float4 soft, float4 raw, float2 travel, float clarity)
{
    float4 color = InputTexture0.SampleLevel(InputSampler0, soft.xy - soft.zw * travel, 0);
    [branch] if (clarity > 0)
    {
        float4 detail = InputTexture1.SampleLevel(InputSampler1, raw.xy - raw.zw * travel, 0);
        color = lerp(color, detail, clarity);
    }
    return color;
}

float4 main(
    float4 pos : SV_POSITION,
    float4 scenePos : SCENE_POSITION,
    float4 uv0 : TEXCOORD0,
    float4 uv1 : TEXCOORD1) : SV_TARGET
{
    float2 local = scenePos.xy;
    [branch] if (tilePadding > 0)
    {
        // Each packed output has a one-pixel gutter. The source tiles also
        // include Gaussian support. Preserve fractional tile origins at all DPI.
        float2 tile = floor(local / (size + 2));
        float2 origin = tile * (size + 2) + 1;
        local -= origin;
        if (any(local < 0) || any(local >= size)) return 0;
        float2 delta = tile * (size + 2 * tilePadding) + tilePadding - origin;
        uv0.xy += uv0.zw * delta;
        uv1.xy += uv1.zw * delta;
    }

    float2 halfSize = size * .5;
    float2 p = local - halfSize;
    float2 side = halfSize - abs(p);
    float2 q = cornerRadius - side;
    float inset = max(0, cornerRadius - length(max(q, 0)) - min(max(q.x, q.y), 0));
    float edge = saturate(1 - inset / refractionHeight);
    float reflection = 0;
    float4 color;
    [branch] if (edge > 0)
    {
        // Blend both face normals before normalization. Picking the nearest
        // face here introduces a diagonal seam through the curved meniscus.
        float reach = min(min(halfSize.x, halfSize.y), max(cornerRadius * 1.4, refractionHeight));
        float2 slope = max(0, reach - side);
        slope = sign(p) * slope * slope;
        float2 normal = slope * rsqrt(max(dot(slope, slope), .0001));
        float2 shift = normal * (refractionAmount * edge * edge * (.46 + .54 * edge));
        float clarity = blur > 0 ? (.46 - .24 * blur) * edge * edge : 0;
        color = sampleGlass(uv0, uv1, shift, clarity);
        [branch] if (edge > .25)
        {
            float corner = 2 * abs(normal.x * normal.y);
            float2 fringe = shift * (dispersion * (1 + .26 * corner));
            float red = sampleGlass(uv0, uv1, shift + fringe, clarity).r;
            float blue = sampleGlass(uv0, uv1, shift - fringe, clarity).b;
            float weight = smoothstep(.25, .92, edge) * (.48 + .28 * strength) * (1 - .72 * blur);
            color.rb = min(color.a, lerp(color.rb, float2(red, blue), weight));
        }
        float front = dot(normal, float2(-.60, -.80));
        float glint = pow(saturate(front), 4) + .70 * pow(saturate(-front), 5);
        float depth = inset / scale;
        float lip = 1 - smoothstep(.25, 1.03, abs(depth - .62));
        float illumination = saturate(.55 - dot(p / size, float2(.42, .76)));
        // Suppress straight runs, preserving two opposing glints around the bends.
        glint *= .42 + 1.16 * abs(normal.x * normal.y);
        reflection = .035 * illumination * edge + .046 * edge * edge * glint
                   + lip * (.048 + .54 * glint) + exp2(-depth * .88) * .060 * smoothstep(0,.35,edge);
        reflection *= .86 * (.64 + .36 * strength);
        if (backdropTheme == 0) reflection *= opacity;
    }
    else color = InputTexture0.SampleLevel(InputSampler0, uv0.xy, 0);

    [branch] if (backdropTheme != 0)
    {
        // Work in premultiplied coordinates. The same continuous exposure
        // curve applies all the way to the lip, once per captured scene.
        const float3 luma = float3(.2126, .7152, .0722);
        color.rgb = clamp(lerp(dot(color.rgb, luma).xxx, color.rgb, 1.055), 0, color.a);
        bool dark = backdropTheme < 0;
        float3 delta = dark ? color.rgb : color.a - color.rgb;
        float level = sqrt(dot(delta * delta, luma));
        float excess = max(0, level - (dark ? .20 : .17) * color.a);
        float shoulder = (dark ? .225 : .205) * color.a;
        float amount = excess * excess / max(1e-6, level * (shoulder + excess));
        color.rgb += (dark ? -amount : amount) * delta;
    }
    color.rgb = lerp(color.rgb, color.aaa, saturate(reflection));
    // Mix against the unwarped input once, so a nested lens sees exactly
    // the same background as its surroundings at fractional opacity.
    [branch] if (backdropTheme != 0 && opacity < 1)
        color = lerp(InputTexture1.SampleLevel(InputSampler1, uv1.xy, 0), color, opacity);
    return color;
}
)";

        const std::vector<BYTE>& CompiledLensShader(HRESULT& compileResult)
        {
            static std::vector<BYTE> bytecode;
            static HRESULT cachedResult = E_FAIL;
            static std::once_flag once;
            std::call_once(once, []()
            {
                HMODULE compiler = LoadLibraryExW(L"d3dcompiler_47.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
                if (!compiler) compiler = LoadLibraryW(L"d3dcompiler_47.dll");
                if (!compiler)
                {
                    cachedResult = HRESULT_FROM_WIN32(GetLastError());
                    if (SUCCEEDED(cachedResult)) cachedResult = E_FAIL;
                    return;
                }
                auto compile = reinterpret_cast<pD3DCompile>(GetProcAddress(compiler, "D3DCompile"));
                if (!compile)
                {
                    cachedResult = HRESULT_FROM_WIN32(GetLastError());
                    if (SUCCEEDED(cachedResult)) cachedResult = E_FAIL;
                    FreeLibrary(compiler);
                    return;
                }
                ComPtr<ID3DBlob> code, errors;
                cachedResult = compile(
                    kLensShaderSource, std::strlen(kLensShaderSource),
                    "LiquidLens.hlsl", nullptr, nullptr,
                    "main", "ps_4_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0,
                    &code, &errors);
                if (FAILED(cachedResult))
                {
                    if (errors && errors->GetBufferPointer())
                        OutputDebugStringA(static_cast<const char*>(errors->GetBufferPointer()));
                    // Blob implementations belong to the compiler DLL. Release
                    // their COM vtables while that module is still loaded.
                    code.Reset();
                    errors.Reset();
                    FreeLibrary(compiler);
                    return;
                }
                const auto* bytes = static_cast<const BYTE*>(code->GetBufferPointer());
                bytecode.assign(bytes, bytes + code->GetBufferSize());
                code.Reset();
                errors.Reset();
                FreeLibrary(compiler);
            });
            compileResult = cachedResult;
            return bytecode;
        }

        D2D1_RECT_L ExpandRectSafe(const D2D1_RECT_L& rect, LONG pad)
        {
            constexpr LONGLONG kMin = (std::numeric_limits<LONG>::min)() / 2;
            constexpr LONGLONG kMax = (std::numeric_limits<LONG>::max)() / 2;
            const auto clampAdd = [kMin, kMax](LONG value, LONGLONG delta) -> LONG
            {
                return static_cast<LONG>(std::clamp(static_cast<LONGLONG>(value) + delta, kMin, kMax));
            };
            return {
                clampAdd(rect.left, -static_cast<LONGLONG>(pad)),
                clampAdd(rect.top, -static_cast<LONGLONG>(pad)),
                clampAdd(rect.right, static_cast<LONGLONG>(pad)),
                clampAdd(rect.bottom, static_cast<LONGLONG>(pad))
            };
        }

        class LensEffect final : public ID2D1EffectImpl, public ID2D1DrawTransform
        {
        public:
            static HRESULT CALLBACK CreateEffect(_Outptr_ IUnknown** effectImpl)
            {
                if (!effectImpl) return E_INVALIDARG;
                auto* instance = new (std::nothrow) LensEffect();
                if (!instance)
                {
                    *effectImpl = nullptr;
                    return E_OUTOFMEMORY;
                }
                *effectImpl = static_cast<ID2D1EffectImpl*>(instance);
                return S_OK;
            }

            IFACEMETHODIMP QueryInterface(REFIID riid, _COM_Outptr_ void** output) override
            {
                if (!output) return E_INVALIDARG;
                *output = nullptr;
                if (riid == __uuidof(ID2D1EffectImpl)) *output = static_cast<ID2D1EffectImpl*>(this);
                else if (riid == __uuidof(ID2D1DrawTransform)) *output = static_cast<ID2D1DrawTransform*>(this);
                else if (riid == __uuidof(ID2D1Transform)) *output = static_cast<ID2D1Transform*>(this);
                else if (riid == __uuidof(ID2D1TransformNode)) *output = static_cast<ID2D1TransformNode*>(this);
                else if (riid == __uuidof(IUnknown)) *output = static_cast<ID2D1EffectImpl*>(this);
                else return E_NOINTERFACE;
                AddRef();
                return S_OK;
            }

            IFACEMETHODIMP_(ULONG) AddRef() override
            {
                return refCount.fetch_add(1, std::memory_order_relaxed) + 1;
            }

            IFACEMETHODIMP_(ULONG) Release() override
            {
                const ULONG count = refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
                if (count == 0) delete this;
                return count;
            }

            IFACEMETHODIMP Initialize(
                _In_ ID2D1EffectContext* effectContext,
                _In_ ID2D1TransformGraph* transformGraph) override
            {
                if (!effectContext || !transformGraph) return E_INVALIDARG;
                HRESULT compileHr = S_OK;
                const auto& bytecode = CompiledLensShader(compileHr);
                if (FAILED(compileHr) || bytecode.empty()) return FAILED(compileHr) ? compileHr : E_FAIL;
                if (!effectContext->IsShaderLoaded(GuidLiquidLensShader))
                {
                    const HRESULT hr = effectContext->LoadPixelShader(
                        GuidLiquidLensShader, bytecode.data(), static_cast<UINT32>(bytecode.size()));
                    if (FAILED(hr)) return hr;
                }
                return transformGraph->SetSingleTransformNode(static_cast<ID2D1DrawTransform*>(this));
            }

            IFACEMETHODIMP PrepareForRender(D2D1_CHANGE_TYPE changeType) override
            {
                UNREFERENCED_PARAMETER(changeType);
                return UpdateConstants();
            }

            IFACEMETHODIMP SetGraph(_In_ ID2D1TransformGraph* transformGraph) override
            {
                UNREFERENCED_PARAMETER(transformGraph);
                return E_NOTIMPL;
            }

            IFACEMETHODIMP_(UINT32) GetInputCount() const override { return 2; }

            IFACEMETHODIMP SetDrawInfo(_In_ ID2D1DrawInfo* info) override
            {
                if (!info) return E_INVALIDARG;
                drawInfo = info;
                const D2D1_INPUT_DESCRIPTION inputDesc{ D2D1_FILTER_MIN_MAG_MIP_LINEAR, 0 };
                HRESULT hr = drawInfo->SetInputDescription(0, inputDesc);
                if (FAILED(hr)) return hr;
                hr = drawInfo->SetInputDescription(1, inputDesc);
                if (FAILED(hr)) return hr;
                hr = drawInfo->SetPixelShader(GuidLiquidLensShader, D2D1_PIXEL_OPTIONS_NONE);
                if (FAILED(hr)) return hr;
                drawInfo->SetInstructionCountHint(96);
                return UpdateConstants();
            }

            IFACEMETHODIMP MapOutputRectToInputRects(
                _In_ const D2D1_RECT_L* outputRect,
                _Out_writes_(inputRectsCount) D2D1_RECT_L* inputRects,
                UINT32 inputRectsCount) const override
            {
                if (inputRectsCount != 2 || !outputRect || !inputRects) return E_INVALIDARG;
                // A tiled draw reads a larger input than its output. Always request
                // the complete finite input, including per-cell Gaussian margins.
                inputRects[1] = inputRects[0] = params.tilePadding > 0 ? GridRect(static_cast<LONG>(params.tilePadding)) :
                    ExpandRectSafe(*outputRect, SampleMargin());
                return S_OK;
            }

            IFACEMETHODIMP MapInputRectsToOutputRect(
                _In_reads_(inputRectCount) const D2D1_RECT_L* inputRects,
                _In_reads_(inputRectCount) const D2D1_RECT_L* inputOpaqueSubRects,
                UINT32 inputRectCount,
                _Out_ D2D1_RECT_L* outputRect,
                _Out_ D2D1_RECT_L* outputOpaqueSubRect) override
            {
                UNREFERENCED_PARAMETER(inputOpaqueSubRects);
                if (inputRectCount != 2 || !inputRects || !outputRect || !outputOpaqueSubRect) return E_INVALIDARG;
                *outputRect = params.tilePadding > 0 ? GridRect(1) : inputRects[0];
                *outputOpaqueSubRect = {};
                return S_OK;
            }

            IFACEMETHODIMP MapInvalidRect(
                UINT32 inputIndex,
                D2D1_RECT_L invalidInputRect,
                _Out_ D2D1_RECT_L* invalidOutputRect) const override
            {
                if (inputIndex >= 2 || !invalidOutputRect) return E_INVALIDARG;
                *invalidOutputRect = params.tilePadding > 0 ? GridRect(1) :
                    ExpandRectSafe(invalidInputRect, SampleMargin());
                return S_OK;
            }

            HRESULT SetParams(const BYTE* data, UINT32 dataSize)
            {
                if (!data || dataSize != sizeof(LensParams)) return E_INVALIDARG;
                std::memcpy(&params, data, sizeof(params));
                return S_OK;
            }

            HRESULT GetParams(BYTE* data, UINT32 dataSize, UINT32* actualSize) const
            {
                if (actualSize) *actualSize = sizeof(params);
                if (!data) return S_OK;
                if (dataSize < sizeof(params)) return E_NOT_SUFFICIENT_BUFFER;
                std::memcpy(data, &params, sizeof(params));
                return S_OK;
            }

        private:
            LensEffect() = default;
            ~LensEffect() = default;

            D2D1_RECT_L GridRect(LONG padding) const
            {
                return {0, 0, (static_cast<LONG>(params.width) + 2 * padding) * params.columns,
                    (static_cast<LONG>(params.height) + 2 * padding) * params.rows};
            }

            LONG SampleMargin() const
            {
                const float spread = SampleSpread(params.refractionAmount, params.dispersion);
                return static_cast<LONG>(std::ceil(std::max(spread, std::abs(params.refractionHeight)) + 4.f));
            }

            HRESULT UpdateConstants()
            {
                if (!drawInfo) return S_OK;
                return drawInfo->SetPixelShaderConstantBuffer(
                    reinterpret_cast<const BYTE*>(&params), static_cast<UINT32>(sizeof(params)));
            }

            std::atomic<ULONG> refCount{ 1 };
            ComPtr<ID2D1DrawInfo> drawInfo;
            LensParams params{};
        };

        void CreateLensEffect(ID2D1DeviceContext* context, ComPtr<ID2D1Effect>& effect,
            const wchar_t*& stage)
        {
            static std::mutex registrationMutex;
            HRESULT hr = context->CreateEffect(ClsidLiquidLensEffect, &effect);
            // CreateEffect documents both results for an unregistered effect.
            if (hr == D2DERR_EFFECT_IS_NOT_REGISTERED || hr == HRESULT_FROM_WIN32(ERROR_NOT_FOUND))
            {
                std::lock_guard lock(registrationMutex);
                hr = context->CreateEffect(ClsidLiquidLensEffect, &effect);
                if (hr == D2DERR_EFFECT_IS_NOT_REGISTERED || hr == HRESULT_FROM_WIN32(ERROR_NOT_FOUND))
                {
                    stage = L"compile-lens";
                    HRESULT compileHr = S_OK;
                    if (CompiledLensShader(compileHr).empty())
                        winrt::throw_hresult(FAILED(compileHr) ? compileHr : E_FAIL);
                    stage = L"register-lens";
                    ComPtr<ID2D1Factory> baseFactory;
                    context->GetFactory(&baseFactory);
                    ComPtr<ID2D1Factory1> factory;
                    winrt::check_hresult(baseFactory.As(&factory));
                    static const D2D1_PROPERTY_BINDING bindings[] = {
                        D2D1_BLOB_TYPE_BINDING(L"Params", &LensEffect::SetParams, &LensEffect::GetParams),
                    };
                    winrt::check_hresult(factory->RegisterEffectFromString(
                        ClsidLiquidLensEffect,
                        kLensEffectXml,
                        bindings,
                        static_cast<UINT32>(std::size(bindings)),
                        &LensEffect::CreateEffect));
                    stage = L"instantiate-lens";
                    hr = context->CreateEffect(ClsidLiquidLensEffect, &effect);
                }
            }
            winrt::check_hresult(hr);
        }

        void EnsureBitmap(ID2D1DeviceContext* context, ComPtr<ID2D1Bitmap1>& bitmap,
            int width, int height, DXGI_FORMAT format = DXGI_FORMAT_B8G8R8A8_UNORM)
        {
            const auto previous = bitmap ? bitmap->GetPixelSize() : D2D1_SIZE_U{};
            if (previous.width >= static_cast<UINT>(width) && previous.height >= static_cast<UINT>(height)) return;
            const auto size = D2D1::SizeU((std::max)(previous.width, static_cast<UINT>(width)),
                (std::max)(previous.height, static_cast<UINT>(height)));
            bitmap.Reset();
            winrt::check_hresult(context->CreateBitmap(size, nullptr, 0,
                D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET,
                    D2D1::PixelFormat(format, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96), &bitmap));
        }

        // Always detach the target, including on errors. All calls are on the
        // card STA and this is never the context returned by Composition BeginDraw.
        class TargetDraw
        {
        public:
            TargetDraw(ID2D1DeviceContext* value, ID2D1Bitmap1* target) : context(value)
            {
                context->GetTarget(&previous);
                context->GetTransform(&transform);
                context->SetTarget(target);
                context->SetTransform(D2D1::Matrix3x2F::Identity());
                context->BeginDraw();
            }
            ~TargetDraw() { if (active) End(); }
            HRESULT End()
            {
                const HRESULT result = context->EndDraw();
                context->SetTarget(previous.Get());
                context->SetTransform(transform);
                active = false;
                return result;
            }
        private:
            ID2D1DeviceContext* context;
            ComPtr<ID2D1Image> previous;
            D2D1_MATRIX_3X2_F transform{};
            bool active{ true };
        };

        void DrawLens(ID2D1DeviceContext* context, ID2D1Effect* lens, const LensParams& params,
            ComPtr<ID2D1Bitmap1>& scene, int width, int height, const wchar_t*& stage)
        {
            stage = L"lens-parameters";
            winrt::check_hresult(lens->SetValue(0u, reinterpret_cast<const BYTE*>(&params),
                static_cast<UINT32>(sizeof(params))));
            stage = L"draw-lens";
            EnsureBitmap(context, scene, width, height);
            TargetDraw draw(context, scene.Get());
            context->Clear(D2D1::ColorF(0, 0.f));
            context->DrawImage(lens, D2D1::Point2F(0, 0),
                D2D1::RectF(0, 0, static_cast<float>(width), static_cast<float>(height)));
            winrt::check_hresult(draw.End());
        }
    }

    void RefractionSurface::EnsureEffects(ID2D1DeviceContext* context)
    {
        if (!transform)
        {
            stage = L"create-effects";
            winrt::check_hresult(context->CreateEffect(CLSID_D2D12DAffineTransform, &transform));
            stage = L"create-lens";
            CreateLensEffect(context, lens, stage);
        }
    }

    void RefractionSurface::Upload(const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
        int width, int height)
    {
        const auto area = D2D1::RectF(0, 0, static_cast<float>(width), static_cast<float>(height));
        stage = L"surface-upload";
        surface.Ensure(device, (std::max)(width, surface.Width()), (std::max)(height, surface.Height()));
        {
            DrawScope draw(surface);
            if (!draw) winrt::throw_hresult(FAILED(surface.LastResult()) ? surface.LastResult() : E_FAIL);
            draw->Clear(D2D1::ColorF(0, 0.f));
            draw->DrawBitmap(scene.Get(), area, 1, D2D1_INTERPOLATION_MODE_LINEAR, area);
        }
        winrt::check_hresult(surface.LastResult());
    }

    int RefractionSurface::SamplingMargin(float scale)
    {
        // Use a stable maximum so dragging a slider never restarts capture.
        return static_cast<int>(std::ceil((3 * MaxBlurDip + SampleSpread(TravelDip(1), Fringe(1))) * scale + 4));
    }

    bool RefractionSurface::RenderCells(Graphics& graphics,
        const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
        ID2D1Bitmap1* source, const CellLensGrid& grid)
    {
        try
        {
            stage = L"cell-grid";
            if (!source || grid.origins.empty() || grid.origins.size() > 8192 ||
                grid.width < 2 || grid.height < 2 || grid.width > 8192 || grid.height > 8192 ||
                !(grid.scale > 0 && grid.scale <= 8192))
                winrt::throw_hresult(E_INVALIDARG);

            auto params = Lens(static_cast<float>(grid.width), static_cast<float>(grid.height),
                grid.radius, grid.scale, grid.optics, 0);
            params.columns = grid.Columns();
            params.rows = grid.Rows();
            // All taps move inward by less than the half extent. Two pixels
            // cover bilinear filtering plus fractional placement at any DPI.
            constexpr int padding = 2;
            params.tilePadding = static_cast<float>(padding);
            const int strideX = grid.width + 2 * padding, strideY = grid.height + 2 * padding;
            if (strideX > 8192 / params.columns || strideY > 8192 / params.rows)
                winrt::throw_hresult(E_INVALIDARG);
            const int inputWidth = strideX * params.columns, inputHeight = strideY * params.rows;
            const int width = (grid.width + 2) * params.columns, height = (grid.height + 2) * params.rows;
            // A calendar's capacity only changes with layout/DPI, never with
            // hover. Do not retain a high-DPI allocation after a downscale.
            if (surface.Width() > width || surface.Height() > height) Release();
            auto* context = graphics.ResourceContext();
            EnsureEffects(context);
            stage = L"cell-input";
            EnsureBitmap(context, input, inputWidth, inputHeight);
            const auto sourceSize = source->GetSize();
            transform->SetInput(0, source, TRUE);
            {
                TargetDraw draw(context, input.Get());
                context->Clear(D2D1::ColorF(0, 0.f));
                const auto area = D2D1::RectF(-params.tilePadding, -params.tilePadding,
                    params.width + params.tilePadding, params.height + params.tilePadding);
                for (int i = 0; i < static_cast<int>(grid.origins.size()); ++i)
                {
                    const auto origin = grid.origins[i];
                    const auto tile = grid.Tile(i, padding);
                    const auto from = D2D1::RectF(origin.x + area.left, origin.y + area.top,
                        origin.x + area.right, origin.y + area.bottom);
                    if (from.left >= 0 && from.top >= 0 &&
                        from.right <= sourceSize.width && from.bottom <= sourceSize.height)
                    {
                        // Same-size linear copies batch without changing an effect
                        // property per tile. Keep the fractional source origin.
                        const auto to = D2D1::RectF(tile.x + area.left, tile.y + area.top,
                            tile.x + area.right, tile.y + area.bottom);
                        context->DrawBitmap(source, to, 1, D2D1_INTERPOLATION_MODE_LINEAR, from);
                    }
                    else
                    {
                        // At a parent edge preserve the individual lens's
                        // transparent out-of-bounds samples.
                        winrt::check_hresult(transform->SetValue(D2D1_2DAFFINETRANSFORM_PROP_TRANSFORM_MATRIX,
                            D2D1::Matrix3x2F::Translation(-origin.x, -origin.y)));
                        context->DrawImage(transform.Get(), D2D1::Point2F(tile.x - padding, tile.y - padding), area);
                    }
                }
                winrt::check_hresult(draw.End());
            }
            transform->SetInput(0, nullptr);
            stage = L"cell-lenses";
            boundSigma = -1.f;
            lens->SetInput(0, input.Get(), TRUE);
            lens->SetInput(1, input.Get(), TRUE);
            DrawLens(context, lens.Get(), params, scene, width, height, stage);
            Upload(device, width, height);
            result = S_OK;
            stage = L"ready";
            return true;
        }
        catch (const winrt::hresult_error& error) { result = error.code(); }
        catch (...) { result = E_FAIL; }
        Release();
        return false;
    }

    bool RefractionSurface::Render(Graphics& graphics,
        const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
        ID2D1Image* source, const D2D1_MATRIX_3X2_F& sourceToLocal,
        int width, int height, float radius, float scale, bool dark, GlassOptics optics,
        const GlassControl* control)
    {
        try
        {
            stage = L"validate";
            if (!source || width < 2 || height < 2 || width > 8192 || height > 8192)
                winrt::throw_hresult(E_INVALIDARG);
            auto* context = graphics.ResourceContext();
            EnsureEffects(context);
            stage = L"source-transform";
            if (control) transform->SetInput(0, source, TRUE);
            else
            {
                // The monitor capture ends at the physical edge. A card entering
                // or leaving across it would otherwise blur and refract toward
                // transparent; clamp extends the edge pixels instead.
                if (!border)
                {
                    winrt::check_hresult(context->CreateEffect(CLSID_D2D1Border, &border));
                    winrt::check_hresult(border->SetValue(D2D1_BORDER_PROP_EDGE_MODE_X, D2D1_BORDER_EDGE_MODE_CLAMP));
                    winrt::check_hresult(border->SetValue(D2D1_BORDER_PROP_EDGE_MODE_Y, D2D1_BORDER_EDGE_MODE_CLAMP));
                }
                border->SetInput(0, source, TRUE);
                transform->SetInputEffect(0, border.Get(), TRUE);
            }
            winrt::check_hresult(transform->SetValue(D2D1_2DAFFINETRANSFORM_PROP_TRANSFORM_MATRIX, sourceToLocal));
            if (control)
            {
                stage = L"control-input";
                constexpr int padding = 2;
                EnsureBitmap(context, input, width + 2 * padding, height + 2 * padding);
                {
                    TargetDraw draw(context, input.Get());
                    // Padding outside the parent scene stays transparent, avoiding
                    // a dark halo when the lens samples across a card boundary.
                    context->Clear(D2D1::ColorF(0, 0.f));
                    const auto area = D2D1::RectF(-static_cast<float>(padding), -static_cast<float>(padding),
                        static_cast<float>(width + padding), static_cast<float>(height + padding));
                    context->DrawImage(transform.Get(), D2D1::Point2F(0, 0), area);
                    if (control->track.bottom > control->track.top)
                    {
                        auto rail = control->track;
                        rail.left = (rail.left - control->bounds.left) * scale + padding;
                        rail.right = (rail.right - control->bounds.left) * scale + padding;
                        rail.top = (rail.top - control->bounds.top) * scale + padding;
                        rail.bottom = (rail.bottom - control->bounds.top) * scale + padding;
                        auto track = graphics.Brush(context, control->trackColor);
                        auto fill = graphics.Brush(context, control->fillColor);
                        const float corner = (rail.bottom - rail.top) / 2;
                        context->FillRoundedRectangle(D2D1::RoundedRect(rail, corner, corner), track.Get());
                        rail.right = rail.left + (rail.right - rail.left) * std::clamp(control->ratio, 0.f, 1.f);
                        if (rail.right > rail.left)
                            context->FillRoundedRectangle(D2D1::RoundedRect(rail,
                                (std::min)(corner, (rail.right - rail.left) / 2), corner), fill.Get());
                    }
                    winrt::check_hresult(draw.End());
                }
                transform->SetInput(0, input.Get(), TRUE);
                winrt::check_hresult(transform->SetValue(D2D1_2DAFFINETRANSFORM_PROP_TRANSFORM_MATRIX,
                    D2D1::Matrix3x2F::Translation(-static_cast<float>(padding), -static_cast<float>(padding))));
            }
            const float interaction = control ? (control->pressed ? 1.f : .4f * std::clamp(control->hover, 0.f, 1.f)) : 0.f;
            const auto params = Lens(static_cast<float>(width), static_cast<float>(height),
                radius, scale, optics, control ? 0 : (dark ? -1 : 1), interaction);
            stage = L"blur";
            // Both inputs have the same scene coordinates. The unfiltered
            // path also handles 0% and nested lenses without a Gaussian pass.
            const float sigma = MaxBlurDip * params.blur * scale;
            if (sigma != boundSigma)
            {
                if (sigma > 0)
                {
                    if (!gaussian)
                    {
                        winrt::check_hresult(context->CreateEffect(CLSID_D2D1GaussianBlur, &gaussian));
                        winrt::check_hresult(gaussian->SetValue(D2D1_GAUSSIANBLUR_PROP_BORDER_MODE, D2D1_BORDER_MODE_HARD));
                        gaussian->SetInputEffect(0, transform.Get());
                    }
                    winrt::check_hresult(gaussian->SetValue(D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION, sigma));
                }
                // New pixels invalidate the source transform without rewiring
                // either branch of the graph on every wallpaper frame.
                lens->SetInputEffect(0, sigma > 0 ? gaussian.Get() : transform.Get());
                lens->SetInputEffect(1, transform.Get());
                boundSigma = sigma;
            }
            DrawLens(context, lens.Get(), params, scene, width, height, stage);
            Upload(device, width, height);
            result = S_OK;
            stage = L"ready";
            return true;
        }
        catch (const winrt::hresult_error& error) { result = error.code(); }
        catch (...) { result = E_FAIL; }
        Release();
        return false;
    }

    winrt::Windows::UI::Composition::CompositionBrush RefractionSurface::Brush(
        const winrt::Windows::UI::Composition::Compositor& compositor)
    {
        if (bound != surface.Handle())
        {
            bound = surface.Handle();
            brush = bound ? compositor.CreateSurfaceBrush(bound) : nullptr;
            if (brush)
            {
                brush.Stretch(winrt::Windows::UI::Composition::CompositionStretch::None);
                brush.HorizontalAlignmentRatio(0); brush.VerticalAlignmentRatio(0);
            }
        }
        return brush;
    }

    void RefractionSurface::DiscardSource()
    {
        if (transform) transform->SetInput(0, nullptr);
        if (border) border->SetInput(0, nullptr);
    }

    void RefractionSurface::Release()
    {
        brush = nullptr; bound = nullptr; surface.Release();
        border.Reset(); transform.Reset(); gaussian.Reset(); lens.Reset();
        boundSigma = -1.f;
        scene.Reset(); input.Reset();
    }
}
