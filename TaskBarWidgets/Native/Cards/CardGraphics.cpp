#include "CardPch.h"
#include <d2d1effects.h>
#include <d2d1svg.h>
#include <numbers>
#include <cstring>

namespace
{
    // The Gaussian blur effect CLSID as documented by Direct2D; declared locally so
    // the linker does not need a GUID definition out of d2d1.lib.
    const CLSID GaussianBlurEffect = { 0x1feb6d69, 0x2fe6, 0x4ac9,
        { 0x8c, 0x58, 0x1d, 0x7f, 0x93, 0xe7, 0xa6, 0xa5 } };
}
#include "CardGraphics.h"
#include "CardTypes.h"
#include "CardIcons.h"

#include <cryptuiapi.h>
#include <dxgi1_4.h>
#include <wincrypt.h>

#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "d2d1.lib")
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dwrite.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "windowscodecs.lib")

using Microsoft::WRL::ComPtr;

namespace Cards
{
    namespace
    {
        template <typename T>
        winrt::com_ptr<T> Abi(const winrt::Windows::Foundation::IUnknown& value)
        {
            winrt::com_ptr<T> result;
            winrt::check_hresult(value.as(winrt::guid_of<T>(), result.put_void()));
            return result;
        }

        std::wstring FormatKey(const std::wstring& family, float size, int weight, int alignment, bool wrap)
        {
            wchar_t buffer[160]{};
            swprintf_s(buffer, L"%s|%.2f|%d|%d|%d", family.c_str(), size, weight, alignment, wrap ? 1 : 0);
            return buffer;
        }

        bool DecodeBase64(const std::wstring& text, std::vector<BYTE>& bytes)
        {
            if (text.empty()) return false;
            // Base64 payloads are ASCII, so a UTF-8 round trip is exact.
            const std::string narrow = WideToUtf8(text);
            DWORD length = 0;
            if (!CryptStringToBinaryA(narrow.c_str(), static_cast<DWORD>(narrow.size()),
                CRYPT_STRING_BASE64, nullptr, &length, nullptr, nullptr) || length == 0)
                return false;
            bytes.resize(length);
            return CryptStringToBinaryA(narrow.c_str(), static_cast<DWORD>(narrow.size()),
                CRYPT_STRING_BASE64, bytes.data(), &length, nullptr, nullptr) != FALSE;
        }

