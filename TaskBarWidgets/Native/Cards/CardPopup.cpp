#include "CardPch.h"
#include "CardBackdropCapture.h"
#include "CardPopup.h"

#include "CardDraw.h"
#include "CardAccessibility.h"
#include "CardWindow.h"
#include "CardMotion.h"

#include <windows.ui.composition.interop.h>

#include <algorithm>
#include <functional>
#include <cmath>

namespace Cards
{
    namespace
    {
        constexpr wchar_t ClassName[] = L"TaskBarWidgetsCardPopup";
        constexpr float RowHeight = 34.0f;
        constexpr float Padding = 6.0f;
        constexpr float TextSize = 13.0f;
        constexpr float MaximumHeight = 300.0f;
        constexpr float MinimumWidth = 180.0f;
        constexpr float MaximumWidth = 320.0f;
        constexpr int MotionMilliseconds = 160;
    }

    struct CardPopup::Impl
    {
        HWND window{};
        HINSTANCE instance{};
        Graphics* graphics{};
        winrt::Windows::UI::Composition::Compositor compositor{ nullptr };
        winrt::Windows::UI::Composition::CompositionGraphicsDevice device{ nullptr };
        winrt::Windows::UI::Composition::Desktop::DesktopWindowTarget target{ nullptr };
        winrt::Windows::UI::Composition::SpriteVisual root{ nullptr };
        winrt::Windows::UI::Composition::ContainerVisual motion{ nullptr };
        CardMotion transition;
        winrt::Windows::UI::Composition::SpriteVisual content{ nullptr };
        winrt::Windows::UI::Composition::ContainerVisual background{ nullptr };
        winrt::Windows::UI::Composition::SpriteVisual edge{ nullptr };
        winrt::Windows::UI::Composition::CompositionRoundedRectangleGeometry clip{ nullptr };
        LiquidGlassBrush glass;
        CaptureExclusion captureExclusion;
        GlassControls controls;
        bool glassActive{}, materialDirty{ true }, controlsAttached{};
        float materialWidth{}, materialHeight{}, materialScale{};
        mutable float cachedWidth{};
        DrawingSurface surface;
        SurfaceHandle boundSurface{ nullptr };
        CardAccessibility accessibility;
        Layout::Table regions;
        CardEnvironment environment{};
        std::wstring menu;
        std::function<void()> activate;
        std::function<bool(POINT, int)> wheelHandler;
        std::vector<Layout::Region> items;
        int selected{ -1 };
        int hot{ -1 };
        int pressed{ -1 };
        int firstVisible{};
        float scale{ 1.0f };
        bool visible{};

        int VisibleRows() const
        {
            const int rows = static_cast<int>(items.size());
            const int fit = static_cast<int>(std::floor((MaximumHeight - Padding * 2) / RowHeight));
            return (std::max)(1, (std::min)(rows, fit));
        }

        float WidthDip() const
        {
            if (cachedWidth > 0) return cachedWidth;
            if (!graphics) return MinimumWidth;
            float widest = MinimumWidth;
            const auto family = environment.fontFamily.empty() ? L"Microsoft YaHei UI" : environment.fontFamily;
            const auto format = graphics->TextFormat(family, TextSize, 400, DWRITE_TEXT_ALIGNMENT_LEADING, false);
            for (const auto& item : items)
            {
                if (!format || !graphics->DWrite()) continue;
                winrt::com_ptr<IDWriteTextLayout> layout;
                if (FAILED(graphics->DWrite()->CreateTextLayout(item.name.c_str(),
                    static_cast<UINT32>(item.name.size()), format, 1000.0f, RowHeight, layout.put())))
                    continue;
                DWRITE_TEXT_METRICS metrics{};
                if (SUCCEEDED(layout->GetMetrics(&metrics)))
                    widest = (std::max)(widest, metrics.widthIncludingTrailingWhitespace + 60.0f);
            }
            return cachedWidth = (std::min)(widest, MaximumWidth);
        }

        float HeightDip() const
        {
            return Padding * 2 + RowHeight * static_cast<float>(VisibleRows());
        }

