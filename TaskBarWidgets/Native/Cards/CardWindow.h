#pragma once
// One native card window.
//
// A card owns its HWND, its visual tree, its drawing surfaces,
// its layout table and its interaction state. It never owns a D2D or DWrite
// factory: those come from the shared Graphics of the card STA thread.
//
// Drawing structure (bottom to top):
//   CardRoot
//   - system Mica background (CardHost supplies it through MicaController)
//   - background wash and border visual
//   - media cover/lyrics/progress drawing surface
//   - stable content drawing surface
// The wash and content live in a motion container; menus have their own HWND.

#include "CardAccessibility.h"
#include "CardGraphics.h"
#include "CardIcons.h"
#include "CardLayout.h"
#include "CardMaterial.h"
#include "CardTypes.h"

#include <Windows.h>

#include <chrono>
#include <map>
#include <memory>
#include <string>
#include <vector>

namespace Cards
{
    struct TrafficSelectionFrame;
    namespace Paint { struct Interaction; struct PeripheralName; }
    // Host services a card reports to. The host owns the pipe, the group and
    // the lifetime; a card only says what the user did.
    class CardHostServices
    {
    public:
        virtual ~CardHostServices() = default;
        virtual void OnRequest(const std::wstring& action, const std::wstring& jsonPayload) = 0;
        virtual void OnHideCards(const std::wstring& reason) = 0;
        virtual void OnOpenSettings() = 0;
        virtual void OnLayoutInvalidated() = 0;
        virtual void OnGraphicsFailure(HRESULT) {}
        virtual bool IsMenuExpanded(const std::wstring&) const { return false; }
        virtual bool OnMenuKey(UINT) { return false; }
        virtual bool OnMenuWheel(int) { return false; }
        virtual bool OnWheel(POINT, int) { return false; }
        virtual void OnPageLayoutChanged() { OnLayoutInvalidated(); }
    };

    struct CardEnvironment
    {
        Graphics* graphics{ nullptr };
        // One compositor and one composition graphics device are shared by every
        // card and menu; each card only owns its own visuals and surface.
        winrt::Windows::UI::Composition::Compositor compositor{ nullptr };
        winrt::Windows::UI::Composition::CompositionGraphicsDevice device{ nullptr };
        bool dark{ true };
        bool highContrast{ false };
        bool reducedMotion{ false };
        bool allowLiveCapture{ false };
        MicaTuning mica{};
        MaterialSettings material{};
        std::wstring fontFamily{ L"Microsoft YaHei UI" };
    };

    class CardWindow
    {
    public:
        CardWindow(Kind kind, CardHostServices& host);
        ~CardWindow();
        CardWindow(const CardWindow&) = delete;
        CardWindow& operator=(const CardWindow&) = delete;

        // Creates the HWND, the compositor and the empty visual tree.
        bool Create(const CardEnvironment& environment, HINSTANCE instance);
        void Destroy();

        // Theme, tuning and font changes. Never recreates the window.
        void ApplyEnvironment(const CardEnvironment& environment);
        bool HasLiquidGlass() const;
        bool EnableLiveBackdrop(bool enabled, bool sessionScoped = false, bool preserveGlass = false);
        // Temporarily includes this HWND in the capture (under an open menu)
        // and freezes its glass; EnableLiveBackdrop(true) re-excludes it.
        bool SuspendCaptureExclusion();
        bool RenderBackdrop(const BackdropFrame& frame, bool refreshControls = true);
        bool LiveBackdropActive() const;
        uint64_t BackdropFrameCount() const;
        HRESULT MaterialResult() const;
        const std::wstring& MaterialDiagnostic() const;
        // A new whole snapshot. Repaints only when something the card shows changed.
        void SetSnapshot(const Snapshot& snapshot);

        void Place(const RECT& bounds, float scale);
        // Paint the destination once while CardHost animates the physical window bounds.
        void PrepareGroupReflow(const RECT& bounds, float scale);
        // CardHost has already moved the group with DeferWindowPos. No layout or paint.
        void CommitGroupBounds(const RECT& bounds);
        void SetWeatherView(bool forecast, int offset = 0);
        void SetPeripheralPage(int page);
        void SetDisplayIndividuals(bool expanded);
        bool DisplayIndividualsExpanded() const;
        void TurnPage(int direction);
        bool PageTransitionRunning() const;
        int PeripheralPage() const { return peripheralPage; }
        void Show(bool animate);
        void Hide(bool animate);
        bool Visible() const { return visible; }
        RECT Bounds() const { return bounds; }

        Kind CardKind() const { return kind; }
        float DpiScale() const { return scale; }
        float MeasuredHeightDip() const { return measuredHeightDip; }
        const Layout::Table& Regions() const { return regions; }

        // Content painting runs on the card thread only.
        void Paint();
        void Invalidate();

        // Input. Returning true consumes the message.
        bool OnPointer(UINT message, POINT pixels, bool leftDown);
        bool OnKey(UINT virtualKey, bool control, bool shift);
        void OnMouseLeave();
        // Slider gestures: immediate local paint, coalesced commit, final value on
        // release.
        void UpdateSlider(const Layout::Region& region, float ratio);
        void FinishSlider();
        void CancelPointer();
        void AcknowledgeSlider(const std::wstring& action, bool accepted);

        // Window-procedure hook for the native UI Automation provider.
        LRESULT OnGetObject(WPARAM keys, LPARAM position);

        std::wstring AccessibleSummary() const;
        std::wstring AccessibleName(const Layout::Region& region) const;

