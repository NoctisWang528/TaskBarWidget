#include "CardPch.h"
#include "TrafficCalendarFixture.h"
#include "CardWindow.h"
#include "CardDraw.h"
#include "CardMaterial.h"
#include "CardBackdropCapture.h"
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "windowsapp.lib")

namespace
{
    using namespace winrt::Windows::Graphics;
    using Microsoft::WRL::ComPtr;
    void RequireIsolation(bool condition, const char* message)
    {
        if (!condition) throw std::runtime_error(message);
    }

    void TestBackdropWait()
    {
        using Cards::BackdropDetail::FrameWait;
        using Action = FrameWait::Action;
        constexpr FrameWait initial{0}, expansion{100, true}, restarted{350};
        // No samples, one settling frame, in-flight uploads and a static published
        // frame have different deadlines. No sleeps or real capture are needed.
        static_assert(initial.Check(2999, false, {}) == Action::None);
        static_assert(initial.Check(3000, false, {}) == Action::Timeout);
        static_assert(expansion.Check(349, false, {}) == Action::None);
        static_assert(expansion.Check(350, false, {}) == Action::Restart);
        static_assert(restarted.Check(600, false, {}) == Action::None);
        static_assert(restarted.Check(3350, false, {}) == Action::Timeout);
        static_assert(expansion.Check(350, false, 200) == Action::None);
        static_assert(expansion.Check(3100, false, 200) == Action::Timeout);
        static_assert(initial.Check(4999, true, 2000) == Action::None);
        static_assert(initial.Check(5000, true, 2000) == Action::Timeout);
        static_assert(initial.Check(60000, true, {}) == Action::None);

        // Null arguments fail before WinRT, output enumeration or device creation.
        Cards::DesktopBackdrop invalid;
        RequireIsolation(!invalid.Start(nullptr, nullptr, nullptr, {}) && invalid.LastResult() == E_INVALIDARG,
            "reject invalid capture arguments");
        invalid.Stop();
        invalid.ReleaseResources();
        RequireIsolation(!invalid.Running() && !invalid.ResourcesRetained() && !invalid.Frame().bitmap &&
            !invalid.Settling() && !invalid.SessionExclusion() && !invalid.Poll() &&
            invalid.LastResult() == E_INVALIDARG, "failed startup keeps no capture state after repeated cleanup");
    }

