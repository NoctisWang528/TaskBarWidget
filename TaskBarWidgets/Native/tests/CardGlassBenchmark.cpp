#include "CardPch.h"
#include "CardBackdropCapture.h"
#include "CardMaterial.h"
#include "CardRuntime.h"
#include <chrono>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <locale>
#include <sstream>
#include <stdexcept>
#include <vector>

namespace
{
    using Clock = std::chrono::steady_clock;
    using Microsoft::WRL::ComPtr;

    struct GpuSample
    {
        uint64_t ticks, frequency;
    };

    // Timestamp the immediate context underlying both Direct2D and the drawing
    // surface. This interval includes any queue gaps, and excludes presentation.
    class GpuTimer
    {
    public:
        explicit GpuTimer(IDXGIDevice* dxgi)
        {
            ComPtr<ID3D11Device> d3d;
            winrt::check_hresult(dxgi->QueryInterface(IID_PPV_ARGS(d3d.GetAddressOf())));
            d3d->GetImmediateContext(context.GetAddressOf());
            const auto create = [&](D3D11_QUERY type, ComPtr<ID3D11Query>& query)
            {
                const D3D11_QUERY_DESC desc{type, 0};
                winrt::check_hresult(d3d->CreateQuery(&desc, query.GetAddressOf()));
            };
            create(D3D11_QUERY_TIMESTAMP_DISJOINT, disjoint);
            create(D3D11_QUERY_TIMESTAMP, start);
            create(D3D11_QUERY_TIMESTAMP, finish);
        }

        void Begin()
        {
            context->Begin(disjoint.Get());
            context->End(start.Get());
        }

        GpuSample End()
        {
            context->End(finish.Get());
            context->End(disjoint.Get());
            context->Flush();
            const auto deadline = Clock::now() + std::chrono::seconds(3);
            const auto read = [&](ID3D11Query* query, auto& value)
            {
                while (Clock::now() < deadline)
                {
                    const auto hr = context->GetData(query, &value, sizeof(value), D3D11_ASYNC_GETDATA_DONOTFLUSH);
                    if (hr == S_OK) return;
                    winrt::check_hresult(hr);
                    SwitchToThread();
                }
                throw std::runtime_error("Glass GPU timestamp timeout");
            };
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT timing{};
            uint64_t first{}, last{};
            read(disjoint.Get(), timing);
            read(start.Get(), first);
            read(finish.Get(), last);
            if (timing.Disjoint || !timing.Frequency || last <= first)
                throw std::runtime_error("Invalid glass GPU timestamp interval");
            return {last - first, timing.Frequency};
        }

    private:
        ComPtr<ID3D11DeviceContext> context;
        ComPtr<ID3D11Query> disjoint, start, finish;
    };

    Cards::BackdropFrame MakeFrame(ID2D1DeviceContext* context, RECT bounds, uint32_t seed)
    {
        const UINT width = bounds.right - bounds.left, height = bounds.bottom - bounds.top;
        std::vector<uint32_t> pixels(width * height);
        for (UINT i = 0; i < pixels.size(); ++i)
            pixels[i] = 0xff000000u | (((i + seed) * 2654435761u) & 0xffffffu);
        Cards::BackdropFrame frame;
        frame.screenBounds = bounds;
        winrt::check_hresult(context->CreateBitmap(D2D1::SizeU(width, height), pixels.data(), width * 4,
            D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96),
            frame.bitmap.GetAddressOf()));
        return frame;
    }
}