        int ItemAt(float y) const
        {
            y -= transition.OffsetDip(); // Hit the moving content, not its final resting row.
            if (y < Padding || y >= Padding + VisibleRows() * RowHeight) return -1;
            const int index = firstVisible + static_cast<int>((y - Padding) / RowHeight);
            return index >= 0 && index < static_cast<int>(items.size()) ? index : -1;
        }

        void Paint();
        void Place(POINT anchorPoint, RECT anchor, bool diagnosticOffscreen);
        void Animate(bool animate = true);
    };

    void CardPopup::Impl::Animate(bool animate)
    {
        if (!motion || !window) return;
        transition.Start(visible, scale, animate && !environment.reducedMotion && !environment.highContrast,
            window, MotionMilliseconds);
        if (!visible && !transition.Running()) ShowWindow(window, SW_HIDE);
    }

    void CardPopup::Impl::Paint()
    {
        if (!visible || !compositor || !device || !graphics) return;
        const int widthPixels = (std::max)(1, static_cast<int>(std::lround(WidthDip() * scale)));
        const int heightPixels = (std::max)(1, static_cast<int>(std::lround(HeightDip() * scale)));
        root.Size({ static_cast<float>(widthPixels), static_cast<float>(heightPixels) });
        if (materialDirty || materialWidth != widthPixels || materialHeight != heightPixels || materialScale != scale)
        {
            const bool wantGlass = environment.material.kind == MaterialKind::LiquidGlass && !environment.highContrast &&
                LiquidGlassBrush::EffectsEnabled();
            glassActive = wantGlass && glass.Update(*graphics, compositor, device,
                static_cast<float>(widthPixels), static_cast<float>(heightPixels), scale, environment.material.glassBlur, environment.dark);
            if (!glassActive)
            {
                controls.ClearBackdrop(); glass.Release(); captureExclusion.Restore();
            }
            background.Children().RemoveAll();
            if (glassActive) background.Children().InsertAtTop(glass.Visual());
            edge.Brush(glassActive ? glass.Rim() : nullptr);
            clip.Size({static_cast<float>(widthPixels), static_cast<float>(heightPixels)});
            clip.CornerRadius({8 * scale, 8 * scale});
            materialWidth = static_cast<float>(widthPixels); materialHeight = static_cast<float>(heightPixels);
            materialScale = scale; materialDirty = false;
        }
        if (glassActive)
        {
            std::vector<GlassControl> descriptions;
            for (const auto& item : {std::pair{selected, 1}, {hot, 2}})
            {
                if (item.first < firstVisible || item.first >= firstVisible + VisibleRows() ||
                    (item.second == 2 && hot == selected)) continue;
                const float top = Padding + (item.first - firstVisible) * RowHeight;
                GlassControl control;
                control.id = item.second; control.kind = GlassControl::Kind::Segment;
                control.bounds = Draw::Rect(4, top + 1, WidthDip() - 4, top + RowHeight - 1);
                control.radius = 14; control.hover = item.first == hot ? 1.f : 0.f;
                control.pressed = item.first == pressed;
                descriptions.push_back(control);
            }
            try
            {
                controls.Update(*graphics, compositor, device, descriptions, scale, environment.dark, environment.reducedMotion);
                if (glass.Scene() && environment.allowLiveCapture && captureExclusion.Active())
                    controls.RenderBackdrop(*graphics, compositor, device, glass.Scene(), glass.SceneRevision());
                if (!controlsAttached) { motion.Children().InsertAbove(controls.Visual(), edge); controlsAttached = true; }
            }
            catch (const winrt::hresult_error&)
            {
                if (controlsAttached)
                    try { motion.Children().Remove(controls.Visual()); } catch (...) {}
                controlsAttached = false; controls.Release();
                glassActive = false; // The opaque painter below remains usable.
            }
        }
        if (!glassActive && controlsAttached)
        {
            motion.Children().Remove(controls.Visual()); controlsAttached = false; controls.Release();
        }
        surface.Ensure(device, widthPixels, heightPixels);
        if (!surface.Ready()) return;
        if (boundSurface != surface.Handle())
        {
            const auto brush = compositor.CreateSurfaceBrush(surface.Handle());
            brush.Stretch(winrt::Windows::UI::Composition::CompositionStretch::Fill);
            content.Brush(brush);
            boundSurface = surface.Handle();
        }
        DrawScope scope(surface, scale);
        if (!scope) return;
        ID2D1DeviceContext* context = scope.Get();
        context->Clear(D2D1::ColorF(0, 0.0f));

        const Draw::Palette palette = Draw::Colors(environment);
        const float width = WidthDip();
        const float height = HeightDip();
        // A popup is a floating surface over arbitrary content, so it paints its
        // own opaque rounded panel instead of relying on Mica.
        if (!glassActive) Draw::FillRound(context, Draw::Rect(0, 0, width, height), 8.0f,
            environment.highContrast ? palette.panel : environment.dark ? Color{0.125f, 0.125f, 0.125f, 1} : Color{0.953f, 0.953f, 0.953f, 1});
        Draw::StrokeRound(context, Draw::Rect(0.5f, 0.5f, width - 0.5f, height - 0.5f), 8.0f,
            WithAlpha(palette.border, environment.dark ? 0.24f : 0.16f), 1.0f);
        const int rows = VisibleRows();
        regions.Clear();
        for (int index = 0; index < rows; ++index)
        {
            const int itemIndex = firstVisible + index;
            if (itemIndex >= static_cast<int>(items.size())) break;
            const auto& item = items[static_cast<size_t>(itemIndex)];
            const float top = Padding + RowHeight * static_cast<float>(index);
            auto region = item;
            region.id = itemIndex + 1;
            region.bounds = RECT{ 0, static_cast<LONG>(top), static_cast<LONG>(width),
                static_cast<LONG>(top + RowHeight) };
            regions.Add(std::move(region));
            if (!glassActive && (itemIndex == selected || itemIndex == hot))
            {
                const auto highlight = WithAlpha(palette.accent,
                    itemIndex == selected ? 0.23f : 0.125f);
                Draw::FillRound(context, Draw::Rect(4.0f, top + 1.0f, width - 4.0f, top + RowHeight - 1.0f),
                    8.0f, highlight);
            }
            Draw::Text(context, *graphics, item.name, environment.fontFamily, TextSize,
                item.selected ? 600 : 400, item.enabled ? palette.primary : palette.secondary,
                Draw::Rect(14.0f, top, width - 32.0f, top + RowHeight),
                DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            if (item.selected)
                DrawGlyph(context, Glyph::Check, environment.highContrast ? palette.primary : palette.accent,
                    width - 27.0f, top + (RowHeight - 16.0f) / 2, 16.0f);
        }
        if (items.size() > static_cast<size_t>(rows))
        {
            // A simple scrollbar communicates that the list continues.
            const float trackTop = Padding + 2.0f;
            const float trackHeight = height - Padding * 2 - 4.0f;
            const float ratio = static_cast<float>(rows) / static_cast<float>(items.size());
            const float thumb = (std::max)(18.0f, trackHeight * ratio);
            const float start = trackTop + (trackHeight - thumb) *
                (static_cast<float>(firstVisible) / static_cast<float>((std::max)(1,
                    static_cast<int>(items.size()) - rows)));
            Draw::FillRound(context, Draw::Rect(width - 5.0f, start, width - 3.0f, start + thumb),
                1.0f, WithAlpha(palette.secondary, 0.70f));
        }
    }

    void CardPopup::Impl::Place(POINT anchorPoint, RECT anchor, bool diagnosticOffscreen)
    {
        const HMONITOR monitor = MonitorFromPoint(anchorPoint, MONITOR_DEFAULTTONEAREST);
        MONITORINFO info{ sizeof(info) };
        const RECT work = GetMonitorInfoW(monitor, &info) ? info.rcWork : RECT{ 0, 0, 1920, 1080 };
        // The popup picks its own monitor and DPI instead of inheriting the card's.
        // Move the hidden/no-activate HWND onto the target monitor before asking
        // for its DPI; the old monitor's DPI is wrong on a mixed-DPI desktop.
        SetWindowPos(window, nullptr, anchorPoint.x, anchorPoint.y, 0, 0,
            SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER);
        scale = static_cast<float>(GetDpiForWindow(window)) / 96.0f;
        if (scale <= 0.0f) scale = 1.0f;

        const int width = static_cast<int>(std::lround(WidthDip() * scale));
        const int height = static_cast<int>(std::lround(HeightDip() * scale));
        // Preference: below the anchor, left aligned with it, then flip up or left
        // when the work area has no room.
        int left = anchor.left;
        int top = anchor.bottom + static_cast<int>(std::lround(4 * scale));
        if (top + height > work.bottom) top = anchor.top - height - static_cast<int>(std::lround(4 * scale));
        top = (std::max)(static_cast<int>(work.top), (std::min)(top, static_cast<int>(work.bottom) - height));
        left = (std::max)(static_cast<int>(work.left), (std::min)(left, static_cast<int>(work.right) - width));
        if (diagnosticOffscreen)
        {
            left = GetSystemMetrics(SM_XVIRTUALSCREEN) - width - 1000;
            top = GetSystemMetrics(SM_YVIRTUALSCREEN) - height - 1000;
        }
        SetWindowPos(window, HWND_TOPMOST, left, top, width, height, SWP_NOACTIVATE);
    }

    CardPopup::CardPopup() : impl(std::make_unique<Impl>()) { }
    CardPopup::~CardPopup() { Destroy(); }

    bool CardPopup::Create(HINSTANCE instance, const CardEnvironment& environment)
    {
        impl->instance = instance;
        impl->environment = environment;
        impl->graphics = environment.graphics;
        if (impl->window) { ApplyEnvironment(environment); return true; }

        WNDCLASSEXW definition{ sizeof(definition) };
        definition.lpfnWndProc = [](HWND window, UINT message, WPARAM keys, LPARAM position) -> LRESULT
        {
            auto* self = reinterpret_cast<Impl*>(GetWindowLongPtrW(window, GWLP_USERDATA));
            if (!self) return DefWindowProcW(window, message, keys, position);
            switch (message)
            {
            case MotionCompleted:
                if (self->transition.Complete(keys) && !self->visible) ShowWindow(window, SW_HIDE);
                return 0;
            case WM_NCHITTEST:
                if (!self->visible) return HTTRANSPARENT;
                break;
            case WM_ERASEBKGND: return 1;
            case WM_PAINT:
            {
                PAINTSTRUCT paint{};
                BeginPaint(window, &paint);
                EndPaint(window, &paint);
                self->Paint();
                return 0;
            }
            case WM_GETOBJECT:
                return self->accessibility.OnGetObject(keys, position);
            case WM_DPICHANGED:
            {
                self->scale = static_cast<float>(HIWORD(keys)) / 96.0f;
                self->transition.Set(self->visible, self->scale);
                if (!self->visible) ShowWindow(window, SW_HIDE);
                const auto* suggested = reinterpret_cast<const RECT*>(position);
                SetWindowPos(window, nullptr, suggested->left, suggested->top,
                    static_cast<int>(std::lround(self->WidthDip() * self->scale)),
                    static_cast<int>(std::lround(self->HeightDip() * self->scale)),
                    SWP_NOACTIVATE | SWP_NOZORDER);
                self->Paint();
                return 0;
            }
            case WM_MOUSEACTIVATE:
                // The popup never takes activation away from the user's app.
                return MA_NOACTIVATE;
            case WM_MOUSEMOVE:
            {
                TRACKMOUSEEVENT tracking{ sizeof(tracking), TME_LEAVE, window, 0 };
                TrackMouseEvent(&tracking);
                const int index = self->ItemAt(GET_Y_LPARAM(position) / self->scale);
                if (index != self->hot) { self->hot = index; self->Paint(); }
                return 0;
            }
            case WM_MOUSELEAVE:
                self->hot = -1;
                self->Paint();
                return 0;
            case WM_LBUTTONDOWN:
            {
                const int index = self->ItemAt(GET_Y_LPARAM(position) / self->scale);
                if (index >= 0 && self->items[static_cast<size_t>(index)].enabled)
                {
                    SetCapture(window);
                    self->pressed = index;
                    self->selected = index;
                    self->Paint();
                }
                return 0;
            }
            case WM_LBUTTONUP:
            {
                const POINT point{GET_X_LPARAM(position), GET_Y_LPARAM(position)};
                RECT client{}; GetClientRect(window, &client);
                const int index = self->ItemAt(point.y / self->scale);
                const bool activate = GetCapture() == window && PtInRect(&client, point) &&
                    index >= 0 && index == self->pressed && self->items[static_cast<size_t>(index)].enabled;
                self->pressed = -1;
                if (GetCapture() == window) ReleaseCapture();
                if (activate && self->activate) self->activate();
                return 0;
            }
            case WM_CAPTURECHANGED:
            case WM_CANCELMODE:
                self->pressed = -1;
                if (message == WM_CANCELMODE && GetCapture() == window) ReleaseCapture();
                return 0;
            case WM_MOUSEWHEEL:
                if (self->wheelHandler && self->wheelHandler({GET_X_LPARAM(position), GET_Y_LPARAM(position)},
                    GET_WHEEL_DELTA_WPARAM(keys))) return 0;
                self->firstVisible = (std::max)(0, (std::min)(
                    static_cast<int>(self->items.size()) - self->VisibleRows(),
                    self->firstVisible + (GET_WHEEL_DELTA_WPARAM(keys) > 0 ? -1 : 1)));
                self->Paint();
                return 0;
            default:
                break;
            }
            return DefWindowProcW(window, message, keys, position);
        };
        definition.hInstance = instance;
        definition.lpszClassName = ClassName;
        RegisterClassExW(&definition);
        impl->window = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP,
            ClassName, L"", WS_POPUP, 0, 0, 10, 10, nullptr, nullptr, instance, nullptr);
        if (!impl->window) return false;
        SetWindowLongPtrW(impl->window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(impl.get()));
        ApplyEnvironment(environment);
        return true;
    }