    // No capture item, window or output. Both copy paths use a synthetic BGRA
    // texture on the fixture device, with CPU coordinates as an independent oracle.
    void TestBackdropCopies(Cards::Graphics& graphics)
    {
        using Cards::BackdropDetail::PlanCopy;
        constexpr auto upright = DXGI_MODE_ROTATION_IDENTITY;
        constexpr RECT monitor4k{-3840, -240, 0, 1920};
        const auto cropped4k = PlanCopy(monitor4k, {-960, 840, -192, 1920}, {}, upright, 3840, 2160);
        RequireIsolation(cropped4k.cropped && cropped4k.Width() == 768 && cropped4k.Height() == 1080 &&
            cropped4k.Width() * cropped4k.Height() * 10 == 3840 * 2160, "4K sample should copy 10% of source pixels");

        constexpr RECT monitor{-215, -64, -88, 7};
        constexpr UINT width = 127, height = 71;
        constexpr RECT initial{-196, -51, -137, -20};
        const auto first = PlanCopy(monitor, initial, {}, upright, width, height);
        const auto inside = PlanCopy(monitor, {-190, -50, -145, -25}, first.screenBounds, upright, width, height);
        RequireIsolation(EqualRect(&initial, &first.screenBounds) && EqualRect(&initial, &inside.screenBounds),
            "a contained sample must not shrink the live copy");
        const auto moved = PlanCopy(monitor, {-180, -40, -72, 14}, first.screenBounds, upright, width, height);
        constexpr RECT expanded{-196, -51, -88, 7};
        RequireIsolation(EqualRect(&expanded, &moved.screenBounds), "move must union samples and clip to the monitor");
        const auto restarted = PlanCopy(monitor, initial, moved.screenBounds, upright, width, height);
        RequireIsolation(EqualRect(&restarted.screenBounds, &expanded), "internal restart keeps the expanded union");
        const auto clipped = PlanCopy(monitor, {-300, -100, -190, -40}, {}, upright, width, height);
        RequireIsolation(clipped.box.left == 0 && clipped.box.top == 0 && clipped.Width() == 25 &&
            clipped.Height() == 24, "clip negative desktop coordinates before computing the source box");
        for (auto rotation : {DXGI_MODE_ROTATION_ROTATE90, DXGI_MODE_ROTATION_ROTATE270})
        {
            const auto rotated = PlanCopy(monitor, initial, {}, rotation, height, width);
            RequireIsolation(!rotated.cropped && rotated.Width() == height && rotated.Height() == width &&
                EqualRect(&monitor, &rotated.screenBounds), "quarter turns keep the full unrotated texture");
        }
        RequireIsolation(!PlanCopy(monitor, initial, {}, DXGI_MODE_ROTATION_ROTATE180, width, height).cropped &&
            !PlanCopy(monitor, initial, {}, upright, width + 1, height).cropped &&
            !PlanCopy(monitor, {}, {}, upright, width, height).cropped &&
            !PlanCopy(monitor, {0, 0, 1, 1}, {}, upright, width, height).cropped,
            "rotation, size mismatch or missing intersection must keep the full source");

        ComPtr<ID3D11Device> device;
        winrt::check_hresult(graphics.DxgiDevice()->QueryInterface(IID_PPV_ARGS(device.GetAddressOf())));
        ComPtr<ID3D11DeviceContext> context;
        device->GetImmediateContext(context.GetAddressOf());
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width; desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        std::vector<uint32_t> pixels(width * height);
        for (UINT i = 0; i < pixels.size(); ++i) pixels[i] = 0xff000000u | i;
        const D3D11_SUBRESOURCE_DATA data{pixels.data(), width * 4, 0};
        ComPtr<ID3D11Texture2D> source;
        winrt::check_hresult(device->CreateTexture2D(&desc, &data, source.GetAddressOf()));
        for (const auto& region : {first, moved, clipped})
        {
            const auto& r = region.screenBounds;
            RequireIsolation(region.cropped && r.left >= monitor.left && r.top >= monitor.top &&
                r.right <= monitor.right && r.bottom <= monitor.bottom && !IsRectEmpty(&r) &&
                region.Width() == UINT(r.right - r.left) && region.Height() == UINT(r.bottom - r.top) &&
                region.box.right <= width && region.box.bottom <= height, "bounded one-to-one source box");
            auto target = desc;
            target.Width = region.Width(); target.Height = region.Height();
            ComPtr<ID3D11Texture2D> owned, staging[2];
            winrt::check_hresult(device->CreateTexture2D(&target, nullptr, owned.GetAddressOf()));
            target.Usage = D3D11_USAGE_STAGING;
            target.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            target.BindFlags = 0;
            for (auto& slot : staging)
                winrt::check_hresult(device->CreateTexture2D(&target, nullptr, slot.GetAddressOf()));
            region.CopyTo(context.Get(), owned.Get(), source.Get());
            context->CopyResource(staging[0].Get(), owned.Get());
            region.CopyTo(context.Get(), staging[1].Get(), source.Get());
            for (auto& slot : staging)
            {
                D3D11_MAPPED_SUBRESOURCE mapped{};
                winrt::check_hresult(context->Map(slot.Get(), 0, D3D11_MAP_READ, 0, &mapped));
                const auto* origin = pixels.data() + (r.top - monitor.top) * width + (r.left - monitor.left);
                bool match = mapped.pData && mapped.RowPitch >= target.Width * 4;
                for (UINT y = 0; match && y < target.Height; ++y)
                    match = std::memcmp(static_cast<const BYTE*>(mapped.pData) + y * mapped.RowPitch,
                        origin + y * width, target.Width * 4) == 0;
                context->Unmap(slot.Get(), 0);
                RequireIsolation(match, "owned and direct staging copies must match every CPU sample byte");
            }
        }
    }