        bool ReadWholeFile(const std::wstring& path, std::vector<BYTE>& bytes)
        {
            const HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (file == INVALID_HANDLE_VALUE) return false;
            LARGE_INTEGER size{};
            bool ok = GetFileSizeEx(file, &size) != FALSE && size.QuadPart > 0 &&
                size.QuadPart < static_cast<LONGLONG>(64 * 1024 * 1024);
            if (ok)
            {
                bytes.resize(static_cast<size_t>(size.QuadPart));
                DWORD read{};
                ok = ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) != FALSE &&
                    read == bytes.size();
            }
            CloseHandle(file);
            return ok;
        }
    }

    Graphics::~Graphics() { Release(); }

    void Graphics::Release()
    {
        ClearControlGlyphCache();
        ReleaseMask();
        bitmaps.clear();
        bitmapBytes = 0;
        formats.clear();
        layouts.clear();
        icons.clear();
        iconContext.Reset();
        context.Reset();
        d2dDevice.Reset();
        factory.Reset();
        write.Reset();
        wic.Reset();
        dxgiDevice.Reset();
        ready = false;
    }

    void Graphics::TrimResources()
    {
        if (d2dDevice) d2dDevice->ClearResources(0);
        // Also submit destruction of references just dropped by card effects.
        ComPtr<ID3D11Device> renderDevice;
        if (dxgiDevice && SUCCEEDED(dxgiDevice.As(&renderDevice)))
        {
            ComPtr<ID3D11DeviceContext> immediate;
            renderDevice->GetImmediateContext(immediate.GetAddressOf());
            immediate->ClearState(); immediate->Flush();
        }
        ComPtr<IDXGIDevice3> device;
        if (dxgiDevice && SUCCEEDED(dxgiDevice.As(&device))) device->Trim();
    }

    uint64_t Graphics::LocalVideoMemoryUsage() const
    {
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIAdapter3> memoryAdapter;
        DXGI_QUERY_VIDEO_MEMORY_INFO info{};
        if (!dxgiDevice || FAILED(dxgiDevice->GetAdapter(adapter.GetAddressOf())) ||
            FAILED(adapter.As(&memoryAdapter)) ||
            FAILED(memoryAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info))) return 0;
        return info.CurrentUsage;
    }

    D3D_DRIVER_TYPE Graphics::DriverFor(MaterialKind material)
    {
        // Only live refraction consumes monitor textures on every frame. For
        // Mica/solid, DWM composites the motion and D2D rasterizes small, mostly
        // static surfaces. WARP avoids a second vendor device and its cold start.
        return material == MaterialKind::LiquidGlass ? D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE_WARP;
    }

    bool Graphics::CreateFactories()
    {
        D2D1_FACTORY_OPTIONS options{};
#ifdef _DEBUG
        options.debugLevel = D2D1_DEBUG_LEVEL_NONE;
#endif
        if (FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED,
            __uuidof(ID2D1Factory1), &options, reinterpret_cast<void**>(factory.GetAddressOf()))))
        {
            diagnostic = L"D2D1CreateFactory failed";
            return false;
        }
        // The card thread owns the factory: DWRITE_FACTORY_TYPE_SHARED still
        // returns a thread-safe object but never serializes the whole process.
        if (FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory5),
            reinterpret_cast<IUnknown**>(write.GetAddressOf()))))
        {
            diagnostic = L"DWriteCreateFactory failed";
            return false;
        }
        if (FAILED(CoCreateInstance(CLSID_WICImagingFactory2, nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(wic.GetAddressOf()))))
        {
            diagnostic = L"WIC imaging factory unavailable";
            return false;
        }
        return true;
    }

    bool Graphics::Initialize(D3D_DRIVER_TYPE preferred)
    {
        if (ready) return true;
        if (!CreateFactories() || !CreateDeviceResources(preferred))
        {
            Release(); // Drop partial COM outputs before retrying, preserving diagnostic.
            return false;
        }
        diagnostic.clear();
        preference = preferred;
        ready = true;
        return true;
    }

    bool Graphics::CreateDeviceResources(D3D_DRIVER_TYPE preferred)
    {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> deviceContext;
        const auto create = [&](D3D_DRIVER_TYPE driver, UINT options = 0)
        {
            return D3D11CreateDevice(nullptr, driver, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT | options,
                nullptr, 0, D3D11_SDK_VERSION, device.ReleaseAndGetAddressOf(), nullptr, deviceContext.ReleaseAndGetAddressOf());
        };
        // Small card surfaces share one rendering thread. Avoid reserving an extra
        // driver worker pool. Preserve the original hardware path on unsupported drivers.
        constexpr auto compact = D3D11_CREATE_DEVICE_PREVENT_INTERNAL_THREADING_OPTIMIZATIONS;
        HRESULT result = create(preferred, compact);
        if (FAILED(result) && preferred != D3D_DRIVER_TYPE_HARDWARE)
            result = create(D3D_DRIVER_TYPE_HARDWARE, compact);
        if (FAILED(result)) result = create(D3D_DRIVER_TYPE_HARDWARE);
        if (FAILED(result)) result = create(D3D_DRIVER_TYPE_WARP);
        if (FAILED(result)) { diagnostic = L"D3D11CreateDevice failed"; return false; }
        if (FAILED(device.As(&dxgiDevice))) { diagnostic = L"DXGI device unavailable"; return false; }
        if (FAILED(factory->CreateDevice(dxgiDevice.Get(), d2dDevice.GetAddressOf())))
        {
            diagnostic = L"ID2D1Factory1::CreateDevice failed";
            return false;
        }
        if (FAILED(d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
            context.GetAddressOf())))
        {
            diagnostic = L"CreateDeviceContext failed";
            return false;
        }
        context->SetAntialiasMode(D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
        context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        return true;
    }

    winrt::Windows::UI::Composition::CompositionGraphicsDevice Graphics::CreateGraphicsDevice(
        const winrt::Windows::UI::Composition::Compositor& compositor, std::wstring& error, D3D_DRIVER_TYPE preferred)
    {
        error.clear();
        if (!Initialize(preferred))
        {
            error = diagnostic.empty() ? L"graphics device unavailable" : diagnostic;
            return nullptr;
        }
        if (!compositor)
        {
            error = L"compositor unavailable";
            return nullptr;
        }
        const auto interop = Abi<ABI::Windows::UI::Composition::ICompositorInterop>(compositor);
        winrt::com_ptr<ABI::Windows::UI::Composition::ICompositionGraphicsDevice> device;
        if (FAILED(interop->CreateGraphicsDevice(d2dDevice.Get(), device.put())))
        {
            error = L"CreateGraphicsDevice failed";
            return nullptr;
        }
        return device.as<winrt::Windows::UI::Composition::CompositionGraphicsDevice>();
    }

    void DrawingSurface::Release()
    {
        if (drawing && surface)
        {
            if (auto resource = surface.try_as<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>())
                resource->EndDraw();
        }
        drawing = false;
        context.Reset();
        surface = nullptr;
        width = 0;
        height = 0;
    }

    void DrawingSurface::Ensure(const winrt::Windows::UI::Composition::CompositionGraphicsDevice& device,
        int widthPixels, int heightPixels)
    {
        widthPixels = (std::max)(1, widthPixels);
        heightPixels = (std::max)(1, heightPixels);
        if (!device) return;
        if (!surface)
        {
            surface = device.CreateDrawingSurface(
                winrt::Windows::Foundation::Size(static_cast<float>(widthPixels),
                    static_cast<float>(heightPixels)),
                winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized,
                winrt::Windows::Graphics::DirectX::DirectXAlphaMode::Premultiplied);
            lastResult = S_OK;
            width = widthPixels;
            height = heightPixels;
            return;
        }
        if (width == widthPixels && height == heightPixels) return;
        try
        {
            const auto resource = Abi<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>(surface);
            lastResult = resource->Resize(SIZE{ widthPixels, heightPixels });
        }
        catch (...) { lastResult = winrt::to_hresult(); }
        if (FAILED(lastResult)) { Release(); return; }
        width = widthPixels;
        height = heightPixels;
    }

    ID2D1DeviceContext* DrawingSurface::Begin(D2D1_POINT_2F& offset)
    {
        offset = D2D1_POINT_2F{ 0, 0 };
        if (!surface || drawing) return nullptr;
        try
        {
            const auto resource = Abi<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>(surface);
            ComPtr<ID2D1DeviceContext> device;
            POINT updateOffset{};
            lastResult = resource->BeginDraw(nullptr, __uuidof(ID2D1DeviceContext),
                reinterpret_cast<void**>(device.GetAddressOf()), &updateOffset);
            if (FAILED(lastResult))
                return nullptr;
            context = device;
            context->SetAntialiasMode(D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            drawing = true;
            offset = D2D1_POINT_2F{ static_cast<float>(updateOffset.x), static_cast<float>(updateOffset.y) };
            return context.Get();
        }
        catch (...) { return nullptr; }
    }

    void DrawingSurface::End()
    {
        if (!drawing || !surface) { drawing = false; context.Reset(); return; }
        drawing = false;
        context.Reset();
        try
        {
            const auto resource = Abi<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>(surface);
            lastResult = resource->EndDraw();
            if (FAILED(lastResult)) Release();
        }
        catch (...) { Release(); }
    }

    ID2D1Bitmap1* Graphics::BitmapFromConverter(IWICFormatConverter* converter)
    {
        if (!context || !converter) return nullptr;
        const auto properties = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
        ComPtr<ID2D1Bitmap1> bitmap;
        if (FAILED(context->CreateBitmapFromWicBitmap(converter, &properties, bitmap.GetAddressOf())))
            return nullptr;
        return bitmap.Detach();
    }

    ComPtr<IDWriteTextLayout> Graphics::TextLayout(const std::wstring& text,
        const std::wstring& family, float sizeDip, int weight, float widthDip, float heightDip,
        bool italic, bool underline, bool strikeout, bool ellipsis, float dpiScale,
        DWRITE_TEXT_ALIGNMENT alignment, DWRITE_PARAGRAPH_ALIGNMENT vertical)
    {
        if (!write || text.empty() || widthDip <= 0 || heightDip <= 0) return {};
        // Do not retain arbitrarily large IPC strings in the shared layout cache.
        const bool cacheable = text.size() <= 4096 && family.size() <= 256;
        const auto key = std::tie(text, family, sizeDip, weight, widthDip, heightDip,
            italic, underline, strikeout, ellipsis, dpiScale, alignment, vertical);
        if (cacheable)
            for (const auto& entry : layouts) if (entry.first == key) return entry.second;
        auto* format = TextFormat(family, sizeDip, weight, alignment, false);
        if (!format) return {};
        ComPtr<IDWriteTextLayout> layout;
        if (FAILED(write->CreateTextLayout(text.c_str(), static_cast<UINT32>(text.size()), format,
            widthDip, heightDip, layout.GetAddressOf()))) return {};
        layout->SetParagraphAlignment(vertical);
        const DWRITE_TEXT_RANGE range{ 0, static_cast<UINT32>(text.size()) };
        layout->SetFontStyle(italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL, range);
        layout->SetUnderline(underline, range);
        layout->SetStrikethrough(strikeout, range);
        if (ellipsis)
        {
            ComPtr<IDWriteInlineObject> sign;
            if (SUCCEEDED(write->CreateEllipsisTrimmingSign(format, sign.GetAddressOf())))
            {
                const DWRITE_TRIMMING trimming{ DWRITE_TRIMMING_GRANULARITY_CHARACTER, 0, 0 };
                layout->SetTrimming(&trimming, sign.Get());
            }
        }
        ++textLayoutCreateCount;
        if (cacheable)
        {
            if (layouts.size() == 64) layouts.erase(layouts.begin());
            layouts.emplace_back(key, layout);
        }
        return layout;
    }

    template<class Paint>
    bool Graphics::RasterIcon(ID2D1DeviceContext* target, const IconArt& art, Color color,
        float left, float top, float size, Paint paint)
    {
        if (!target || !d2dDevice || size <= 0) return false;
        D2D1_MATRIX_3X2_F transform{};
        target->GetTransform(&transform);
        const float scale = transform._11;
        if (scale <= 0 || transform._22 != scale || transform._12 || transform._21) return false;
        // Determine subpixel phase before adding the integer atlas translation.
        // All curve drawing happens near (0,0), independent of atlas allocation.
        const double x = static_cast<double>(left) * scale, y = static_cast<double>(top) * scale;
        const int phaseX = static_cast<int>(std::lround((x - std::floor(x)) * 256));
        const int phaseY = static_cast<int>(std::lround((y - std::floor(y)) * 256));
        const IconKey key{art, color.r, color.g, color.b, color.a, size, scale, phaseX, phaseY};
        ComPtr<ID2D1Bitmap1> bitmap;
        for (const auto& item : icons) if (item.first == key) { bitmap = item.second; break; }
        constexpr float padding = 2;
        if (!bitmap)
        {
            if (!iconContext && FAILED(d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
                iconContext.GetAddressOf()))) return false;
            const UINT pixels = static_cast<UINT>(std::ceil(size * scale)) + 5;
            if (FAILED(iconContext->CreateBitmap(D2D1::SizeU(pixels, pixels), nullptr, 0,
                D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET,
                    D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96),
                bitmap.GetAddressOf()))) return false;
            iconContext->SetTarget(bitmap.Get());
            iconContext->SetDpi(96, 96);
            iconContext->SetUnitMode(D2D1_UNIT_MODE_DIPS);
            iconContext->SetTransform(D2D1::Matrix3x2F::Scale(scale, scale) *
                D2D1::Matrix3x2F::Translation(padding + phaseX / 256.0f, padding + phaseY / 256.0f));
            iconContext->BeginDraw();
            iconContext->Clear(D2D1::ColorF(0, 0.0f));
            const bool painted = paint(iconContext.Get());
            const auto result = iconContext->EndDraw();
            iconContext->SetTarget(nullptr);
            if (!painted || FAILED(result)) return false;
            if (icons.size() == 64) icons.erase(icons.begin());
            icons.emplace_back(key, bitmap);
        }
        const float drawX = static_cast<float>(std::floor(x)) + transform.dx - padding;
        const float drawY = static_cast<float>(std::floor(y)) + transform.dy - padding;
        const auto pixels = bitmap->GetPixelSize();
        target->SetTransform(D2D1::Matrix3x2F::Identity());
        target->DrawBitmap(bitmap.Get(), D2D1::RectF(drawX, drawY, drawX + pixels.width, drawY + pixels.height),
            1, D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR);
        target->SetTransform(transform);
        return true;
    }

    void Graphics::WeatherIcon(ID2D1DeviceContext* target, Symbol symbol, bool night, bool dark,
        float left, float top, float size)
    {
        if (!target || !d2dDevice) return;
        if (!RasterIcon(target, std::tuple{symbol, night, dark}, {}, left, top, size, [&](auto* local)
        {
            DrawWeatherSymbol(local, symbol, night, WeatherColors(dark), 0, 0, size);
            return true;
        }))
            DrawWeatherSymbol(target, symbol, night, WeatherColors(dark), left, top, size);
    }

    bool Graphics::StaticSvg(ID2D1DeviceContext* target, const char* svg, Color color,
        float left, float top, float size)
    {
        return RasterIcon(target, svg, color, left, top, size, [&](ID2D1DeviceContext* local)
        {
            ComPtr<ID2D1DeviceContext5> svgContext;
            ComPtr<IStream> stream;
            if (FAILED(local->QueryInterface(IID_PPV_ARGS(svgContext.GetAddressOf()))) ||
                FAILED(CreateStreamOnHGlobal(nullptr, TRUE, stream.GetAddressOf()))) return false;
            const auto length = static_cast<ULONG>(std::strlen(svg));
            ULONG written = 0;
            if (FAILED(stream->Write(svg, length, &written)) || written != length ||
                FAILED(stream->Seek({}, STREAM_SEEK_SET, nullptr))) return false;
            ComPtr<ID2D1SvgDocument> document;
            if (FAILED(svgContext->CreateSvgDocument(stream.Get(), D2D1::SizeF(size, size),
                document.GetAddressOf()))) return false;
            ComPtr<ID2D1SvgElement> root;
            ComPtr<ID2D1SvgPaint> fill;
            document->GetRoot(root.GetAddressOf());
            const auto ink = D2D1::ColorF(color.r, color.g, color.b, color.a);
            if (!root || FAILED(document->CreatePaint(D2D1_SVG_PAINT_TYPE_COLOR, &ink, nullptr,
                fill.GetAddressOf())) || FAILED(root->SetAttributeValue(L"fill", fill.Get()))) return false;
            svgContext->DrawSvgDocument(document.Get());
            return true;
        });
    }

    void Graphics::CircularArc(ID2D1DeviceContext* target, float x, float y, float radius,
        float start, float sweep, Color color)
    {
        constexpr float stroke = 2.f;
        if (!target || radius <= 0 || sweep == 0) return;
        if (std::abs(sweep) >= 360.f)
        {
            if (const auto brush = Brush(target, color))
                target->DrawEllipse(D2D1::Ellipse({x, y}, radius, radius), brush.Get(), stroke);
            return;
        }
        const float half = radius + stroke;
        const auto paint = [&](ID2D1DeviceContext* dc, float cx, float cy)
        {
            const auto point = [&](float degrees)
            {
                const auto radians = degrees * (std::numbers::pi_v<float> / 180.f);
                return D2D1::Point2F(cx + radius * std::sin(radians), cy - radius * std::cos(radians));
            };
            const auto ink = Brush(dc, color);
            ComPtr<ID2D1PathGeometry> path;
            ComPtr<ID2D1GeometrySink> sink;
            if (!ink || !factory || FAILED(factory->CreatePathGeometry(path.GetAddressOf())) ||
                FAILED(path->Open(sink.GetAddressOf()))) return false;
            sink->BeginFigure(point(start), D2D1_FIGURE_BEGIN_HOLLOW);
            sink->AddArc(D2D1::ArcSegment(point(start + sweep), D2D1::SizeF(radius, radius), 0.f,
                sweep < 0 ? D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE : D2D1_SWEEP_DIRECTION_CLOCKWISE,
                std::abs(sweep) > 180 ? D2D1_ARC_SIZE_LARGE : D2D1_ARC_SIZE_SMALL));
            sink->EndFigure(D2D1_FIGURE_END_OPEN);
            if (FAILED(sink->Close())) return false;
            dc->DrawGeometry(path.Get(), ink.Get(), stroke);
            return true;
        };
        if (!RasterIcon(target, std::pair{start, sweep}, color, x - half, y - half, 2 * half,
            [&](auto* local) { return paint(local, half, half); }))
            paint(target, x, y);
    }

    ID2D1Bitmap1* Graphics::DecodeImage(const std::wstring& source, int decodeWidthPixels,
        int decodeHeightPixels)
    {
        if (source.empty() || !wic || !context) return nullptr;
        const auto key = std::tie(source, decodeWidthPixels, decodeHeightPixels);
        const auto cached = bitmaps.find(key);
        if (cached != bitmaps.end()) return cached->second.bitmap.Get();

        // Charge the original "|WxH" suffix without copying the source on hits.
        constexpr uint64_t budget = 8ull * 1024 * 1024;
        const uint64_t keyBytes = (source.size() + 2 + std::to_wstring(decodeWidthPixels).size() +
            std::to_wstring(decodeHeightPixels).size()) * sizeof(wchar_t);
        if (keyBytes >= budget) return nullptr;

        std::vector<BYTE> bytes;
        if (source.rfind(L"data:", 0) == 0)
        {
            const auto comma = source.find(L',');
            if (comma == std::wstring::npos || !DecodeBase64(source.substr(comma + 1), bytes) || bytes.empty())
                return nullptr;
        }
        else if (!ReadWholeFile(source, bytes))
        {
            return nullptr;
        }

        ComPtr<IWICStream> stream;
        ComPtr<IWICBitmapDecoder> decoder;
        ComPtr<IWICBitmapFrameDecode> frame;
        ComPtr<IWICFormatConverter> converter;
        if (FAILED(wic->CreateStream(stream.GetAddressOf()))) return nullptr;
        if (FAILED(stream->InitializeFromMemory(bytes.data(), static_cast<DWORD>(bytes.size())))) return nullptr;
        if (FAILED(wic->CreateDecoderFromStream(stream.Get(), nullptr, WICDecodeMetadataCacheOnDemand,
            decoder.GetAddressOf()))) return nullptr;
        if (FAILED(decoder->GetFrame(0, frame.GetAddressOf()))) return nullptr;
        if (FAILED(wic->CreateFormatConverter(converter.GetAddressOf()))) return nullptr;
        if (FAILED(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppPBGRA,
            WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
            return nullptr;

        UINT sourceWidth{}, sourceHeight{};
        if (FAILED(converter->GetSize(&sourceWidth, &sourceHeight)) || sourceWidth == 0 || sourceHeight == 0 ||
            sourceWidth > 16384 || sourceHeight > 16384 || static_cast<uint64_t>(sourceWidth) * sourceHeight > 64ull * 1024 * 1024)
            return nullptr;
        const int limitWidth = std::clamp(decodeWidthPixels, 1, 2048);
        const int limitHeight = std::clamp(decodeHeightPixels, 1, 2048);
        if (sourceWidth > static_cast<UINT>(limitWidth) || sourceHeight > static_cast<UINT>(limitHeight))
        {
            const double scale = (std::min)(static_cast<double>(limitWidth) / sourceWidth,
                static_cast<double>(limitHeight) / sourceHeight);
            const UINT targetWidth = (std::max)(1u, static_cast<UINT>(sourceWidth * scale + 0.5));
            const UINT targetHeight = (std::max)(1u, static_cast<UINT>(sourceHeight * scale + 0.5));
            ComPtr<IWICBitmapScaler> scaler;
            ComPtr<IWICFormatConverter> scaled;
            if (FAILED(wic->CreateBitmapScaler(scaler.GetAddressOf())) ||
                FAILED(scaler->Initialize(converter.Get(), targetWidth, targetHeight, WICBitmapInterpolationModeFant)) ||
                FAILED(wic->CreateFormatConverter(scaled.GetAddressOf())) ||
                FAILED(scaled->Initialize(scaler.Get(), GUID_WICPixelFormat32bppPBGRA,
                    WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
                return nullptr;
            converter = std::move(scaled);
        }

        ComPtr<ID2D1Bitmap1> bitmap;
        bitmap.Attach(BitmapFromConverter(converter.Get()));
        if (!bitmap) return nullptr;
        const auto size = bitmap->GetPixelSize();
        const uint64_t incoming = keyBytes + static_cast<uint64_t>(size.width) * size.height * 4;
        if (incoming > budget) return nullptr;
        while (!bitmaps.empty() && (bitmaps.size() >= 32 || bitmapBytes + incoming > budget))
        {
            bitmapBytes -= bitmaps.begin()->second.bytes;
            bitmaps.erase(bitmaps.begin());
        }
        const auto [entry, inserted] = bitmaps.emplace(key, CachedBitmap{std::move(bitmap), incoming});
        if (inserted) bitmapBytes += incoming;
        return entry->second.bitmap.Get();
    }

    void Graphics::ForgetImage(const std::wstring& source)
    {
        if (source.empty()) return;
        for (auto iter = bitmaps.begin(); iter != bitmaps.end();)
            if (std::get<0>(iter->first) == source)
            {
                bitmapBytes -= iter->second.bytes;
                iter = bitmaps.erase(iter);
            }
            else ++iter;
    }

    IDWriteTextFormat* Graphics::TextFormat(const std::wstring& family, float sizeDip, int weight,
        DWRITE_TEXT_ALIGNMENT alignment, bool wrap)
    {
        if (!write) return nullptr;
        const std::wstring key = FormatKey(family, sizeDip, weight, static_cast<int>(alignment), wrap);
        const auto cached = formats.find(key);
        if (cached != formats.end()) return cached->second.Get();
        ComPtr<IDWriteTextFormat> format;
        if (FAILED(write->CreateTextFormat(family.c_str(), nullptr,
            static_cast<DWRITE_FONT_WEIGHT>(weight), DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL, sizeDip, L"zh-CN", format.GetAddressOf())))
            return nullptr;
        format->SetTextAlignment(alignment);
        format->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        format->SetWordWrapping(wrap ? DWRITE_WORD_WRAPPING_WRAP : DWRITE_WORD_WRAPPING_NO_WRAP);
        if (formats.size() >= 64) formats.clear();
        const auto entry = formats.emplace(key, format);
        return entry.first->second.Get();
    }

    // The glow is the plan's "one transparent mask + central blur": every glowing
    // cell writes into an offscreen bitmap, the bitmap is blurred once, and the
    // result is composited in a single pass.
    ID2D1DeviceContext* Graphics::BeginMask(ID2D1DeviceContext* target, D2D1_RECT_F bounds)
    {
        if (!target || !d2dDevice) return nullptr;
        if (!maskContext && FAILED(d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
            maskContext.GetAddressOf()))) return nullptr;
        // DrawScope uses a positive DIP scale followed by an integer atlas offset.
        // Round outward before translating so moving an HWND never shifts the halo.
        target->GetTransform(&maskTransform);
        const float sx = maskTransform._11, sy = maskTransform._22;
        if (sx <= 0 || sy <= 0 || bounds.right <= bounds.left || bounds.bottom <= bounds.top) return nullptr;
        maskOrigin = {std::floor(bounds.left * sx), std::floor(bounds.top * sy)};
        const UINT width = static_cast<UINT>(std::ceil(bounds.right * sx) - maskOrigin.x);
        const UINT height = static_cast<UINT>(std::ceil(bounds.bottom * sy) - maskOrigin.y);
        float dpiX = 96.0f, dpiY = 96.0f;
        target->GetDpi(&dpiX, &dpiY);
        float maskDpiX{}, maskDpiY{};
        if (mask) mask->GetDpi(&maskDpiX, &maskDpiY);
        if (!mask || mask->GetPixelSize().width != width || mask->GetPixelSize().height != height ||
            maskDpiX != dpiX || maskDpiY != dpiY)
        {
            mask.Reset();
            const D2D1_BITMAP_PROPERTIES1 properties = D2D1::BitmapProperties1(
                D2D1_BITMAP_OPTIONS_TARGET,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
                dpiX, dpiY);
            if (FAILED(target->CreateBitmap(D2D1::SizeU(width, height), nullptr, 0, properties,
                mask.GetAddressOf()))) return nullptr;
        }
        // BeginDraw lends us Composition's atlas context for this update only.
        // Keep its target and update clipping intact. A shared mask
        // context renders the offscreen glow without touching that context.
        maskContext->SetTarget(mask.Get());
        maskContext->SetDpi(dpiX, dpiY);
        maskContext->SetUnitMode(target->GetUnitMode());
        maskContext->SetAntialiasMode(target->GetAntialiasMode());
        maskContext->BeginDraw();
        // Blur in surface-local pixels. Including the atlas translation here
        // changes the effect's sampling phase when Composition relocates a frame.
        auto local = maskTransform;
        local.dx = -maskOrigin.x;
        local.dy = -maskOrigin.y;
        maskContext->SetTransform(local);
        maskContext->Clear(D2D1::ColorF(0, 0.0f));
        return maskContext.Get();
    }

    void Graphics::EndMask(ID2D1DeviceContext* target, float blurDip)
    {
        if (!target || !mask || !maskContext) return;
        const HRESULT result = maskContext->EndDraw();
        maskContext->SetTarget(nullptr);
        if (FAILED(result)) return;
        if (!maskBlur && FAILED(target->CreateEffect(GaussianBlurEffect, maskBlur.GetAddressOf())))
        {
            maskBlur.Reset();
            return;
        }
        maskBlur->SetInput(0, mask.Get());
        // Soft borders let the blur extend outside the cropped source.
        // Composite at 1:1 in physical pixels and restore the borrowed transform.
        maskBlur->SetValue(D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION,
            (std::max)(0.1f, blurDip * 0.6f * std::abs(maskTransform._11)));
        maskBlur->SetValue(D2D1_GAUSSIANBLUR_PROP_BORDER_MODE, D2D1_BORDER_MODE_SOFT);
        target->SetTransform(D2D1::Matrix3x2F::Translation(
            maskTransform.dx + maskOrigin.x, maskTransform.dy + maskOrigin.y));
        target->DrawImage(maskBlur.Get(), D2D1_INTERPOLATION_MODE_LINEAR);
        target->SetTransform(maskTransform);
    }

    void Graphics::ReleaseMask()
    {
        mask.Reset();
        maskContext.Reset();
        maskBlur.Reset();
    }

    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> Graphics::Brush(ID2D1DeviceContext* target, Color color)
    {
        Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> brush;
        if (!target) return brush;
        const D2D1_COLOR_F value = D2D1::ColorF(color.r, color.g, color.b, color.a);
        target->CreateSolidColorBrush(value, brush.GetAddressOf());
        return brush;
    }
}