    void CardPopup::Destroy()
    {
        if (!impl) return;
        impl->transition.Detach();
        impl->accessibility.Detach();
        impl->visible = false;
        if (impl->target)
        {
            try { impl->target.Root(nullptr); impl->target.Close(); } catch (...) { }
            impl->target = nullptr;
        }
        impl->root = nullptr;
        impl->background = nullptr; impl->edge = nullptr; impl->clip = nullptr;
        impl->captureExclusion.Restore();
        impl->glass.Release(); impl->controls.Release(); impl->controlsAttached = false;
        impl->motion = nullptr;
        impl->content = nullptr;
        impl->boundSurface = nullptr;
        impl->device = nullptr;
        impl->compositor = nullptr;
        if (impl->window)
        {
            DestroyWindow(impl->window);
            impl->window = nullptr;
        }
        impl->surface.Release();
        impl->items.clear();
    }

    void CardPopup::ApplyEnvironment(const CardEnvironment& environment)
    {
        impl->environment = environment;
        impl->materialDirty = true; impl->cachedWidth = 0;
        impl->graphics = environment.graphics;
        if (!impl->window || !environment.compositor || !environment.device) return;
        if (impl->device != environment.device || impl->compositor != environment.compositor)
        {
            if (impl->background) impl->background.Children().RemoveAll();
            if (impl->edge) impl->edge.Brush(nullptr);
            if (impl->controlsAttached) impl->motion.Children().Remove(impl->controls.Visual());
            impl->controlsAttached = false; impl->controls.Release(); impl->glass.Release();
            impl->surface.Release();
            impl->boundSurface = nullptr;
            if (impl->content) impl->content.Brush(nullptr);
        }
        if (impl->compositor != environment.compositor || !impl->root)
        {
            impl->compositor = environment.compositor;
            impl->device = environment.device;
            impl->root = impl->compositor.CreateSpriteVisual();
            impl->root.Clip(impl->compositor.CreateInsetClip());
            impl->motion = impl->compositor.CreateContainerVisual();
            impl->motion.RelativeSizeAdjustment({ 1.0f, 1.0f });
            impl->clip = impl->compositor.CreateRoundedRectangleGeometry();
            impl->motion.Clip(impl->compositor.CreateGeometricClip(impl->clip));
            impl->background = impl->compositor.CreateContainerVisual();
            impl->background.RelativeSizeAdjustment({1, 1});
            impl->edge = impl->compositor.CreateSpriteVisual();
            impl->edge.RelativeSizeAdjustment({1, 1});
            impl->motion.Children().InsertAtTop(impl->background);
            impl->motion.Children().InsertAtTop(impl->edge);
            impl->content = impl->compositor.CreateSpriteVisual();
            impl->content.RelativeSizeAdjustment({ 1.0f, 1.0f });
            impl->motion.Children().InsertAtTop(impl->content);
            impl->root.Children().InsertAtTop(impl->motion);
            impl->transition.Bind(impl->motion, impl->visible, impl->scale);
            winrt::Windows::UI::Composition::Desktop::DesktopWindowTarget created{ nullptr };
            const auto interop = impl->compositor.as<ABI::Windows::UI::Composition::Desktop::ICompositorDesktopInterop>();
            if (impl->target)
            {
                impl->target.Root(nullptr);
                impl->target.Close();
                impl->target = nullptr;
            }
            winrt::check_hresult(interop->CreateDesktopWindowTarget(impl->window, TRUE,
                reinterpret_cast<ABI::Windows::UI::Composition::Desktop::IDesktopWindowTarget**>(
                    winrt::put_abi(created))));
            impl->target = created;
            impl->target.Root(impl->root);
        }
        impl->device = environment.device;
        if (environment.reducedMotion || environment.highContrast)
        {
            impl->transition.Set(impl->visible, impl->scale);
            if (!impl->visible) ShowWindow(impl->window, SW_HIDE);
        }
        if (impl->visible) impl->Paint();
    }