    template<class Predicate> void WaitIsolation(Predicate ready, const char* failure)
    {
        const auto deadline = GetTickCount64() + 3000;
        while (!ready())
        {
            RequireIsolation(GetTickCount64() < deadline, failure);
            MSG message{};
            while (GetTickCount64() < deadline && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
            { TranslateMessage(&message); DispatchMessageW(&message); }
            Sleep(5);
        }
    }

    struct CaptureIsolation
    {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice captureDevice{ nullptr };

        CaptureIsolation() try
        {
            RequireIsolation(Capture::GraphicsCaptureSession::IsSupported(),
                "UNSUPPORTED surface isolation: Windows Graphics Capture unavailable");
            winrt::check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
                device.GetAddressOf(), nullptr, context.GetAddressOf()));
            ComPtr<IDXGIDevice> dxgi;
            winrt::check_hresult(device.As(&dxgi));
            winrt::com_ptr<IInspectable> projected;
            winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(), projected.put()));
            captureDevice = projected.as<winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice>();
        }
        catch (winrt::hresult_error const& error)
        {
            throw std::runtime_error("UNSUPPORTED surface isolation capture setup: " + winrt::to_string(error.message()));
        }

        std::vector<uint8_t> Pixels(Cards::CardWindow& card,
            winrt::Windows::UI::Composition::Compositor const& compositor)
        { return Pixels(card.Handle(), compositor); }

        std::vector<uint8_t> Pixels(HWND window,
            winrt::Windows::UI::Composition::Compositor const& compositor) try
        {
            DWORD process{};
            GetWindowThreadProcessId(window, &process);
            RECT bounds{};
            GetWindowRect(window, &bounds);
            RequireIsolation(process == GetCurrentProcessId() && IsWindowVisible(window) &&
                bounds.right < GetSystemMetrics(SM_XVIRTUALSCREEN) &&
                bounds.bottom < GetSystemMetrics(SM_YVIRTUALSCREEN),
                "surface isolation may capture only its own visible offscreen diagnostic HWND");
            auto commit = compositor.RequestCommitAsync();
            WaitIsolation([&] { return commit.Status() != winrt::Windows::Foundation::AsyncStatus::Started; },
                "UNSUPPORTED surface isolation: composition commit timed out");
            commit.GetResults();
            auto factory = winrt::get_activation_factory<Capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
            Capture::GraphicsCaptureItem item{ nullptr };
            winrt::check_hresult(factory->CreateForWindow(window,
                winrt::guid_of<Capture::GraphicsCaptureItem>(), winrt::put_abi(item)));
            const auto size = item.Size();
            if (size.Width != bounds.right - bounds.left || size.Height != bounds.bottom - bounds.top)
                throw std::runtime_error("UNSUPPORTED surface isolation: capture " +
                    std::to_string(size.Width) + "x" + std::to_string(size.Height) + " differs from diagnostic HWND " +
                    std::to_string(bounds.right - bounds.left) + "x" + std::to_string(bounds.bottom - bounds.top) +
                    " at DPI " + std::to_string(GetDpiForWindow(window)));
            // A fresh session after each commit cannot reuse a frame queued before the mutation.
            struct Resources
            {
                Capture::Direct3D11CaptureFramePool pool{ nullptr };
                Capture::GraphicsCaptureSession session{ nullptr };
                ~Resources() { try { if (session) session.Close(); if (pool) pool.Close(); } catch (...) {} }
            } resources;
            resources.pool = Capture::Direct3D11CaptureFramePool::CreateFreeThreaded(captureDevice,
                winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
            resources.session = resources.pool.CreateCaptureSession(item);
            resources.session.IsCursorCaptureEnabled(false);
            resources.session.StartCapture();
            Capture::Direct3D11CaptureFrame frame{ nullptr };
            WaitIsolation([&] { frame = resources.pool.TryGetNextFrame(); return bool(frame); },
                "UNSUPPORTED surface isolation: offscreen HWND produced no capture frame");
            RequireIsolation(frame.ContentSize().Width == size.Width && frame.ContentSize().Height == size.Height,
                "UNSUPPORTED surface isolation: captured content was resized or clipped");
            ComPtr<ID3D11Texture2D> texture;
            winrt::check_hresult(frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>()
                ->GetInterface(IID_PPV_ARGS(texture.GetAddressOf())));
            D3D11_TEXTURE2D_DESC description{};
            texture->GetDesc(&description);
            RequireIsolation(description.Width >= UINT(size.Width) && description.Height >= UINT(size.Height) &&
                description.Format == DXGI_FORMAT_B8G8R8A8_UNORM,
                "UNSUPPORTED surface isolation: unexpected capture texture");
            description.Usage = D3D11_USAGE_STAGING;
            description.BindFlags = description.MiscFlags = 0;
            description.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            ComPtr<ID3D11Texture2D> staging;
            winrt::check_hresult(device->CreateTexture2D(&description, nullptr, staging.GetAddressOf()));
            context->CopyResource(staging.Get(), texture.Get());
            // Exclude window edges/capture decorations; compare the complete content interior.
            constexpr int inset = 12;
            RequireIsolation(size.Width > 2 * inset && size.Height > 2 * inset, "capture interior is empty");
            std::vector<uint8_t> pixels(size_t(size.Width - 2 * inset) * (size.Height - 2 * inset) * 4);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            winrt::check_hresult(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
            const size_t row = size_t(size.Width - 2 * inset) * 4;
            for (int y = inset; y < size.Height - inset; ++y)
                std::memcpy(pixels.data() + (y - inset) * row,
                    static_cast<uint8_t*>(mapped.pData) + y * mapped.RowPitch + inset * 4, row);
            context->Unmap(staging.Get(), 0);
            frame.Close();
            size_t visible = 0, bright = 0;
            for (size_t i = 0; i < pixels.size(); i += 4)
            {
                if (pixels[i + 3] && pixels[i] + pixels[i + 1] + pixels[i + 2] > 30) ++visible;
                if (pixels[i] + pixels[i + 1] + pixels[i + 2] > 420) ++bright;
            }
            RequireIsolation(visible > 1000 && bright > 100,
                "UNSUPPORTED surface isolation: blank/offscreen capture lacks meaningful painted content");
            return pixels;
        }
        catch (winrt::hresult_error const& error)
        {
            throw std::runtime_error("UNSUPPORTED surface isolation capture/commit/readback: " +
                winrt::to_string(error.message()));
        }
    };

    size_t ChangedPixels(const std::vector<uint8_t>& a, const std::vector<uint8_t>& b)
    {
        RequireIsolation(a.size() == b.size(), "surface isolation capture size changed");
        size_t changed = 0;
        for (size_t i = 0; i < a.size(); i += 4)
            if (std::memcmp(a.data() + i, b.data() + i, 4)) ++changed;
        return changed;
    }

    void SavePagePreview(Cards::CardWindow& card, const std::vector<uint8_t>& pixels, const wchar_t* name)
    {
        const auto bounds = card.Bounds();
        const LONG width = bounds.right - bounds.left - 24, height = bounds.bottom - bounds.top - 24;
        const auto folder = std::filesystem::current_path().parent_path().parent_path() / L"previews" /
            (L"paging-" + std::filesystem::current_path().filename().wstring());
        std::filesystem::create_directories(folder);
        BITMAPFILEHEADER file{};
        file.bfType = 0x4D42; file.bfOffBits = sizeof(file) + sizeof(BITMAPINFOHEADER);
        file.bfSize = file.bfOffBits + static_cast<DWORD>(pixels.size());
        BITMAPINFOHEADER info{};
        info.biSize = sizeof(info); info.biWidth = width; info.biHeight = -height;
        info.biPlanes = 1; info.biBitCount = 32; info.biCompression = BI_RGB;
        std::ofstream output(folder / name, std::ios::binary);
        output.write(reinterpret_cast<const char*>(&file), sizeof(file));
        output.write(reinterpret_cast<const char*>(&info), sizeof(info));
        output.write(reinterpret_cast<const char*>(pixels.data()), pixels.size());
        RequireIsolation(bool(output), "save committed page preview");
    }

    struct IsolationServices : Cards::CardHostServices
    {
        HRESULT failure{ S_OK };
        void OnRequest(const std::wstring&, const std::wstring&) override {}
        void OnHideCards(const std::wstring&) override {}
        void OnOpenSettings() override {}
        void OnLayoutInvalidated() override {}
        void OnGraphicsFailure(HRESULT result) override { if (FAILED(result)) failure = result; }
    };
}