void MeasureCardGlass(const wchar_t* outputPath)
{
    using namespace Cards;
    Runtime runtime;
    winrt::check_hresult(runtime.Initialize());
    Graphics graphics;
    auto compositor = winrt::Windows::UI::Composition::Compositor();
    std::wstring error;
    auto device = graphics.CreateGraphicsDevice(compositor, error);
    if (!device) throw std::runtime_error("Glass benchmark composition device unavailable");

    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIAdapter1> adapter1;
    DXGI_ADAPTER_DESC1 desc{};
    winrt::check_hresult(graphics.DxgiDevice()->GetAdapter(adapter.GetAddressOf()));
    winrt::check_hresult(adapter.As(&adapter1));
    winrt::check_hresult(adapter1->GetDesc1(&desc));
    if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)
        throw std::runtime_error("Glass GPU benchmark requires a hardware adapter");
    GpuTimer timer(graphics.DxgiDevice());

    constexpr int batchSize = 16, batches = 9, cachePolls = 10000;
    std::ostringstream json;
    json.imbue(std::locale::classic());
    json << std::fixed << std::setprecision(6)
        << "{\"schemaVersion\":1,\"sequence\":\"card-glass-v1\",\"offscreen\":true,\"dark\":true"
        << ",\"vendorId\":" << desc.VendorId << ",\"deviceId\":" << desc.DeviceId
        << ",\"warmupFrames\":" << batchSize << ",\"framesPerBatch\":" << batchSize
        << ",\"cachePolls\":" << cachePolls << ",\"scenarios\":[";
    bool first = true;
    for (const int scale : {1, 2})
    {
        // Fix the traffic card and source extents independently of production
        // layout and sampling optimizations so both revisions see the same pixels.
        const int width = 384 * scale, height = 284 * scale, margin = 160 * scale;
        const RECT card{0, 0, width, height};
        const RECT source{-margin, -margin, width + margin, height + margin};
        BackdropFrame frames[]{MakeFrame(graphics.ResourceContext(), source, 0),
            MakeFrame(graphics.ResourceContext(), source, 7919)};
        for (const int blur : {0, 35, 100})
        {
            LiquidGlassBrush glass;
            if (!glass.Update(compositor, static_cast<float>(width),
                static_cast<float>(height), static_cast<float>(scale), {MaterialKind::LiquidGlass, blur / 100.}, true))
                throw std::runtime_error("Configure glass benchmark");
            if (!first) json << ',';
            first = false;
            json << "{\"dpiPercent\":" << scale * 100 << ",\"blurPercent\":" << blur
                << ",\"widthPx\":" << width << ",\"heightPx\":" << height
                << ",\"marginPx\":" << margin << ",\"batches\":[";

            uint64_t serial = 0;
            // Drain the warm-up batch and every measured batch before reusing
            // queries. Neither source creation nor GPU waits enter CPU timings.
            for (int batch = 0; batch <= batches; ++batch)
            {
                const auto before = glass.RenderedFrames();
                timer.Begin();
                const auto start = Clock::now();
                for (int i = 0; i < batchSize; ++i)
                {
                    auto& frame = frames[serial % 2];
                    frame.serial = ++serial;
                    if (!glass.RenderBackdrop(graphics, compositor, device, frame, card)) break;
                }
                const std::chrono::duration<double, std::milli> submit = Clock::now() - start;
                const auto gpu = timer.End();
                if (glass.RenderedFrames() - before != batchSize || !glass.LiveActive() || !glass.Scene())
                    throw std::runtime_error("Glass batch did not render every frame");
                if (!batch) continue;
                if (batch > 1) json << ',';
                json << "{\"cpuSubmitMs\":" << submit.count() << ",\"gpuTicks\":" << gpu.ticks
                    << ",\"gpuFrequencyHz\":" << gpu.frequency << ",\"gpuMs\":" << 1000. * gpu.ticks / gpu.frequency << '}';
            }

            const auto before = glass.RenderedFrames();
            const auto start = Clock::now();
            const auto& cached = frames[(serial - 1) % 2];
            for (int i = 0; i < cachePolls; ++i)
                if (!glass.RenderBackdrop(graphics, compositor, device, cached, card))
                    throw std::runtime_error("Reuse glass scene");
            const std::chrono::duration<double, std::milli> cache = Clock::now() - start;
            if (glass.RenderedFrames() != before) throw std::runtime_error("Glass cache unexpectedly redrew");
            json << "],\"cacheSubmitMs\":" << cache.count() << '}';
        }
    }
    std::ofstream output(std::filesystem::path(outputPath), std::ios::binary | std::ios::trunc);
    output.exceptions(std::ios::failbit | std::ios::badbit);
    output << json.str() << "]}\n";
    output.close();
}