    void CardPopup::Show(const std::wstring& menu, const std::vector<Layout::Region>& items, RECT anchor,
        bool diagnosticOffscreen)
    {
        if (!impl->window) return;
        impl->accessibility.Detach();
        impl->menu = menu;
        impl->items = items;
        impl->cachedWidth = 0;
        impl->selected = -1;
        for (size_t index = 0; index < items.size(); ++index)
        {
            if (!items[index].enabled) continue;
            if (impl->selected < 0 || items[index].selected) impl->selected = static_cast<int>(index);
            if (items[index].selected) break;
        }
        impl->hot = -1;
        impl->pressed = -1;
        impl->firstVisible = (std::max)(0, impl->selected - impl->VisibleRows() + 1);
        impl->visible = true;
        const POINT anchorPoint{ anchor.left, anchor.top };
        impl->Place(anchorPoint, anchor, diagnosticOffscreen);
        impl->Paint();
        auto* self = impl.get();
        impl->accessibility.Attach(impl->window, menu,
            [self]() -> const Layout::Table& { return self->regions; },
            [self] { return self->scale; }, {},
            [self](const Layout::Region& region, const std::wstring&)
            {
                const int index = region.id - 1;
                if (index < 0 || index >= static_cast<int>(self->items.size()) ||
                    !self->items[static_cast<size_t>(index)].enabled) return;
                self->selected = index;
                if (self->activate) self->activate();
            }, {}, [self](int id)
            {
                const int index = id - 1;
                if (index < 0 || index >= static_cast<int>(self->items.size())) return;
                self->selected = index;
                self->firstVisible = (std::max)(0, index - self->VisibleRows() + 1);
                self->Paint();
            });
        EnableWindow(impl->window, TRUE);
        EnableLiveBackdrop(impl->environment.allowLiveCapture && !diagnosticOffscreen && impl->glassActive);
        impl->Animate();
        ShowWindow(impl->window, SW_SHOWNOACTIVATE);
    }