// Verify actual committed Composition pixels using ONLY a synthetic backdrop in
// an offscreen diagnostic HWND. This does not read or capture the user's desktop.
void TestLiquidGlassRendering(Cards::Graphics& graphics,
    winrt::Windows::UI::Composition::Compositor const& compositor,
    winrt::Windows::UI::Composition::CompositionGraphicsDevice const& device)
{
    using namespace winrt::Windows::UI::Composition;
    constexpr int width = 440, height = 290, cardWidth = 384, cardHeight = 234;
    WNDCLASSW wc{};
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpfnWndProc = DefWindowProcW;
    wc.lpszClassName = L"TaskBarWidgetsGlassRenderProbe";
    RegisterClassW(&wc);
    struct WindowLifetime
    {
        HWND value{};
        ~WindowLifetime() { if (value) DestroyWindow(value); }
    } window;
    window.value = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP,
        wc.lpszClassName, L"", WS_POPUP, GetSystemMetrics(SM_XVIRTUALSCREEN) - 1000,
        GetSystemMetrics(SM_YVIRTUALSCREEN) - 1000, width, height, nullptr, nullptr, wc.hInstance, nullptr);
    RequireIsolation(window.value != nullptr, "glass rendering diagnostic HWND");
    const auto desktop = compositor.as<ABI::Windows::UI::Composition::Desktop::ICompositorDesktopInterop>();
    winrt::com_ptr<::IUnknown> created;
    winrt::check_hresult(desktop->CreateDesktopWindowTarget(window.value, TRUE,
        reinterpret_cast<ABI::Windows::UI::Composition::Desktop::IDesktopWindowTarget**>(created.put())));
    auto target = created.as<winrt::Windows::UI::Composition::Desktop::DesktopWindowTarget>();
    auto root = compositor.CreateContainerVisual();
    root.Size({width, height});
    target.Root(root);
    Cards::DrawingSurface background;
    background.Ensure(device, width, height);
    auto paintBackground = [&](bool alternate)
    {
        Cards::DrawScope draw(background);
        RequireIsolation(bool(draw), "glass fixture background BeginDraw");
        draw->Clear(D2D1::ColorF(.9f, .9f, .9f));
        for (int x = 0; x < width; x += 8)
        {
            const bool stripe = (x / 8) % 2 != 0;
            auto color = graphics.Brush(draw.Get(), alternate ? Cards::Color{.55f, .95f, .55f, 1}
                : stripe ? Cards::Color{.08f, .28f, .92f, 1} : Cards::Color{.98f, .68f, .12f, 1});
            draw->FillRectangle(D2D1::RectF(static_cast<float>(x), 0, static_cast<float>(x + 8), height), color.Get());
        }
    };
    paintBackground(false);
    auto backdrop = compositor.CreateSpriteVisual();
    backdrop.Size({width, height});
    backdrop.Brush(compositor.CreateSurfaceBrush(background.Handle()));
    root.Children().InsertAtTop(backdrop);
    auto glass = compositor.CreateContainerVisual();
    glass.Size({cardWidth, cardHeight}); glass.Offset({28, 28, 0});
    auto corner = compositor.CreateRoundedRectangleGeometry();
    corner.Size({cardWidth, cardHeight}); corner.CornerRadius({Cards::Layout::CornerRadius, Cards::Layout::CornerRadius});
    glass.Clip(compositor.CreateGeometricClip(corner));
    root.Children().InsertAtTop(glass);
    Cards::LiquidGlassBrush material;
    CaptureIsolation capture;
    ShowWindow(window.value, SW_SHOWNOACTIVATE);
    std::array<std::vector<uint8_t>, 6> frames;
    int index = 0;
    for (bool dark : {false, true})
        for (double amount : {0., .35, 1.})
        {
            if (!material.Update(compositor, cardWidth, cardHeight, 1,
                {Cards::MaterialKind::LiquidGlass, amount}, dark))
                winrt::throw_hresult(material.LastResult());
            if (glass.Children().Count() == 0) glass.Children().InsertAtTop(material.Visual());
            frames[index++] = capture.Pixels(window.value, compositor);
        }
    auto variation = [](const std::vector<uint8_t>& frame)
    {
        double sum = 0;
        // Interior, away from rounded bands and rim; no text is present.
        for (int y = 65; y < 190; ++y)
            for (int x = 65; x < 330; ++x)
            {
                const auto i = (y * (width - 24) + x) * 4;
                sum += std::abs(int(frame[i]) - int(frame[i - 4]));
            }
        return sum;
    };
    RequireIsolation(variation(frames[0]) > 10000 && variation(frames[2]) < variation(frames[0]) * .25,
        "glass transparent endpoint retains sharp backdrop and blur endpoint filters it");
    RequireIsolation(variation(frames[3]) > 10000 && variation(frames[5]) < variation(frames[3]) * .25,
        "dark glass endpoint has real adjustable blur");
    RequireIsolation(ChangedPixels(frames[0], frames[3]) > 20000, "glass theme changes committed tint");
    paintBackground(true);
    auto changed = capture.Pixels(window.value, compositor);
    int changedInterior = 0;
    for (int y = 65; y < 190; ++y)
        for (int x = 65; x < 330; ++x)
        {
            const auto i = (y * (width - 24) + x) * 4;
            if (std::abs(int(frames[5][i + 1]) - int(changed[i + 1])) > 8) ++changedInterior;
        }
    RequireIsolation(changedInterior > 20000, "glass interior follows live background without repainting material");

    // Isolate geometry from tint/blur: the old tiny centered rim passed the
    // interior blur checks above. Compare rim on/off over a uniform background.
    const auto fallback = material.Visual().Children().First();
    RequireIsolation(fallback.MoveNext(), "fallback shape layer");
    const auto rim = fallback.Current().as<winrt::Windows::UI::Composition::ShapeVisual>().Shapes()
        .GetAt(0).as<winrt::Windows::UI::Composition::CompositionSpriteShape>();
    const auto thickness = rim.StrokeThickness();
    rim.StrokeThickness(0);
    const auto withoutRim = capture.Pixels(window.value, compositor);
    rim.StrokeThickness(thickness);
    const auto withRim = capture.Pixels(window.value, compositor);
    const auto different = [](const auto& a, const auto& b, int x, int y)
    {
        const auto offset = (y * (width - 24) + x) * 4;
        return std::abs(int(a[offset]) - int(b[offset])) +
            std::abs(int(a[offset + 1]) - int(b[offset + 1])) +
            std::abs(int(a[offset + 2]) - int(b[offset + 2])) > 6;
    };
    // Capture helper removes 12 pixels from each HWND edge: card origin is 16,16.
    std::array<int, 4> edgeChanges{};
    for (int x = 40; x < 376; ++x)
        for (int d = 0; d < 3; ++d)
        {
            edgeChanges[0] += different(withRim, withoutRim, x, 16 + d);
            edgeChanges[1] += different(withRim, withoutRim, x, 16 + cardHeight - 1 - d);
        }
    for (int y = 40; y < 226; ++y)
        for (int d = 0; d < 3; ++d)
        {
            edgeChanges[2] += different(withRim, withoutRim, 16 + d, y);
            edgeChanges[3] += different(withRim, withoutRim, 16 + cardWidth - 1 - d, y);
        }
    RequireIsolation(std::all_of(edgeChanges.begin(), edgeChanges.end(), [](int count) { return count > 80; }),
        "rim must reach all four full-card edges, not form a small centered box");
    int centerRim = 0;
    for (int y = 105; y < 160; ++y)
        for (int x = 175; x < 240; ++x) centerRim += different(withRim, withoutRim, x, y);
    RequireIsolation(centerRim < 8, "rim must not leave a source-size artifact in the center");

    // A compact six-panel visual review, with clear / default / blurred columns
    // and light / dark rows, is saved beside the other isolated probe artifacts.
    constexpr UINT tileW = width - 24, tileH = height - 24, outputW = tileW * 3, outputH = tileH * 2;
    std::vector<uint8_t> montage(static_cast<size_t>(outputW) * outputH * 4);
    for (int tile = 0; tile < 6; ++tile)
        for (UINT y = 0; y < tileH; ++y)
            std::memcpy(montage.data() + ((tile / 3 * tileH + y) * outputW + tile % 3 * tileW) * 4,
                frames[tile].data() + y * tileW * 4, tileW * 4);
    Microsoft::WRL::ComPtr<IWICStream> stream;
    Microsoft::WRL::ComPtr<IWICBitmapEncoder> encoder;
    Microsoft::WRL::ComPtr<IWICBitmapFrameEncode> frame;
    winrt::check_hresult(graphics.Wic()->CreateStream(&stream));
    const auto file = std::filesystem::current_path() / L"liquid-glass-preview.png";
    winrt::check_hresult(stream->InitializeFromFilename(file.c_str(), GENERIC_WRITE));
    winrt::check_hresult(graphics.Wic()->CreateEncoder(GUID_ContainerFormatPng, nullptr, &encoder));
    winrt::check_hresult(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache));
    winrt::check_hresult(encoder->CreateNewFrame(&frame, nullptr));
    winrt::check_hresult(frame->Initialize(nullptr));
    winrt::check_hresult(frame->SetSize(outputW, outputH));
    WICPixelFormatGUID format = GUID_WICPixelFormat32bppBGRA;
    winrt::check_hresult(frame->SetPixelFormat(&format));
    winrt::check_hresult(frame->WritePixels(outputH, outputW * 4, static_cast<UINT>(montage.size()), montage.data()));
    winrt::check_hresult(frame->Commit()); winrt::check_hresult(encoder->Commit());
    std::cout << "Liquid glass real Composition pixels: clear/default/blur, light/dark, live source verified.\n";
}

