#pragma once
// Card host: the native card STA thread.
//
// Owns the card group (positioning, lifecycle, show/hide), the card pipe client,
// the shared graphics device and the Mica/theme environment. Nothing here touches
// MFC, the taskbar window or the hardware managers; the native main thread talks
// to this object only through the small API below, which marshals to the card
// thread.

#include "CardTypes.h"

#include <Windows.h>

#include <memory>
#include <string>

namespace winrt::Windows::Data::Json { struct JsonObject; }

namespace Cards
{
    // The control connection carries both a startup envelope and change
    // notifications. The same decoder also serves card snapshots.
    bool ReadCardConfiguration(const winrt::Windows::Data::Json::JsonObject& message, Config& config);

    struct BackdropDiagnostics
    {
        std::wstring stage{ L"inactive" };
        HRESULT lastResult{ S_OK };
        uint64_t renderedFrames{};
        bool blocked{};
        bool running{};
    };

    class CardHost
    {
    public:
        CardHost();
        ~CardHost();

        CardHost(const CardHost&) = delete;
        CardHost& operator=(const CardHost&) = delete;

        // Success means the STA can accept commands. Device initialization
        // proceeds on the STA and an early toggle is queued behind it. The
        // taskbar window is used only for monitor and DPI queries.
        // Offscreen hosts never install input hooks, capture the desktop or activate
        // a foreground window. Only the pipe fixture has a synthetic backend.
        enum class Mode { Desktop, Offscreen, OffscreenWithPipe };
        bool Start(HWND owner, HINSTANCE instance, Mode mode = Mode::Desktop);
        void Stop();

        // An actual entry press can overlap a cold rebuild with click recognition.
        // This never opens the panel, acquires input or subscribes to live data.
        void PrepareOpen();

        // Only offscreen fixtures accept this synthetic WM_TIMER. Real timer
        // messages always check the current monotonic deadline, even in tests.
        static constexpr UINT_PTR ProbeIdleTimer = 0xCD08;

        // Opens or closes the card group at the taskbar click point. Thread-safe:
        // the request is marshalled to the card thread.
        void Toggle(POINT anchor);
        void Show(POINT anchor);
        void Hide(const wchar_t* reason);
        bool Visible() const;
        BackdropDiagnostics BackdropStatus() const;

        // A fresh quick-card configuration (order, columns, enabled, resource
        // mode, font, Mica tuning). Thread-safe.
        void ApplyConfig(const Config& config);

        // Device or monitor geometry changed: re-place the group.
        void Refresh();
        void SetOwner(HWND owner);

        // Draft appearance from the settings process. \`preview\` may be null to
        // drop the preview and fall back to the committed configuration.
        void PreviewMica(bool vivid, const MicaTuning& tuning, const MaterialSettings& material = {});
        void PreviewTheme(bool dark, bool enabled);
        void ClearPreview();

        // Called on the native main thread when the process shuts down.
        static void Shutdown();

    private:
        struct Impl;
        std::shared_ptr<Impl> impl;
    };

    // True when the native card front-end can run at all (graphics available).
    bool CardsAvailable();
}