    void CardPopup::Hide(bool animate)
    {
        if (!impl->visible)
        {
            if (!animate) impl->Animate(false);
            return;
        }
        impl->visible = false;
        impl->pressed = -1;
        if (GetCapture() == impl->window) ReleaseCapture();
        impl->accessibility.Detach();
        impl->regions.Clear();
        impl->items.clear();
        impl->selected = -1;
        impl->menu.clear();
        EnableWindow(impl->window, FALSE);
        impl->Animate(animate);
    }

    HWND CardPopup::Handle() const { return impl->window; }
    bool CardPopup::HasLiquidGlass() const { return impl->glassActive; }
    HRESULT CardPopup::MaterialResult() const { return impl->glass.LastResult(); }
    const std::wstring& CardPopup::MaterialDiagnostic() const { return impl->glass.Diagnostic(); }
    bool CardPopup::LiveBackdropActive() const { return impl->glassActive && impl->glass.LiveActive(); }
    uint64_t CardPopup::BackdropFrameCount() const { return impl->glass.RenderedFrames(); }

    bool CardPopup::EnableLiveBackdrop(bool enabled, bool sessionScoped, bool preserveGlass)
    {
        if (enabled && impl->glassActive && impl->environment.allowLiveCapture)
            return impl->captureExclusion.Enable(impl->window, sessionScoped);
        if (preserveGlass) impl->glass.FreezeBackdrop();
        else { impl->controls.ClearBackdrop(); impl->glass.ClearBackdrop(); }
        impl->captureExclusion.Restore();
        return !enabled;
    }

