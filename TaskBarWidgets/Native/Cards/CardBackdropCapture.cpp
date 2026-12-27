#include "CardPch.h"
#include "CardBackdropCapture.h"

#include <limits>
#include <d3d11_4.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <windows.ui.interop.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

namespace Cards
{
    using Microsoft::WRL::ComPtr;
    namespace capture = winrt::Windows::Graphics::Capture;

    bool CaptureExclusion::Enable(HWND value, bool sessionScoped)
    {
        if (value && window == value && sessionOnly == sessionScoped) return true;
        if (!Restore()) return false;
        if (!value) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return false; }
        if (sessionScoped)
        {
            window = value; sessionOnly = true;
            return true;
        }
        // Only our newly created card/menu HWNDs use this owner, and none has
        // another affinity writer. Their initial value is WDA_NONE. The getter
        // documents a layered-window restriction which our Composition HWNDs
        // do not meet; it must not gate the separately supported setter.
        DWORD affinity{WDA_NONE};
        if (!GetWindowDisplayAffinity(value, &affinity)) affinity = WDA_NONE;
        if (affinity != WDA_EXCLUDEFROMCAPTURE && !SetWindowDisplayAffinity(value, WDA_EXCLUDEFROMCAPTURE)) return false;
        window = value; previous = affinity;
        return true;
    }

    bool CaptureExclusion::Restore()
    {
        if (window && !sessionOnly && IsWindow(window) && !SetWindowDisplayAffinity(window, previous)) return false;
        window = nullptr; previous = WDA_NONE; sessionOnly = false;
        return true;
    }

    namespace
    {
        // Public UniversalApiContract 19 ABI, absent from the pinned 26100.0
        // headers. Method order and IID match Windows.Graphics.winmd.
        struct __declspec(uuid("bb91f61b-218a-587d-8580-2701a74c0525")) DisplayCaptureSession : IInspectable
        {
            virtual HRESULT STDMETHODCALLTYPE SetWindowExclusionList(void* windows, uint64_t* iteration) = 0;
            virtual HRESULT STDMETHODCALLTYPE GetWindowExclusionList(void** windows) = 0;
        };

        auto ExclusionList(const std::vector<HWND>& windows)
        {
            // Resolve the public export missing from the pinned SDK import library.
            struct ModuleScope
            {
                HMODULE value{LoadLibraryExW(L"Windows.UI.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)};
                ~ModuleScope() { if (value) FreeLibrary(value); }
            } module;
            winrt::check_bool(module.value != nullptr);
            auto getWindowId = reinterpret_cast<decltype(&GetWindowIdFromWindow)>(
                GetProcAddress(module.value, "GetWindowIdFromWindow"));
            winrt::check_bool(getWindowId != nullptr);
            std::vector<winrt::Windows::UI::WindowId> ids;
            for (HWND window : windows)
            {
                ABI::Windows::UI::WindowId id{};
                winrt::check_hresult(getWindowId(window, &id));
                ids.push_back({id.Value});
            }
            auto list = winrt::single_threaded_vector<winrt::Windows::UI::WindowId>(std::move(ids))
                .as<winrt::Windows::Foundation::Collections::IIterable<winrt::Windows::UI::WindowId>>();
            return list;
        }

        // Permit an 8K monitor, but bound allocations and pitch arithmetic even
        // if a driver reports an unusable mode. Each pixel occupies four bytes.
        constexpr uint64_t MaxPixels = 40000000;

        bool ValidSize(UINT width, UINT height)
        {
            return width && height &&
                width <= D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION &&
                height <= D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION &&
                uint64_t(width) * height <= MaxPixels;
        }

        D2D1_BITMAP_PROPERTIES1 BitmapProperties()
        {
            // The duplicated desktop is opaque; its alpha byte is not a mask.
            return D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
        }

        struct AcquiredFrame
        {
            ComPtr<IDXGIOutputDuplication> duplication;

            explicit AcquiredFrame(IDXGIOutputDuplication* value) : duplication(value) {}
            AcquiredFrame(const AcquiredFrame&) = delete;
            AcquiredFrame& operator=(const AcquiredFrame&) = delete;
            ~AcquiredFrame() { Release(); }

            HRESULT Release()
            {
                if (!duplication) return S_OK;
                const HRESULT result = duplication->ReleaseFrame();
                duplication.Reset();
                return result;
            }
        };

        struct MappedTexture
        {
            ID3D11DeviceContext* context;
            ID3D11Texture2D* texture;
            MappedTexture(ID3D11DeviceContext* value, ID3D11Texture2D* resource)
                : context(value), texture(resource) {}
            MappedTexture(const MappedTexture&) = delete;
            MappedTexture& operator=(const MappedTexture&) = delete;
            ~MappedTexture() { context->Unmap(texture, 0); }
        };

        HRESULT FindOutput(IDXGIFactory1* factory, HMONITOR monitor,
            ComPtr<IDXGIAdapter1>& adapter, ComPtr<IDXGIOutput1>& output, DXGI_OUTPUT_DESC& desc)
        {
            for (UINT adapterIndex = 0; ; ++adapterIndex)
            {
                ComPtr<IDXGIAdapter1> candidate;
                HRESULT result = factory->EnumAdapters1(adapterIndex, candidate.GetAddressOf());
                if (result == DXGI_ERROR_NOT_FOUND) return result;
                if (FAILED(result)) return result;
                for (UINT outputIndex = 0; ; ++outputIndex)
                {
                    ComPtr<IDXGIOutput> candidateOutput;
                    result = candidate->EnumOutputs(outputIndex, candidateOutput.GetAddressOf());
                    if (result == DXGI_ERROR_NOT_FOUND) break;
                    if (FAILED(result)) return result;
                    DXGI_OUTPUT_DESC candidateDesc{};
                    result = candidateOutput->GetDesc(&candidateDesc);
                    if (FAILED(result)) return result;
                    if (candidateDesc.AttachedToDesktop && candidateDesc.Monitor == monitor)
                    {
                        result = candidateOutput.As(&output);
                        if (FAILED(result)) return result;
                        adapter = candidate;
                        desc = candidateDesc;
                        return S_OK;
                    }
                }
            }
        }
    }

    BackdropDetail::CopyRegion BackdropDetail::PlanCopy(RECT monitor, RECT requested, RECT previous,
        DXGI_MODE_ROTATION rotation, UINT sourceWidth, UINT sourceHeight)
    {
        // Rotated duplication textures and non-1:1 surfaces retain the full copy.
        RECT sample{};
        if (rotation != DXGI_MODE_ROTATION_IDENTITY ||
            int64_t(monitor.right) - monitor.left != sourceWidth ||
            int64_t(monitor.bottom) - monitor.top != sourceHeight ||
            !IntersectRect(&sample, &monitor, &requested))
            return {monitor, {0, 0, 0, sourceWidth, sourceHeight, 1}};

        RECT retained{};
        if (IntersectRect(&retained, &monitor, &previous)) UnionRect(&sample, &sample, &retained);
        return {sample, {UINT(sample.left - monitor.left), UINT(sample.top - monitor.top), 0,
            UINT(sample.right - monitor.left), UINT(sample.bottom - monitor.top), 1}, !EqualRect(&sample, &monitor)};
    }

    void BackdropDetail::CopyRegion::CopyTo(ID3D11DeviceContext* context,
        ID3D11Texture2D* destination, ID3D11Texture2D* source) const
    {
        if (cropped) context->CopySubresourceRegion(destination, 0, 0, 0, 0, source, 0, &box);
        else context->CopyResource(destination, source);
    }

    struct DesktopBackdrop::Impl
    {
        struct StagingSlot
        {
            ComPtr<ID3D11Texture2D> texture;
            std::optional<ULONGLONG> submitted;
        };

        ComPtr<ID3D11Device> renderDevice;
        ComPtr<ID2D1DeviceContext> renderContext;
        ComPtr<ID3D11Device> captureDevice;
        ComPtr<ID3D11DeviceContext> captureContext;
        ComPtr<IDXGIOutputDuplication> duplication;
        // Cross-adapter device creation can block for hundreds of milliseconds.
        // Keep only the device (never captured content) across Stop/Start.
        ComPtr<ID3D11Device> cachedOutputDevice;
        ComPtr<ID3D11DeviceContext> cachedOutputContext;
        LUID cachedOutputLuid{};
        // A monitor whose duplication format was rejected goes straight to WGC
        // on later starts; probing DXGI again only delays the entrance.
        HMONITOR duplicationRejected{};
        std::wstring duplicationRejectedStage;
        capture::GraphicsCaptureItem captureItem{nullptr};
        capture::Direct3D11CaptureFramePool framePool{nullptr};
        capture::GraphicsCaptureSession captureSession{nullptr};
        std::chrono::nanoseconds targetFrameInterval{1'000'000'000 / 60};
        bool sessionExclusion{};
        unsigned settlingFrames{};
        int64_t exclusionTime{};
        bool poolSessionExclusion{};
        std::vector<HWND> excludedWindows;
        BackdropDetail::FrameWait wait;
        const wchar_t* stage{L"capture/inactive"};
        std::wstring startupDiagnostic;
        ComPtr<ID3D11Texture2D> ownedTexture;
        ComPtr<ID2D1Bitmap1> bitmap;
        StagingSlot staging[2];
        UINT readSlot{};
        UINT writeSlot{};
        UINT width{}, height{};
        UINT sourceWidth{}, sourceHeight{};
        RECT requestedBounds{};
        BackdropDetail::CopyRegion sample{};
        HMONITOR monitor{};
        RECT bounds{};
        DXGI_MODE_ROTATION rotation{ DXGI_MODE_ROTATION_IDENTITY };
        BackdropFrame frame;
        uint64_t serial{};
        HRESULT lastResult{ S_OK };
        bool crossAdapter{};
        bool resourcesReleased{};

        HRESULT StopSession()
        {
            // No callbacks or outstanding frames: all polling is on this thread.
            // Close the producer before draining frames from its exclusion list.
            frame = {};
            wait = {};
            sample = {};
            settlingFrames = 0; exclusionTime = 0;
            sessionExclusion = false; excludedWindows.clear();
            HRESULT result = S_OK;
            try { if (captureSession) captureSession.Close(); }
            catch (const winrt::hresult_error& error) { result = error.code(); }
            catch (...) { result = E_FAIL; }
            captureSession = nullptr;
            try
            {
                if (framePool)
                    while (auto queued = framePool.TryGetNextFrame()) queued.Close();
            }
            catch (const winrt::hresult_error& error) { result = error.code(); }
            catch (...) { result = E_FAIL; }
            return result;
        }

        void Stop()
        {
            if (!framePool) ReleaseResources(false); // Duplication retains its existing stop policy.
            else if (FAILED(StopSession())) ReleaseResources();
        }

        void InvalidateFrame()
        {
            // A second invalidation before publication must not extend the deadline.
            if (frame.bitmap) wait.since = GetTickCount64();
            frame = {};
        }

        void ResetCopies()
        {
            InvalidateFrame();
            bitmap.Reset();
            ownedTexture.Reset();
            for (auto& slot : staging) slot = {};
            readSlot = writeSlot = width = height = 0;
        }

        void SetSampleBounds(RECT requested)
        {
            if (EqualRect(&requestedBounds, &requested)) return;
            requestedBounds = requested;
            if (!sample.Width()) return; // Plan at first frame, including after restart.
            const auto next = BackdropDetail::PlanCopy(bounds, requested, sample.screenBounds,
                rotation, sourceWidth, sourceHeight);
            if (EqualRect(&next.screenBounds, &sample.screenBounds)) return;

            // Discard both in-flight slots before Poll can upload old coordinates.
            ResetCopies();
            sample = next;
            wait.expanded = true;
        }

        void ReleaseResources(bool notifyHost = true)
        {
            if (notifyHost && (renderDevice || captureDevice || framePool)) resourcesReleased = true;
            StopSession();
            try { if (framePool) framePool.Close(); } catch (...) {}
            framePool = nullptr; captureItem = nullptr; poolSessionExclusion = false;
            ResetCopies();
            duplication.Reset();
            // D3D11 defers destruction until bindings are cleared and work submitted.
            if (captureContext) { captureContext->ClearState(); captureContext->Flush(); }
            if (renderDevice && captureDevice.Get() != renderDevice.Get())
            {
                ComPtr<ID3D11DeviceContext> context;
                renderDevice->GetImmediateContext(context.GetAddressOf());
                context->ClearState(); context->Flush();
            }
            captureContext.Reset();
            captureDevice.Reset();
            renderContext.Reset();
            renderDevice.Reset();
            sourceWidth = sourceHeight = 0;
            monitor = nullptr;
            bounds = {};
            rotation = DXGI_MODE_ROTATION_IDENTITY;
            crossAdapter = false;
            // Keep the lifetime serial counter and diagnostic HRESULT.
        }

        void ReleaseCachedDevice()
        {
            cachedOutputContext.Reset();
            cachedOutputDevice.Reset();
            cachedOutputLuid = {};
        }

        bool Fail(HRESULT result)
        {
            ReleaseResources();
            // A deferred start has no bad device; any other failure may.
            if (result != E_PENDING) ReleaseCachedDevice();
            lastResult = result;
            return false;
        }

        HRESULT DeviceResult() const
        {
            HRESULT result = renderDevice->GetDeviceRemovedReason();
            if (SUCCEEDED(result) && crossAdapter)
                result = captureDevice->GetDeviceRemovedReason();
            return result;
        }

        HRESULT Start(IDXGIDevice* device, ID2D1DeviceContext* context, HMONITOR requestedMonitor,
            bool allowSlowDevice)
        {
            stage = L"capture/device";
            if (!device || !context || !requestedMonitor) return E_INVALIDARG;
            HRESULT result = device->QueryInterface(IID_PPV_ARGS(renderDevice.GetAddressOf()));
            if (FAILED(result)) return result;
            renderContext = context;

            ComPtr<IDXGIAdapter> renderAdapter;
            result = device->GetAdapter(renderAdapter.GetAddressOf());
            if (FAILED(result)) return result;
            DXGI_ADAPTER_DESC renderDesc{};
            result = renderAdapter->GetDesc(&renderDesc);
            if (FAILED(result)) return result;

            // A fresh factory sees adapter/output changes on an explicit restart.
            ComPtr<IDXGIFactory1> factory;
            result = CreateDXGIFactory1(IID_PPV_ARGS(factory.GetAddressOf()));
            if (FAILED(result)) return result;
            ComPtr<IDXGIAdapter1> outputAdapter;
            ComPtr<IDXGIOutput1> output;
            DXGI_OUTPUT_DESC outputDesc{};
            stage = L"capture/find-output";
            result = FindOutput(factory.Get(), requestedMonitor, outputAdapter, output, outputDesc);
            if (FAILED(result)) return result;
            DXGI_ADAPTER_DESC1 captureDesc{};
            result = outputAdapter->GetDesc1(&captureDesc);
            if (FAILED(result)) return result;
            crossAdapter = renderDesc.AdapterLuid.LowPart != captureDesc.AdapterLuid.LowPart ||
                renderDesc.AdapterLuid.HighPart != captureDesc.AdapterLuid.HighPart;
            if (crossAdapter)
            {
                const bool cached = cachedOutputDevice &&
                    cachedOutputLuid.LowPart == captureDesc.AdapterLuid.LowPart &&
                    cachedOutputLuid.HighPart == captureDesc.AdapterLuid.HighPart &&
                    SUCCEEDED(cachedOutputDevice->GetDeviceRemovedReason());
                if (!cached)
                {
                    ReleaseCachedDevice();
                    stage = L"capture/output-device-deferred";
                    if (!allowSlowDevice) return E_PENDING;
                    // An explicit adapter requires UNKNOWN, never HARDWARE or WARP.
                    stage = L"capture/output-device";
                    result = D3D11CreateDevice(outputAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
                        cachedOutputDevice.GetAddressOf(), nullptr, cachedOutputContext.GetAddressOf());
                    if (FAILED(result)) { ReleaseCachedDevice(); return result; }
                    cachedOutputLuid = captureDesc.AdapterLuid;
                }
                captureDevice = cachedOutputDevice;
                captureContext = cachedOutputContext;
            }
            else
            {
                captureDevice = renderDevice;
                renderDevice->GetImmediateContext(captureContext.GetAddressOf());
            }

            bounds = outputDesc.DesktopCoordinates;
            const int64_t boundsWidth = int64_t(bounds.right) - bounds.left;
            const int64_t boundsHeight = int64_t(bounds.bottom) - bounds.top;
            if (boundsWidth <= 0 || boundsHeight <= 0 ||
                boundsWidth > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
                boundsHeight > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
                uint64_t(boundsWidth) * uint64_t(boundsHeight) > MaxPixels)
                return E_INVALIDARG;

            stage = L"capture/duplicate-output";
            result = output->DuplicateOutput(captureDevice.Get(), duplication.GetAddressOf());
            if (FAILED(result)) return result;
            DXGI_OUTDUPL_DESC desc{};
            duplication->GetDesc(&desc);
            stage = L"capture/duplication-format";
            if (!ValidSize(desc.ModeDesc.Width, desc.ModeDesc.Height) ||
                desc.ModeDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM)
                return DXGI_ERROR_UNSUPPORTED;
            stage = L"capture/duplication-rotation";
            if (desc.Rotation == DXGI_MODE_ROTATION_UNSPECIFIED)
                desc.Rotation = outputDesc.Rotation == DXGI_MODE_ROTATION_UNSPECIFIED
                    ? DXGI_MODE_ROTATION_IDENTITY : outputDesc.Rotation;
            switch (desc.Rotation)
            {
            case DXGI_MODE_ROTATION_IDENTITY:
            case DXGI_MODE_ROTATION_ROTATE90:
            case DXGI_MODE_ROTATION_ROTATE180:
            case DXGI_MODE_ROTATION_ROTATE270:
                rotation = desc.Rotation;
                break;
            default:
                return DXGI_ERROR_UNSUPPORTED;
            }
            monitor = requestedMonitor;
            wait = {GetTickCount64()};
            stage = L"capture/dxgi";
            return DeviceResult();
        }

        HRESULT StartWindowsCapture(IDXGIDevice* device, ID2D1DeviceContext* context, HMONITOR requestedMonitor,
            const std::vector<HWND>* exclusions = nullptr)
        {
            try
            {
                if (!device || !context || !requestedMonitor) return E_INVALIDARG;
                stage = L"capture/wgc-session-exclusion-support";
                if (exclusions && !winrt::Windows::Foundation::Metadata::ApiInformation::IsApiContractPresent(
                    L"Windows.Foundation.UniversalApiContract", 19)) return E_NOINTERFACE;
                stage = L"capture/wgc-support";
                if (!capture::GraphicsCaptureSession::IsSupported()) return DXGI_ERROR_UNSUPPORTED;
                ComPtr<ID3D11Device> requestedDevice;
                winrt::check_hresult(device->QueryInterface(IID_PPV_ARGS(requestedDevice.GetAddressOf())));
                MONITORINFO info{sizeof(info)};
                if (!GetMonitorInfoW(requestedMonitor, &info)) return HRESULT_FROM_WIN32(GetLastError());
                if (framePool && (monitor != requestedMonitor || renderDevice.Get() != requestedDevice.Get() ||
                    renderContext.Get() != context ||
                    bounds.right - bounds.left != info.rcMonitor.right - info.rcMonitor.left ||
                    bounds.bottom - bounds.top != info.rcMonitor.bottom - info.rcMonitor.top))
                    ReleaseResources();
                const bool retained = framePool != nullptr;
                renderDevice = requestedDevice;
                renderContext = context;
                captureDevice = renderDevice;
                if (!captureContext) renderDevice->GetImmediateContext(captureContext.GetAddressOf());
                // The free-threaded producer shares this D3D device with D2D.
                ComPtr<ID3D11Multithread> multithread;
                winrt::check_hresult(captureContext.As(&multithread));
                multithread->SetMultithreadProtected(TRUE);
                bounds = info.rcMonitor;
                if (!retained)
                {
                    stage = L"capture/wgc-monitor";
                    auto interop = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
                    winrt::check_hresult(interop->CreateForMonitor(requestedMonitor,
                        winrt::guid_of<capture::GraphicsCaptureItem>(), winrt::put_abi(captureItem)));
                    const auto size = captureItem.Size();
                    if (size.Width < 1 || size.Height < 1 || !ValidSize(size.Width, size.Height)) return E_INVALIDARG;
                    stage = L"capture/wgc-pool";
                    winrt::com_ptr<IInspectable> inspectable;
                    winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device, inspectable.put()));
                    const auto projectedDevice = inspectable.as<winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice>();
                    framePool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(projectedDevice,
                        winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
                }
                stage = L"capture/wgc-session";
                try { captureSession = framePool.CreateCaptureSession(captureItem); }
                catch (...)
                {
                    if (!retained) throw;
                    // Some systems may reject another session on the same pool.
                    // Retry once with a fresh pool, retaining the caller's device.
                    ReleaseResources();
                    return StartWindowsCapture(device, context, requestedMonitor, exclusions);
                }
                if (exclusions)
                {
                    stage = L"capture/wgc-session-exclusion-query";
                    auto displaySession = captureSession.as<DisplayCaptureSession>();
                    auto list = ExclusionList(*exclusions);
                    stage = L"capture/wgc-session-exclusion-set";
                    uint64_t iteration{};
                    winrt::check_hresult(displaySession->SetWindowExclusionList(winrt::get_abi(list), &iteration));
                    // Do not infer frame timing from the undocumented return value.
                    // Every list is installed before starting a fresh producer.
                    excludedWindows = *exclusions;
                    sessionExclusion = true;
                }
                try { captureSession.IsCursorCaptureEnabled(false); } catch (const winrt::hresult_error&) {}
                ApplyTargetFrameInterval();
                // Windows may retain its border without borderless permission.
                // Do not request permission or change system capture preferences.
                try { captureSession.IsBorderRequired(false); } catch (const winrt::hresult_error&) {}
                captureSession.StartCapture();
                poolSessionExclusion = exclusions != nullptr;
                wait = {GetTickCount64()};
                monitor = requestedMonitor;
                // WGC supplies an upright image on the supplied render device,
                // including when the monitor is driven by another GPU.
                rotation = DXGI_MODE_ROTATION_IDENTITY;
                crossAdapter = false;
                stage = sessionExclusion ? L"capture/wgc-session-exclusion" : L"capture/windows-graphics-capture";
                return DeviceResult();
            }
            catch (const winrt::hresult_error& error) { return error.code(); }
            catch (...) { return E_FAIL; }
        }

        void ApplyTargetFrameInterval()
        {
            try
            {
                if (captureSession) captureSession.MinUpdateInterval(
                    std::chrono::duration_cast<winrt::Windows::Foundation::TimeSpan>(targetFrameInterval * 9 / 10));
            }
            catch (const winrt::hresult_error&) {} // Optional on older systems.
        }

        HRESULT PollWindowsCapture()
        {
            stage = L"capture/wgc-frame";
            struct FrameScope
            {
                capture::Direct3D11CaptureFrame value{nullptr};
                ~FrameScope() { try { if (value) value.Close(); } catch (...) {} }
            } acquired{framePool.TryGetNextFrame()};
            if (!acquired.value) return S_FALSE;
            // Count each post-update frame, including a frame superseded in this
            // poll. QPC timestamps reject frames already in flight at the update.
            const auto countSettled = [&](const auto& value)
            {
                if (settlingFrames && value.SystemRelativeTime().count() > exclusionTime) --settlingFrames;
            };
            countSettled(acquired.value);
            // At most two queued frames; prefer the newest without any waits.
            auto newer = framePool.TryGetNextFrame();
            if (newer)
            {
                countSettled(newer);
                acquired.value.Close(); acquired.value = std::move(newer);
            }
            if (settlingFrames) return S_FALSE;
            if (exclusionTime && acquired.value.SystemRelativeTime().count() <= exclusionTime) return S_FALSE;
            const auto size = acquired.value.ContentSize();
            if (size.Width != bounds.right - bounds.left || size.Height != bounds.bottom - bounds.top)
                return DXGI_ERROR_ACCESS_LOST; // Restart the pool on a mode change.
            const auto access = acquired.value.Surface().as<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            ComPtr<ID3D11Texture2D> texture;
            winrt::check_hresult(access->GetInterface(IID_PPV_ARGS(texture.GetAddressOf())));
            stage = L"capture/wgc-copy";
            winrt::check_hresult(CopyTexture(texture.Get()));
            return Publish();
        }

        HRESULT EnsureResources(const D3D11_TEXTURE2D_DESC& source)
        {
            if (!ValidSize(source.Width, source.Height) ||
                source.Format != DXGI_FORMAT_B8G8R8A8_UNORM || source.MipLevels != 1 ||
                source.ArraySize != 1 || source.SampleDesc.Count != 1 || source.SampleDesc.Quality != 0)
                return DXGI_ERROR_UNSUPPORTED;
            // A mode change needs a caller-controlled restart, not a retry loop.
            if (sourceWidth && (source.Width != sourceWidth || source.Height != sourceHeight))
                return DXGI_ERROR_ACCESS_LOST;
            sourceWidth = source.Width;
            sourceHeight = source.Height;
            if (!sample.Width())
                sample = BackdropDetail::PlanCopy(bounds, requestedBounds, sample.screenBounds, rotation, sourceWidth, sourceHeight);

            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = sample.Width();
            desc.Height = sample.Height();
            if (width == desc.Width && height == desc.Height) return S_OK;
            // A retained WGC pool can start a new session with a smaller sample.
            if (width) ResetCopies();
            desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            const auto properties = BitmapProperties();
            HRESULT result;
            if (crossAdapter)
            {
                desc.Usage = D3D11_USAGE_STAGING;
                desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                for (auto& slot : staging)
                {
                    result = captureDevice->CreateTexture2D(&desc, nullptr, slot.texture.GetAddressOf());
                    if (FAILED(result)) return result;
                }
                result = renderContext->CreateBitmap(D2D1::SizeU(desc.Width, desc.Height),
                    nullptr, 0, &properties, bitmap.GetAddressOf());
            }
            else
            {
                desc.Usage = D3D11_USAGE_DEFAULT;
                desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
                result = renderDevice->CreateTexture2D(&desc, nullptr, ownedTexture.GetAddressOf());
                if (FAILED(result)) return result;
                ComPtr<IDXGISurface> surface;
                result = ownedTexture.As(&surface);
                if (FAILED(result)) return result;
                result = renderContext->CreateBitmapFromDxgiSurface(surface.Get(),
                    &properties, bitmap.GetAddressOf());
            }
            if (FAILED(result)) return result;
            width = desc.Width;
            height = desc.Height;
            return S_OK;
        }

        HRESULT Publish()
        {
            if (serial == (std::numeric_limits<uint64_t>::max)())
                return HRESULT_FROM_WIN32(ERROR_ARITHMETIC_OVERFLOW);
            frame.bitmap = bitmap;
            frame.screenBounds = sample.screenBounds;
            frame.rotation = rotation;
            frame.serial = ++serial;
            wait = {};
            return S_OK;
        }

        HRESULT UploadPending()
        {
            auto& slot = staging[readSlot];
            if (!slot.submitted) return S_FALSE;
            D3D11_MAPPED_SUBRESOURCE mapped{};
            HRESULT result = captureContext->Map(slot.texture.Get(), 0, D3D11_MAP_READ,
                D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (result == DXGI_ERROR_WAS_STILL_DRAWING) return S_FALSE;
            if (FAILED(result)) return result;
            MappedTexture unmap(captureContext.Get(), slot.texture.Get());
            if (!mapped.pData || mapped.RowPitch < width * 4 ||
                uint64_t(mapped.RowPitch) * height > (std::numeric_limits<UINT>::max)())
                return E_UNEXPECTED;
            result = bitmap->CopyFromMemory(nullptr, mapped.pData, mapped.RowPitch);
            if (FAILED(result)) return result;
            slot.submitted.reset();
            readSlot = (readSlot + 1) % 2;
            return Publish();
        }

        HRESULT CopyAcquired(IDXGIResource* resource, const DXGI_OUTDUPL_FRAME_INFO& info)
        {
            if (info.LastPresentTime.QuadPart == 0 && (frame.bitmap || staging[readSlot].submitted))
                return S_FALSE;
            ComPtr<ID3D11Texture2D> texture;
            HRESULT result = resource->QueryInterface(IID_PPV_ARGS(texture.GetAddressOf()));
            if (FAILED(result)) return result;
            return CopyTexture(texture.Get());
        }

        HRESULT CopyTexture(ID3D11Texture2D* texture)
        {
            D3D11_TEXTURE2D_DESC desc{};
            texture->GetDesc(&desc);
            HRESULT result = EnsureResources(desc);
            if (FAILED(result)) return result;
            auto* destination = crossAdapter ? staging[writeSlot].texture.Get() : ownedTexture.Get();
            sample.CopyTo(captureContext.Get(), destination, texture);
            if (crossAdapter)
            {
                // Submit once; do not wait/spin. Otherwise a DO_NOT_WAIT Map can
                // keep seeing an unsubmitted copy on this capture-only device.
                captureContext->Flush();
                staging[writeSlot].submitted = GetTickCount64();
                writeSlot = (writeSlot + 1) % 2;
            }
            return S_OK;
        }

        HRESULT RestartProducer(const std::vector<HWND>* updated = nullptr)
        {
            ComPtr<IDXGIDevice> device;
            HRESULT result = renderDevice.As(&device);
            if (FAILED(result)) return result;
            auto context = renderContext;
            const auto output = monitor;
            const RECT accumulated = sample.screenBounds;
            const bool wgc = captureSession != nullptr;
            auto windows = std::move(excludedWindows);
            const auto* exclusions = updated ? updated : (sessionExclusion ? &windows : nullptr);

            // Never publish a settling frame. Discard the old producer and pool
            // together, then install the full list BEFORE starting the new WGC
            // producer. Failure goes to Fail(), never to another capture backend.
            if (settlingFrames || updated)
            {
                if (!wgc || !sessionExclusion) return E_UNEXPECTED;
                ReleaseResources();
            }
            else Stop();
            result = wgc ? StartWindowsCapture(device.Get(), context.Get(), output, exclusions)
                : Start(device.Get(), context.Get(), output, false);
            // Keep the session union but recompute the box against the new source.
            if (SUCCEEDED(result)) sample.screenBounds = accumulated;
            return result;
        }

        bool FinishPoll(HRESULT result)
        {
            if (FAILED(result)) return Fail(result);
            if (result == S_FALSE)
            {
                using Action = BackdropDetail::FrameWait::Action;
                const auto action = wait.Check(GetTickCount64(), frame.bitmap != nullptr, staging[readSlot].submitted);
                if (action == Action::Timeout) return Fail(DXGI_ERROR_WAIT_TIMEOUT);
                if (action == Action::Restart)
                {
                    // A static desktop may stop producing frames after expansion.
                    // A fresh producer gets a first-frame deadline and no further retry.
                    const HRESULT restart = RestartProducer();
                    if (FAILED(restart)) return Fail(restart);
                }
            }
            lastResult = result;
            return result == S_OK;
        }

        bool Poll()
        {
            startupDiagnostic.clear();
            if (!duplication && !captureSession) return false; // Preserve the last failure until Start.
            HRESULT result = DeviceResult();
            if (FAILED(result)) return Fail(result);
            if (captureSession)
            {
                try { result = PollWindowsCapture(); }
                catch (const winrt::hresult_error& error) { result = error.code(); }
                catch (...) { result = E_FAIL; }
                return FinishPoll(result);
            }
            stage = L"capture/dxgi-frame";
            bool changed = false;
            if (crossAdapter)
            {
                result = UploadPending();
                if (FAILED(result)) return Fail(result);
                changed = result == S_OK;
            }
            // Never overwrite an in-flight staging copy, or consume a desktop
            // update we have no space to keep. The next poll can acquire it.
            if (!crossAdapter || !staging[writeSlot].submitted)
            {
                DXGI_OUTDUPL_FRAME_INFO info{};
                ComPtr<IDXGIResource> resource;
                result = duplication->AcquireNextFrame(0, &info, resource.GetAddressOf());
                if (result != DXGI_ERROR_WAIT_TIMEOUT)
                {
                    if (FAILED(result)) return Fail(result);
                    AcquiredFrame release(duplication.Get());
                    result = resource ? CopyAcquired(resource.Get(), info) : E_UNEXPECTED;
                    resource.Reset();
                    const HRESULT releaseResult = release.Release();
                    if (FAILED(releaseResult)) return Fail(releaseResult);
                    if (FAILED(result)) return Fail(result);
                    if (result == S_OK && !crossAdapter)
                    {
                        result = Publish();
                        if (FAILED(result)) return Fail(result);
                        changed = true;
                    }
                }
            }
            result = DeviceResult();
            if (FAILED(result)) return Fail(result);
            return FinishPoll(changed ? S_OK : S_FALSE);
        }
    };

    DesktopBackdrop::DesktopBackdrop() : impl(std::make_unique<Impl>()) {}
    DesktopBackdrop::~DesktopBackdrop() { impl->ReleaseResources(); impl->ReleaseCachedDevice(); }

    bool DesktopBackdrop::Start(IDXGIDevice* renderDevice, ID2D1DeviceContext* renderContext, HMONITOR monitor,
        const std::vector<HWND>& excludedWindows, bool allowSlowDevice)
    {
        impl->Stop();
        impl->startupDiagnostic.clear();
        // Prefer session exclusion; retain the legacy WGC fallback on older systems too.
        const bool legacyPool = impl->framePool && !impl->poolSessionExclusion;
        HRESULT result = impl->StartWindowsCapture(renderDevice, renderContext, monitor,
            legacyPool ? nullptr : &excludedWindows);
        if (SUCCEEDED(result)) { impl->lastResult = S_OK; return true; }
        wchar_t exclusionDiagnostic[160]{};
        swprintf_s(exclusionDiagnostic, L"; session-exclusion unavailable at %ls hr=0x%08X",
            impl->stage, static_cast<unsigned>(result));
        impl->ReleaseResources();
        const bool skipDuplication = monitor && monitor == impl->duplicationRejected;
        result = skipDuplication ? DXGI_ERROR_UNSUPPORTED :
            impl->Start(renderDevice, renderContext, monitor, allowSlowDevice);
        if (result == DXGI_ERROR_UNSUPPORTED)
        {
            if (!skipDuplication)
            {
                impl->duplicationRejected = monitor;
                impl->duplicationRejectedStage = impl->stage;
            }
            impl->ReleaseResources();
            result = impl->StartWindowsCapture(renderDevice, renderContext, monitor);
            impl->startupDiagnostic = std::wstring(impl->stage) + L" (after " + impl->duplicationRejectedStage + L")";
        }
        if (impl->startupDiagnostic.empty()) impl->startupDiagnostic = impl->stage;
        impl->startupDiagnostic += exclusionDiagnostic;
        // A failed fallback may mean the display changed; probe DXGI again next time.
        if (FAILED(result)) { impl->duplicationRejected = nullptr; return impl->Fail(result); }
        impl->lastResult = S_OK;
        return true;
    }

    bool DesktopBackdrop::Poll() { return impl->Poll(); }
    bool DesktopBackdrop::Settling() const { return impl->settlingFrames != 0; }
    bool DesktopBackdrop::SessionExclusion() const { return impl->sessionExclusion; }
    void DesktopBackdrop::SetSampleBounds(RECT screenPixels) { impl->SetSampleBounds(screenPixels); }
    void DesktopBackdrop::SetTargetFrameInterval(std::chrono::nanoseconds interval)
    {
        interval = std::max(std::chrono::nanoseconds(1), interval);
        if (interval == impl->targetFrameInterval) return;
        impl->targetFrameInterval = interval;
        impl->ApplyTargetFrameInterval();
    }
    bool DesktopBackdrop::SetExcludedWindows(const std::vector<HWND>& windows)
    {
        if (!impl->sessionExclusion || windows == impl->excludedWindows) return true;
        try
        {
            auto displaySession = impl->captureSession.as<DisplayCaptureSession>();
            auto list = ExclusionList(windows);
            uint64_t iteration{};
            winrt::check_hresult(displaySession->SetWindowExclusionList(winrt::get_abi(list), &iteration));
            LARGE_INTEGER now{}, frequency{};
            QueryPerformanceCounter(&now); QueryPerformanceFrequency(&frequency);
            impl->exclusionTime = (now.QuadPart / frequency.QuadPart) * 10'000'000 +
                (now.QuadPart % frequency.QuadPart) * 10'000'000 / frequency.QuadPart;
            // Drain only the two pool slots, with no wait for the producer.
            for (int i = 0; i < 2; ++i)
            {
                auto queued = impl->framePool.TryGetNextFrame();
                if (!queued) break;
                queued.Close();
            }
            impl->excludedWindows = windows;
            impl->settlingFrames = 2;
            impl->InvalidateFrame();
            impl->lastResult = S_OK;
            return true;
        }
        catch (...) {} // Retain the producer restart fallback for older/failed sessions.
        impl->startupDiagnostic.clear();
        const HRESULT result = impl->RestartProducer(&windows);
        if (FAILED(result)) return impl->Fail(result);
        impl->lastResult = S_OK;
        return true;
    }
    void DesktopBackdrop::Stop() { impl->Stop(); }
    void DesktopBackdrop::ReleaseResources() { impl->ReleaseResources(); impl->ReleaseCachedDevice(); }
    bool DesktopBackdrop::TakeResourcesReleased()
    {
        const bool released = impl->resourcesReleased;
        impl->resourcesReleased = false;
        return released;
    }
    bool DesktopBackdrop::ResourcesRetained() const
    {
        // Duplication has no frame pool, but its adapter device also needs the idle timer.
        return impl->framePool != nullptr || impl->cachedOutputDevice != nullptr;
    }
    bool DesktopBackdrop::Running() const { return impl->duplication != nullptr || impl->captureSession != nullptr; }
    HMONITOR DesktopBackdrop::Monitor() const { return impl->monitor; }
    const BackdropFrame& DesktopBackdrop::Frame() const { return impl->frame; }
    HRESULT DesktopBackdrop::LastResult() const { return impl->lastResult; }
    const wchar_t* DesktopBackdrop::Diagnostic() const
    { return impl->startupDiagnostic.empty() ? impl->stage : impl->startupDiagnostic.c_str(); }
    bool DesktopBackdrop::CrossAdapter() const { return impl->crossAdapter; }
    uint64_t DesktopBackdrop::CapturedFrames() const { return impl->serial; }
}