        // Advances dynamic content/hover; show/hide runs on the compositor.
        bool Tick();
        void OnMotionCompleted(UINT_PTR generation);
        void OnPageMotionCompleted(UINT_PTR generation);

        const Snapshot& CurrentSnapshot() const { return snapshot; }
        const CardEnvironment& Environment() const { return environment; }
        HWND Handle() const { return window; }
        bool HasRenderedContent() const;
        winrt::Windows::UI::Composition::CompositionBrush ContentBrush() const;
        bool HasActiveBackdropConfiguration() const;
        void RefreshBackdropConfiguration();
        uint64_t ContentPaintCount() const { return contentPaintCount; }
        uint64_t StaticPaintCount() const { return staticPaintCount; }
        uint64_t DynamicPaintCount() const { return dynamicPaintCount; }
        uint64_t RegionBuildCount() const { return regionBuildCount; }
        size_t PeripheralNameAnimationCount() const;
        Paint::Interaction CurrentInteraction() const;

    private:
        void UpdateMaterial();
        bool PreparePlacement(const RECT& targetBounds, float targetScale);
        void PrepareShow(bool animate);
        friend class CardHost;
        struct Impl;

        void BuildVisualTree(HINSTANCE instance);
        void UpdateTimer();
        enum class ContentUpdate { Rebuild, Pixels, GlassReading };
        void PaintContent(ContentUpdate update);
        bool HasPageContent() const;
        D2D1_RECT_F PageContentBounds() const;
        void CapturePage();
        void AnimatePageContent(float direction);
        void ResetPageAnimation(bool reuseSurface = false);
        bool UpdatePeripheralNames(const std::vector<Paint::PeripheralName>& names);
        void SetPeripheralNamesRunning(bool running);
        void ClearPeripheralNames();
        void SetHotRegion(int id);
        void PruneInteraction();
        POINT ToDip(POINT pixels) const;
        void Activate(const Layout::Region& region);
        float ContentWidthDip() const;
        float ContentHeightDip() const;

        std::unique_ptr<Impl> impl;
        CardAccessibility accessibility;
        Kind kind;
        CardHostServices& host;

    public:
        CardHostServices* Host() { return &host; }

    private:
        CardEnvironment environment;
        Layout::Table regions;
        Snapshot snapshot;
        RECT bounds{};
        uint64_t contentPaintCount{};
        uint64_t staticPaintCount{};
        uint64_t dynamicPaintCount{};
        uint64_t regionBuildCount{};
        float scale{ 1.0f };
        float measuredHeightDip{ 0.0f };
        bool visible{ false };
        int peripheralPage{ 0 };
        HWND window{};
    };

    // Feature painters live in their own translation units; each one rebuilds
    // the interaction table and paints a card from the current snapshot.
    namespace Paint
    {
        // The painter measures a clipped name once; Composition moves its small
        // text surface independently of the battery readings and fixed logo.
        struct PeripheralName
        {
            std::wstring text;
            D2D1_RECT_F bounds{};
            float size{}, width{};
            bool operator==(const PeripheralName& other) const
            {
                return text == other.text && size == other.size && width == other.width &&
                    bounds.left == other.bounds.left && bounds.top == other.bounds.top &&
                    bounds.right == other.bounds.right && bounds.bottom == other.bounds.bottom;
            }
        };
        struct Interaction
        {
            std::map<int, float> hover;
            int pressed{};
            int focused{};
            bool glass{}; // Effective LiquidGlass only; false in high contrast.
            bool dark{};
            bool reducedMotion{};
            bool compositedGlass{};
            std::vector<GlassControl>* glassControls{};

            // Dragging previews a value without overwriting a newer host sample.
            int sliderId{};
            float sliderRatio{};
            double SliderValue(int id, double confirmed, double range = 1.) const
            {
                return sliderId == id ? sliderRatio * range : confirmed;
            }

            float Hover(int id) const
            {
                const auto found = hover.find(id);
                return found == hover.end() ? 0.0f : found->second;
            }
        };
        // Cross-fade state: the outgoing bitmap fades over the incoming cover.
        struct CoverTransition
        {
            ID2D1Bitmap1* previous{ nullptr };
            float previousOpacity{ 0.0f };
        };

        // Wrap transition: the outgoing lyric line slides up and fades while the
        // incoming one settles. Only two content sets exist, and the outgoing text
        // is dropped when the transition ends.
        struct LyricTransition
        {
            std::wstring previous;
            std::wstring previousSecondary;
            float progress{ 1.0f };
            // 0..1 progress of the overlong main line scroll; 0 means no scroll.
            float marquee{ 0.0f };
        };

        enum class MediaLayer { All, Stable, Dynamic };

        void Media(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CoverTransition& cover, const LyricTransition& lyrics,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {}, MediaLayer layer = MediaLayer::All,
            bool rebuildRegions = true);
        void Device(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {});
        void AiUsage(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {});
        enum class TrafficLayer { All, Summary, Calendar };
        void Traffic(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {}, TrafficLayer layer = TrafficLayer::All,
            const TrafficSelectionFrame* selection = nullptr, bool rebuildRegions = true);
        void Weather(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {});
        void Update(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {});
        void PeripheralBattery(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {}, int page = 0, std::vector<PeripheralName>* names = nullptr);
        void Display(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
            const Interaction& interaction = {}, bool individualsExpanded = false);

        // Auto-height measurement for the weather and device cards.
        float MeasureHeight(Kind kind, const Snapshot& snapshot, const CardEnvironment& environment,
            float widthDip, int peripheralPage = 0, bool displayIndividualsExpanded = false);
    }
}