    bool CardPopup::RenderBackdrop(const BackdropFrame& frame)
    {
        if (!impl->glassActive || !impl->captureExclusion.Active()) return false;
        try
        {
            RECT sampleBounds = Bounds();
            // The visual moves inside a fixed HWND. Apply the same translation that ItemAt subtracts.
            if (impl->transition.Running())
                OffsetRect(&sampleBounds, 0, static_cast<int>(std::lround(impl->transition.OffsetDip() * impl->scale)));
            if (!impl->glass.RenderBackdrop(*impl->graphics, impl->compositor, impl->device, frame, sampleBounds)) return false;
            return impl->controls.RenderBackdrop(*impl->graphics, impl->compositor, impl->device,
                impl->glass.Scene(), impl->glass.SceneRevision());
        }
        catch (...) { return false; }
    }

    bool CardPopup::Visible() const { return impl->visible; }
    const std::wstring& CardPopup::Menu() const { return impl->menu; }

    RECT CardPopup::CaptureBounds() const
    {
        auto bounds = Bounds();
        if (IsRectEmpty(&bounds)) return {};
        bounds.top -= static_cast<LONG>(std::ceil(CardMotion::TravelDip * impl->scale));
        const int margin = LiquidGlassBrush::SamplingMargin(impl->scale);
        InflateRect(&bounds, margin, margin);
        return bounds;
    }