// Call on the initialized card STA, before other diagnostic cards are created.
// Requires Windows 10 1903+ WGC HWND interop, a hardware D3D11 device and working
// offscreen HWND capture. Unsupported/blank capture throws; it never counts as a pass.
void TestCardSurfaceIsolation(Cards::Graphics& graphics,
    winrt::Windows::UI::Composition::Compositor const& compositor,
    winrt::Windows::UI::Composition::CompositionGraphicsDevice const& device)
{
    TestBackdropWait();
    TestBackdropCopies(graphics);
    CaptureIsolation capture;
    IsolationServices services;
    Cards::CardEnvironment environment;
    environment.graphics = &graphics; environment.compositor = compositor; environment.device = device;
    environment.reducedMotion = true; // Immediate hover, while keeping the normal-color glow path.
    environment.mica.tint = environment.mica.darkTint = 1;
    environment.mica.luminosity = environment.mica.darkLuminosity = 0;
    Cards::CardWindow traffic(Cards::Kind::Traffic, services), media(Cards::Kind::Media, services),
        peripheral(Cards::Kind::PeripheralBattery, services);
    RequireIsolation(traffic.Create(environment, GetModuleHandleW(nullptr)) &&
        media.Create(environment, GetModuleHandleW(nullptr)) && peripheral.Create(environment, GetModuleHandleW(nullptr)), "create isolation diagnostic cards");
    const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 1000;
    const LONG y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 1000;
    traffic.Place({x, y, x + 384, y + 284}, 1);
    media.Place({x + 400, y, x + 784, y + 248}, 1);
    peripheral.Place({x, y - 320, x + 384, y - 320 + static_cast<LONG>(Cards::Layout::HeightPeripheralCompact)}, 1);
    traffic.Show(false); media.Show(false); peripheral.Show(false); // SW_SHOWNOACTIVATE; no host, hooks, picker or user HWND.
    const auto emptyTraffic = capture.Pixels(traffic, compositor);
    const auto emptyMedia = capture.Pixels(media, compositor);
    const auto emptyPeripheral = capture.Pixels(peripheral, compositor);
    Cards::Snapshot snapshot;
    snapshot.media.title = L"SURFACE ISOLATION MEDIA";
    snapshot.media.artist = L"Synthetic artist";
    snapshot.media.source = L"Diagnostic player";
    snapshot.media.canPlayPause = true;
    // Static playback/lyrics: only explicit revisions below repaint media. A timer
    // could repair corruption before capture, hiding traffic-to-media contamination.
    snapshot.traffic = Cards::Tests::TrafficCalendar();
    snapshot.peripheralBattery.revision = 1;
    for (int i = 0; i < 5; ++i)
    {
        Cards::PeripheralDevice device;
        device.id = L"isolated-" + std::to_wstring(i); device.name = L"Synthetic peripheral " + std::to_wstring(i);
        device.kind = L"mouse"; device.state = L"online"; device.canRead = device.showInCard = true;
        device.batteries.push_back({L"main", 70, L"", false, false});
        snapshot.peripheralBattery.devices.push_back(std::move(device));
    }
    traffic.SetSnapshot(snapshot); media.SetSnapshot(snapshot); peripheral.SetSnapshot(snapshot);
    auto trafficPixels = capture.Pixels(traffic, compositor);
    auto mediaPixels = capture.Pixels(media, compositor);
    auto peripheralPixels = capture.Pixels(peripheral, compositor);
    RequireIsolation(ChangedPixels(emptyTraffic, trafficPixels) > 128 && ChangedPixels(emptyMedia, mediaPixels) > 128 &&
        ChangedPixels(emptyPeripheral, peripheralPixels) > 128,
        "UNSUPPORTED surface isolation: capture did not observe synthetic card content");
    RequireIsolation(ChangedPixels(trafficPixels, capture.Pixels(traffic, compositor)) == 0 &&
        ChangedPixels(mediaPixels, capture.Pixels(media, compositor)) == 0, "isolation baseline is not stable");
    int nonzeroOffsets = 0;
    for (int round = 0; round < 6; ++round)
    {
        // Real shared-device surface allocations/commits, never standalone D2D targets.
        std::vector<std::unique_ptr<Cards::DrawingSurface>> churn;
        for (int i = 0; i < 8; ++i)
        {
            auto surface = std::make_unique<Cards::DrawingSurface>();
            surface->Ensure(device, 320 + i * 13, 190 + round * 7);
            { Cards::DrawScope draw(*surface);
              RequireIsolation(bool(draw), "BeginDraw isolation allocation churn");
              nonzeroOffsets += draw.offset.x != 0 || draw.offset.y != 0;
              draw->Clear(D2D1::ColorF(0.1f, 0.2f, 0.3f, 1)); }
            RequireIsolation(SUCCEEDED(surface->LastResult()), "EndDraw isolation allocation churn");
            churn.push_back(std::move(surface));
        }
        snapshot.media.revision = round;
        // Mutate visible glyphs even when the metadata column trims the end of a long title.
        snapshot.media.title = round % 2 ? L"A - SURFACE ISOLATION MEDIA" : L"B - SURFACE ISOLATION MEDIA";
        media.SetSnapshot(snapshot);
        RequireIsolation(ChangedPixels(trafficPixels, capture.Pixels(traffic, compositor)) == 0,
            "ISOLATION FAILURE: media update changed committed traffic pixels");
        const auto updatedMedia = capture.Pixels(media, compositor);
        RequireIsolation(ChangedPixels(mediaPixels, updatedMedia) > 4, "capture missed explicit media mutation");
        mediaPixels = updatedMedia;
        RequireIsolation(ChangedPixels(peripheralPixels, capture.Pixels(peripheral, compositor)) == 0,
            "ISOLATION FAILURE: media mutation changed committed peripheral pixels");
        const auto* cell = traffic.Regions().Find(snapshot.traffic.CellId(snapshot.traffic.days.at(round)));
        RequireIsolation(cell && cell->enabled, "synthetic heatmap cell missing");
        const auto bounds = cell->bounds;
        traffic.OnPointer(WM_MOUSEMOVE, {x + (bounds.left + bounds.right) / 2,
            y + (bounds.top + bounds.bottom) / 2}, false);
        TRACKMOUSEEVENT cancel{sizeof(cancel), TME_CANCEL | TME_LEAVE, traffic.Handle(), 0};
        TrackMouseEvent(&cancel);
        snapshot.traffic.Select(snapshot.traffic.days[round].date);
        ++snapshot.traffic.revision;
        traffic.SetSnapshot(snapshot); // Select without WM_LBUTTONDOWN/SetFocus/SetCapture.
        RequireIsolation(ChangedPixels(mediaPixels, capture.Pixels(media, compositor)) == 0,
            "ISOLATION FAILURE: traffic hover/selection changed committed media pixels");
        const auto updatedTraffic = capture.Pixels(traffic, compositor);
        RequireIsolation(ChangedPixels(trafficPixels, updatedTraffic) > 4, "capture missed traffic interaction");
        trafficPixels = updatedTraffic;
        RequireIsolation(ChangedPixels(peripheralPixels, capture.Pixels(peripheral, compositor)) == 0,
            "ISOLATION FAILURE: traffic interaction changed committed peripheral pixels");
        ++snapshot.peripheralBattery.revision;
        for (auto& peripheralDevice : snapshot.peripheralBattery.devices)
            peripheralDevice.batteries.front().percentage = round % 2 ? 10 : 80;
        peripheral.SetSnapshot(snapshot);
        peripheral.SetPeripheralPage(round % 2);
        RequireIsolation(ChangedPixels(trafficPixels, capture.Pixels(traffic, compositor)) == 0 &&
            ChangedPixels(mediaPixels, capture.Pixels(media, compositor)) == 0,
            "ISOLATION FAILURE: peripheral reading/page changed another committed card");
        const auto updatedPeripheral = capture.Pixels(peripheral, compositor);
        RequireIsolation(ChangedPixels(peripheralPixels, updatedPeripheral) > 4, "capture missed peripheral reading/page mutation");
        peripheralPixels = updatedPeripheral;
        RequireIsolation(SUCCEEDED(services.failure), "diagnostic card reported a graphics failure");
    }
    environment.reducedMotion = false;
    peripheral.ApplyEnvironment(environment);
    peripheral.SetPeripheralPage(0);
    WaitIsolation([&] { return !peripheral.PageTransitionRunning(); }, "initial page transition did not complete");
    const auto beforePage = capture.Pixels(peripheral, compositor);
    peripheral.TurnPage(1);
    RequireIsolation(peripheral.PageTransitionRunning(), "paging did not start a compositor transition");
    WaitIsolation([&] { return !peripheral.PageTransitionRunning(); }, "page transition did not complete");
    const auto afterPage = capture.Pixels(peripheral, compositor);
    RequireIsolation(ChangedPixels(beforePage, afterPage) > 128, "committed page body did not change");
    RequireIsolation(std::memcmp(beforePage.data(), afterPage.data(), size_t(384 - 24) * (44 - 12) * 4) == 0,
        "paging changed stationary header pixels");
    SavePagePreview(peripheral, afterPage, L"peripheral-compact-tail.bmp");
    snapshot.peripheralBattery.mode = L"detailed";
    peripheral.SetSnapshot(snapshot); peripheral.SetPeripheralPage(1);
    peripheral.Place({x, y - 320, x + 384, y - 182}, 1);
    WaitIsolation([&] { return !peripheral.PageTransitionRunning(); }, "tail resize transition did not complete");
    SavePagePreview(peripheral, capture.Pixels(peripheral, compositor), L"peripheral-one-row.bmp");
    std::cout << "Committed paging changes list pixels while retaining the header; isolated previews exported.\n";
    std::cout << "Committed card pixel isolation passed; allocation-churn nonzero offsets=" << nonzeroOffsets
        << " (does not prove the two card surfaces shared an atlas texture).\n";
}