    RECT CardPopup::Bounds() const
    {
        RECT bounds{};
        if (impl->window) GetWindowRect(impl->window, &bounds);
        return bounds;
    }

    bool CardPopup::Contains(POINT pixels) const
    {
        if (!impl->visible) return false;
        const RECT bounds = Bounds();
        return pixels.x >= bounds.left && pixels.x < bounds.right &&
            pixels.y >= bounds.top && pixels.y < bounds.bottom;
    }

    int CardPopup::HitTest(POINT pixels) const
    {
        if (!impl->visible) return -1;
        const RECT bounds = Bounds();
        if (pixels.x < bounds.left || pixels.x >= bounds.right ||
            pixels.y < bounds.top || pixels.y >= bounds.bottom) return -1;
        return impl->ItemAt((pixels.y - bounds.top) / impl->scale);
    }

    void CardPopup::MoveSelection(int delta)
    {
        if (impl->items.empty()) return;
        const int count = static_cast<int>(impl->items.size());
        if (!delta) return;
        int next = impl->selected + (delta > 0 ? 1 : -1);
        while (next >= 0 && next < count && !impl->items[static_cast<size_t>(next)].enabled)
            next += delta > 0 ? 1 : -1;
        if (next < 0 || next >= count) return;
        impl->selected = next;
        const int rows = impl->VisibleRows();
        if (next < impl->firstVisible) impl->firstVisible = next;
        else if (next >= impl->firstVisible + rows) impl->firstVisible = next - rows + 1;
        impl->Paint();
    }

    int CardPopup::ActivateSelected() const
    {
        return impl->selected >= 0 && impl->selected < static_cast<int>(impl->items.size()) &&
            impl->items[static_cast<size_t>(impl->selected)].enabled ? impl->selected : -1;
    }

    int CardPopup::Selected() const { return impl->selected; }

    const std::vector<Layout::Region>& CardPopup::Items() const { return impl->items; }

    void CardPopup::SetActivation(std::function<void()> callback) { impl->activate = std::move(callback); }
    void CardPopup::SetWheelHandler(std::function<bool(POINT, int)> callback) { impl->wheelHandler = std::move(callback); }

    void CardPopup::Wheel(int delta)
    {
        if (impl->items.empty()) return;
        impl->firstVisible = (std::max)(0, (std::min)(
            static_cast<int>(impl->items.size()) - impl->VisibleRows(),
            impl->firstVisible + (delta > 0 ? -1 : 1)));
        impl->Paint();
    }
}
