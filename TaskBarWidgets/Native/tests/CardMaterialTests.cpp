#include "CardPch.h"
#include "CardMaterial.h"
#include "CardIcons.h"
#include "CardBackdropCapture.h"
#include "CardWindow.h"
#include "CardProtocol.h"
#include <winrt/Windows.Data.Json.h>
#include <iostream>
#include <limits>
#include <sstream>
#include <stdexcept>

namespace
{
    using namespace Cards;
    using namespace winrt::Windows::UI::Composition;

    void RequireMaterial(bool condition, const char* message)
    {
        if (!condition) throw std::runtime_error(message);
    }

    void RequireMaterialResult(bool condition, HRESULT result, const char* message)
    {
        if (condition && SUCCEEDED(result)) return;
        std::ostringstream text;
        text << message << " HRESULT=0x" << std::hex << static_cast<unsigned long>(result);
        throw std::runtime_error(text.str());
    }

    void CheckMaterialProtocol()
    {
        using namespace winrt::Windows::Data::Json;
        Snapshot snapshot;
        long long revision = 0;
        // Serialize a real JSON frame and pass it through the public wire parser.
        for (const auto* id : { L"Mica", L"LiquidGlass", L"Solid" })
        for (double blur : { 0., .35, 1. })
        {
            JsonObject config;
            config.Insert(L"material", JsonValue::CreateStringValue(id));
            config.Insert(L"glassBlur", JsonValue::CreateNumberValue(blur));
            config.Insert(L"glassStrength", JsonValue::CreateNumberValue(1 - blur));
            config.Insert(L"glassOpacity", JsonValue::CreateNumberValue(.57));
            config.Insert(L"revision", JsonValue::CreateNumberValue(static_cast<double>(++revision)));
            JsonObject payload; payload.Insert(L"quickCards", config);
            JsonObject frame;
            frame.Insert(L"version", JsonValue::CreateNumberValue(1));
            frame.Insert(L"type", JsonValue::CreateStringValue(L"command"));
            frame.Insert(L"action", JsonValue::CreateStringValue(L"cardSnapshot"));
            frame.Insert(L"payload", payload);
            const auto message = Protocol::Parse(winrt::to_string(frame.Stringify()));
            Protocol::Changes changes;
            RequireMaterial(message.hasPayload && Protocol::ApplySnapshot(snapshot, message.payloadJson, changes) &&
                changes.config && snapshot.config.revision == revision &&
                std::wstring(IdOf(snapshot.config.material.kind)) == id && snapshot.config.material.glassBlur == blur &&
                std::abs(snapshot.config.material.glassStrength - (1 - blur)) < 1e-6 &&
                std::abs(snapshot.config.material.glassOpacity - .57) < 1e-6,
                "serialized material/blur/revision must reach the native snapshot");
            for (auto oldRevision : { revision, revision - 1 })
            {
                Protocol::Changes stale;
                const auto old = L"{\"quickCards\":{\"revision\":" + std::to_wstring(oldRevision) +
                    L",\"material\":\"unknown\",\"glassBlur\":-9}}";
                RequireMaterial(Protocol::ApplySnapshot(snapshot, old, stale) && !stale.config &&
                    snapshot.config.revision == revision && std::wstring(IdOf(snapshot.config.material.kind)) == id &&
                    snapshot.config.material.glassBlur == blur, "stale material must not replace newer settings");
            }
        }
        struct Case { const wchar_t* fields; MaterialKind kind; double blur; };
        for (const auto& item : {
            Case{ L"", MaterialKind::Mica, .35 }, // Legacy sender.
            Case{ L",\"material\":\"future-material\",\"glassBlur\":0.7", MaterialKind::Mica, .7 },
            Case{ L",\"material\":42,\"glassBlur\":\"bad\"", MaterialKind::Mica, .35 },
            Case{ L",\"material\":null,\"glassBlur\":null", MaterialKind::Mica, .35 },
            Case{ L",\"material\":\"LiquidGlass\",\"glassBlur\":-4", MaterialKind::LiquidGlass, 0 },
            Case{ L",\"material\":\"LiquidGlass\",\"glassBlur\":4", MaterialKind::LiquidGlass, 1 } })
        {
            Protocol::Changes changes;
            RequireMaterial(Protocol::ApplySnapshot(snapshot, L"{\"quickCards\":{\"revision\":" +
                std::to_wstring(++revision) + item.fields + L"}}", changes) && changes.config &&
                snapshot.config.material.kind == item.kind && snapshot.config.material.glassBlur == item.blur,
                "legacy/unknown/ill-typed material fields must use safe defaults and bounded blur");
        }
        for (double invalid : { std::numeric_limits<double>::quiet_NaN(),
            std::numeric_limits<double>::infinity(), -std::numeric_limits<double>::infinity() })
        {
            MaterialSettings settings;
            settings.Set(L"LiquidGlass", invalid, invalid, invalid);
            RequireMaterial(settings.kind == MaterialKind::LiquidGlass && settings.glassBlur == .35 &&
                settings.glassStrength == .70 && settings.glassOpacity == 1,
                "non-finite material blur must use the default");
        }
        Protocol::ResetRevisions(snapshot);
        Protocol::Changes restarted;
        RequireMaterial(Protocol::ApplySnapshot(snapshot,
            LR"({"quickCards":{"revision":0,"material":"LiquidGlass","glassBlur":1}})", restarted) &&
            restarted.config && snapshot.config.revision == 0 && snapshot.config.material.kind == MaterialKind::LiquidGlass &&
            snapshot.config.material.glassBlur == 1 && snapshot.config.material.glassStrength == .70 &&
            snapshot.config.material.glassOpacity == 1, "backend restart must accept material revision zero");
    }

    void CheckGlassGraph(const Compositor& compositor)
    {
        // Deliberately bypass EffectsEnabled: disabled desktop transparency must
        // not hide an unsupported effect factory or failed fallback creation.
        LiquidGlassBrush glass;
        ContainerVisual cachedVisual{ nullptr };
        CompositionBrush cachedBlur{ nullptr };
        for (bool dark : { false, true })
        for (float scale : { 1.f, 1.25f, 2.f })
        {
            const bool created = glass.Update(compositor, 384 * scale, 248 * scale, scale, {}, dark);
            if (!created) std::wcerr << L"Glass: " << glass.Diagnostic() << std::endl;
            RequireMaterialResult(created, glass.LastResult(), "create real glass factory and fallback");
            const auto brush = glass.Brush();
            const auto visual = glass.Visual();
            RequireMaterial(brush && visual, "successful material must expose its visual, blur and rim");
            if (cachedVisual)
                RequireMaterial(visual == cachedVisual && brush == cachedBlur,
                    "theme/DPI changes must retain the material visual and base Gaussian");
            cachedVisual = visual; cachedBlur = brush;
            std::vector<Visual> layers;
            for (const auto& child : visual.Children()) layers.push_back(child);
            RequireMaterial(layers.size() == 2 && layers.front().as<SpriteVisual>().Brush() == brush &&
                layers.back().try_as<ShapeVisual>(), "base blur and a single vector fallback");
            const auto fallback = layers.back().as<ShapeVisual>();
            const auto shape = fallback.Shapes().GetAt(0).as<CompositionSpriteShape>();
            for (auto stop : shape.StrokeBrush().as<CompositionLinearGradientBrush>().ColorStops())
            {
                const auto c = stop.Color();
                RequireMaterial(c.R == 255 && c.G == 255 && c.B == 255, "fallback has white-only reflections");
            }
            const auto effect = brush.as<CompositionEffectBrush>();
            const auto outline = shape.Geometry().as<CompositionRoundedRectangleGeometry>();
            RequireMaterial(bool(effect.GetSourceParameter(L"Backdrop").try_as<CompositionBackdropBrush>()),
                "base Gaussian must sample a raw backdrop, never an effect brush");
            for (double blur : { 0., 1., .35, 0., 1. })
            {
                const bool updated = glass.Update(compositor, 416 * scale, 310 * scale, scale, {MaterialKind::LiquidGlass, blur}, dark);
                RequireMaterialResult(updated, glass.LastResult(), "repeat/resize glass graph");
                RequireMaterial(glass.Visual() == visual && glass.Brush() == brush,
                    "blur and size updates must reuse the graph brush and fallback geometry");
                RequireMaterial(std::abs(outline.Size().x + shape.StrokeThickness() - 416 * scale) < .01f &&
                    std::abs(outline.Size().y + shape.StrokeThickness() - 310 * scale) < .01f,
                    "fallback outline follows the complete card after resize");
                int layerIndex = 0;
                for (const auto& child : visual.Children())
                {
                    RequireMaterial(layerIndex < static_cast<int>(layers.size()) && child == layers[layerIndex],
                        "resize/blur must retain material layer identities and order");
                    ++layerIndex;
                }
                RequireMaterial(layerIndex == static_cast<int>(layers.size()), "material layers must not disappear on update");
                float amount = -1;
                RequireMaterial(effect.Properties().TryGetScalar(L"Blur.Amount", amount) == CompositionGetValueStatus::Succeeded &&
                    std::abs(amount - static_cast<float>(24 * blur * scale)) < .001f,
                    "blur endpoints must update the actual effect property");
            }
        }
        glass.Release();
        RequireMaterial(!glass.Visual() && !glass.Brush(), "release must detach glass resources");
        const bool recreated = glass.Update(compositor, 384, 248, 1, {}, true);
        RequireMaterialResult(recreated, glass.LastResult(), "recreate released graph");
    }

    int Descendants(const ContainerVisual& root)
    {
        int count = 0;
        for (const auto& child : root.Children())
        {
            ++count;
            if (const auto container = child.try_as<ContainerVisual>()) count += Descendants(container);
        }
        return count;
    }

    void CheckGlassControlGraph(Graphics& graphics, const Compositor& compositor, const CompositionGraphicsDevice& device)
    {
        using Kind = GlassControl::Kind;
        GlassControls glass;
        std::vector<GlassControl> descriptions(Layout::TrafficWeeks * 7);
        for (int i = 0; i < static_cast<int>(descriptions.size()); ++i)
        {
            auto& cell = descriptions[i];
            cell.kind = Kind::Cell;
            cell.id = 1000 + i;
            float x = i / 7 * 23.f, y = i % 7 * 23.f;
            cell.bounds = {x, y, x + 19, y + 19};
            cell.radius = 4;
        }
        const auto update = [&](float scale = 1, bool dark = false, bool reduced = false)
        {
            glass.Update(graphics, compositor, device, descriptions, scale, dark, reduced);
            return Descendants(glass.Visual());
        };
        const int cells = update();
        const auto root = glass.Visual();
        std::cout << "Glass calendar: " << descriptions.size() << " cells, " << cells << " descendant visuals.\n";
        RequireMaterial(root.Children().Count() == descriptions.size() && cells <= 4 * descriptions.size(),
            "heatmap cells must not allocate rail, icon, sample or segment visuals");
        auto original = root.Children().First().Current();
        descriptions[4].hover = .4f;
        RequireMaterial(update(1.5f, true) == cells && original == root.Children().First().Current(),
            "theme, scale and hover keep heatmap objects");
        descriptions.resize(1);
        auto& d = descriptions[0];
        d.kind = Kind::Thumb; d.track = {0, 8, 170, 12};
        d.trackColor = {.5f, .6f, .7f, 1}; d.fillColor = {.2f, .4f, .8f, 1};
        const int empty = update();
        d.ratio = .6f;
        const int filled = update();
        d.pressed = true;
        const int pressed = update();
        RequireMaterial(empty > 4 && filled == empty + 1 && pressed > filled,
            "the filled rail and pressed sample appear only when used");
        glass.ClearBackdrop();
        d.ratio = 0;
        update(1.25f, true, true);
        d.pressed = false;
        d.track = {};
        RequireMaterial(update() == 4, "removing a rail also removes its pressed fallback");
        d.kind = Kind::Toggle; d.on = true; d.track = {0, 0, 48, 20}; d.ratio = 1;
        d.glyph = static_cast<int>(Glyph::Play);
        const int icon = update();
        d.glyph = -1;
        RequireMaterial(update() == icon - 1, "removing an icon releases its visual");
        d.kind = Kind::Segment; d.track = {};
        RequireMaterial(update() == 5, "only a segment needs a separate pulse container");
        d.bounds.left += 1;
        update();
        d.kind = Kind::Cell;
        RequireMaterial(update() == 4 && root.Children().Count() == 1,
            "changing a control kind in place retires the old animation tree");
        descriptions.clear();
        RequireMaterial(update() == 0, "all retired controls are removed");
        glass.Release();
        RequireMaterial(!glass.Visual(), "release detaches the entire graph");
    }

    std::vector<uint8_t> ReadCellPixels(ID2D1DeviceContext* context, ID2D1Bitmap1* image)
    {
        const auto size = image->GetPixelSize();
        Microsoft::WRL::ComPtr<ID2D1Bitmap1> readback;
        winrt::check_hresult(context->CreateBitmap(size, nullptr, 0,
            D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_CPU_READ | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                image->GetPixelFormat(), 96, 96), &readback));
        winrt::check_hresult(readback->CopyFromBitmap(nullptr, image, nullptr));
        const size_t stride = size.width * 4;
        std::vector<uint8_t> pixels(stride * size.height);
        D2D1_MAPPED_RECT mapped{};
        winrt::check_hresult(readback->Map(D2D1_MAP_OPTIONS_READ, &mapped));
        for (size_t y = 0; y < size.height; ++y)
            std::copy_n(mapped.bits + y * mapped.pitch, stride, pixels.data() + y * stride);
        winrt::check_hresult(readback->Unmap());
        return pixels;
    }

    void CheckCellAtlasPixels(Graphics& graphics, const CompositionGraphicsDevice& device,
        ID2D1Bitmap1* source, const std::vector<GlassControl>& cells, float scale, bool dark)
    {
        const auto& first = cells.front();
        CellLensGrid grid;
        grid.scale = scale;
        grid.width = static_cast<int>(std::ceil((first.bounds.right - first.bounds.left) * scale));
        grid.height = static_cast<int>(std::ceil((first.bounds.bottom - first.bounds.top) * scale));
        grid.radius = first.radius * scale;
        for (const auto& cell : cells)
            grid.origins.push_back({cell.bounds.left * scale, cell.bounds.top * scale});
        RefractionSurface atlas;
        const bool ready = atlas.RenderCells(graphics, device, source, grid);
        RequireMaterialResult(ready, atlas.LastResult(), "render calendar atlas from synthetic pixels");
        const auto pixels = ReadCellPixels(graphics.ResourceContext(), atlas.Scene());
        const auto stride = atlas.Scene()->GetPixelSize().width * 4;
        // Compare opposite edges, both sides of a column boundary and a
        // central date against the original single-control optical path.
        RefractionSurface reference;
        for (const int index : {0, 6, 7, 38, static_cast<int>(cells.size()) - 1})
        {
            const auto p = grid.origins[index];
            const bool rendered = reference.Render(graphics, device, source,
                D2D1::Matrix3x2F::Translation(-p.x, -p.y), grid.width, grid.height,
                grid.radius, scale, dark, grid.optics, &cells[index]);
            RequireMaterialResult(rendered, reference.LastResult(), "render reference cell");
            const auto original = ReadCellPixels(graphics.ResourceContext(), reference.Scene());
            RequireMaterial(original[(grid.height / 2 * grid.width + grid.width / 2) * 4 + 3] >= 250,
                "reference cell must contain the opaque synthetic scene");
            const auto tile = grid.Tile(index);
            int maxDelta = 0, totalDelta = 0;
            for (int y = -1; y <= grid.height; ++y)
                for (int x = -1; x <= grid.width; ++x)
                {
                    const auto offset = (static_cast<int>(tile.y) + y) * stride +
                        (static_cast<int>(tile.x) + x) * 4;
                    if (x < 0 || y < 0 || x == grid.width || y == grid.height)
                    {
                        RequireMaterial(pixels[offset + 3] == 0, "adjacent atlas tiles require transparent gutters");
                        continue;
                    }
                    for (int channel = 0; channel < 4; ++channel)
                    {
                        const int delta = std::abs(pixels[offset + channel] -
                            original[(y * grid.width + x) * 4 + channel]);
                        maxDelta = std::max(maxDelta, delta);
                        totalDelta += delta;
                    }
                }
            // Allow small UNORM/filtering differences from changing texture size.
            RequireMaterial(maxDelta <= 6 && totalDelta <= grid.width * grid.height * 4,
                "batched cell must preserve the individual lens, blur, tint and seven-tap dispersion");
        }
        const auto handle = atlas.Handle();
        std::swap(grid.origins[0], grid.origins[38]);
        RequireMaterial(atlas.RenderCells(graphics, device, source, grid) && atlas.Handle() == handle,
            "refresh must reuse the drawing surface");
        const auto moved = ReadCellPixels(graphics.ResourceContext(), atlas.Scene());
        const auto center = [&](int index)
        {
            const auto p = grid.Tile(index);
            return (static_cast<int>(p.y) + grid.height / 2) * stride +
                (static_cast<int>(p.x) + grid.width / 2) * 4;
        };
        for (int channel = 0; channel < 4; ++channel)
            RequireMaterial(std::abs(moved[center(0) + channel] - pixels[center(38) + channel]) <= 3 &&
                std::abs(moved[center(7) + channel] - pixels[center(7) + channel]) <= 3,
                "reused input must update a moved cell without contaminating another tile");
        RequireMaterial(!atlas.RenderCells(graphics, device, nullptr, grid) &&
            !atlas.Scene() && !atlas.Handle(), "failed atlas must discard retained images");
    }

    void CheckCellAtlas(Graphics& graphics, const Compositor& compositor, const CompositionGraphicsDevice& device)
    {
        constexpr int width = 720, height = 368;
        std::vector<uint8_t> pixels(width * height * 4);
        for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
            {
                const auto offset = (y * width + x) * 4;
                pixels[offset] = static_cast<uint8_t>((x * 17 + y * 5) & 255);
                pixels[offset + 1] = (x / 3 + y / 5) % 2 ? 10 : 245;
                pixels[offset + 2] = static_cast<uint8_t>((x * 7 + y * 19) & 255);
                pixels[offset + 3] = 255;
            }
        const auto makeSource = [&]()
        {
            Microsoft::WRL::ComPtr<ID2D1Bitmap1> bitmap;
            winrt::check_hresult(graphics.ResourceContext()->CreateBitmap(D2D1::SizeU(width, height),
                pixels.data(), width * 4, D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                    D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96), &bitmap));
            return bitmap;
        };
        auto source = makeSource();
        for (const int weeks : {Layout::TrafficWeeks, 12})
        {
            const float size = weeks == 12 ? 21.f : 19.f;
            std::vector<GlassControl> cells(weeks * 7);
            for (int i = 0; i < static_cast<int>(cells.size()); ++i)
            {
                auto& cell = cells[i];
                cell.kind = GlassControl::Kind::Cell;
                cell.id = 1000 + i;
                const float x = i / 7 * (size + 4.f) + .25f, y = i % 7 * (size + 4.f) + .5f;
                cell.bounds = {x, y, x + size, y + size};
                cell.radius = weeks == 12 ? 4.f : 4.5f;
                cell.fillColor = {0, 0, 0, 0};
            }
            for (float scale : {1.f, 1.25f, 2.f})
                CheckCellAtlasPixels(graphics, device, source.Get(), cells, scale, scale != 1.f);

            GlassControls glass;
            uint64_t revision = 1;
            const auto render = [&](float scale = 1.f, bool dark = false, bool reduced = false)
            {
                glass.Update(graphics, compositor, device, cells, scale, dark, reduced);
                RequireMaterial(glass.RenderBackdrop(graphics, compositor, device, source.Get(), revision),
                    "render live calendar controls");
                return GlassRenderStats().lastControlRefresh;
            };
            RequireMaterial(render() == 1, "one optical pass and upload for the full resting calendar");
            RequireMaterial(glass.RenderBackdrop(graphics, compositor, device, source.Get(), revision) &&
                GlassRenderStats().lastControlRefresh == 0, "unchanged scene reuses every lens without a layout pass");
            Microsoft::WRL::ComPtr<ID2D1Bitmap1> another;
            winrt::check_hresult(graphics.ResourceContext()->CreateBitmap(source->GetPixelSize(), pixels.data(), width * 4,
                D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE, source->GetPixelFormat(), 96, 96), &another));
            RequireMaterial(glass.RenderBackdrop(graphics, compositor, device, another.Get(), revision) &&
                GlassRenderStats().lastControlRefresh == 1, "new source identity with the same revision refreshes the atlas");
            RequireMaterial(glass.RenderBackdrop(graphics, compositor, device, source.Get(), revision) &&
                GlassRenderStats().lastControlRefresh == 1, "returning to the first source refreshes the atlas");
            std::vector<ContainerVisual> panels;
            std::vector<SpriteVisual> lenses;
            std::vector<CompositionSpriteShape> rims;
            for (const auto& child : glass.Visual().Children())
            {
                auto panel = child.as<ContainerVisual>().Children().First().Current().as<ContainerVisual>();
                panels.push_back(panel);
                auto children = panel.Children().First();
                lenses.push_back(children.Current().as<SpriteVisual>());
                children.MoveNext();
                rims.push_back(children.Current().as<ShapeVisual>().Shapes().GetAt(0).as<CompositionSpriteShape>());
            }
            RequireMaterial(lenses.size() == cells.size(), "retain an independent visual for every cell");
            const auto brush = [&](size_t i) { return lenses[i].Brush().as<CompositionSurfaceBrush>(); };
            const auto shared = brush(0).Surface();
            const auto rim = rims[0].StrokeBrush().as<CompositionLinearGradientBrush>();
            RequireMaterial(shared && rim.ColorStops().GetAt(1).Color().R == 255 && rims[0].StrokeThickness() == 0 &&
                panels[0].ImplicitAnimations(), "light rim and motion must be active");
            for (size_t i = 0; i < cells.size(); ++i)
            {
                const auto view = brush(i);
                const auto offset = view.Offset();
                RequireMaterial(view.Surface() == shared && view.Stretch() == CompositionStretch::None &&
                    offset.x == -(1.f + (i / 7) * (size + 2)) && offset.y == -(1.f + (i % 7) * (size + 2)),
                    "each date must address its own native-resolution atlas region");
                RequireMaterial(rims[i].StrokeBrush() == rim && panels[i].ImplicitAnimations() ==
                    panels[0].ImplicitAnimations(), "share relative highlights and animation templates");
            }
            cells[3].focused = true;
            cells[3].fillColor = {.2f, .4f, .7f, .5f};
            cells[4].enabled = false;
            RequireMaterial(render() == 0 && rims[3].StrokeBrush().try_as<CompositionColorBrush>() &&
                rims[4].StrokeBrush() == rim, "selection, data and disabled state need no new optics");
            const auto resting = brush(3);
            cells[3].hover = .75f;
            RequireMaterial(render() == 1 && brush(3).Surface() != shared && brush(4).Surface() == shared,
                "only the hovered lens needs a variable-strength surface");
            const auto interactive = brush(3);
            cells[3].pressed = true;
            RequireMaterial(render() == 1 && render() == 0, "apply press immediately and reuse the result");
            cells[3].hover = 0.f; cells[3].pressed = false;
            RequireMaterial(render() == 0 && brush(3) == resting && brush(3).Surface() == shared,
                "release restores the warm tile and its existing view");
            // Simulate a new frame in the same bitmap, with no wall-clock sleeps.
            for (size_t i = 1; i < pixels.size(); i += 4) pixels[i] = static_cast<uint8_t>(255 - pixels[i]);
            winrt::check_hresult(source->CopyFromMemory(nullptr, pixels.data(), width * 4));
            ++revision;
            RequireMaterial(render() == 1 && render() == 0, "one atlas refresh per new scene revision");
            cells[18].hover = .6f;
            RequireMaterial(render() == 1 && brush(18) == interactive,
                "hover immediately samples the new frame using the single spare lens");
            ++revision;
            RequireMaterial(render() == 2, "an active lens and the atlas must follow the same revision");
            cells[18].hover = 0;
            RequireMaterial(render() == 0 && brush(18).Surface() == shared,
                "leaving immediately must return to the already-current tile");
            ++revision;
            RequireMaterial(render() == 1 && render() == 0, "a resting grid needs only one new pass");

            cells[18].hover = 1;
            RequireMaterial(render() == 1 && brush(18) == interactive, "reuse across separate hover gestures");
            cells[18].hover = 0; cells[2].hover = .5f;
            RequireMaterial(render() == 1 && brush(2) == interactive && brush(18).Surface() == shared,
                "reverse pointer traversal reuses the departing lens before rendering the next");
            cells[8].hover = .3f;
            RequireMaterial(render() == 1 && brush(8).Surface() != brush(2).Surface(),
                "overlapping hover fades need independent live lenses");
            const auto second = brush(8);
            cells[2].hover = cells[8].hover = 0;
            RequireMaterial(render() == 0 && brush(2).Surface() == shared && brush(8).Surface() == shared,
                "completed fades must restore both atlas tiles");
            cells[2].hover = cells[8].hover = .3f;
            RequireMaterial(render() == 2 && brush(2) == interactive && brush(8) != second,
                "retain at most one idle lens after overlapping fades");
            cells[2].hover = cells[8].hover = 0;
            RequireMaterial(render() == 0, "a current atlas needs no return draw");

            const auto bindings = GlassRenderStats().tileViewChanges;
            for (auto& cell : cells)
            {
                cell.bounds.left += 4; cell.bounds.right += 4;
                cell.bounds.top += 2; cell.bounds.bottom += 2;
            }
            RequireMaterial(render() == 1 && GlassRenderStats().tileViewChanges == bindings &&
                brush(3) == resting, "moving sample origins must not rewrite any atlas view");
            source = makeSource();
            RequireMaterial(render() == 1 && GlassRenderStats().tileViewChanges == bindings,
                "bitmap replacement invalidates pixels but keeps atlas views at the same revision");
            RequireMaterial(render(1.25f, true, true) == 1 && !panels[0].ImplicitAnimations() &&
                rims[0].StrokeBrush().as<CompositionLinearGradientBrush>().ColorStops().GetAt(1).Color().R == 255,
                "DPI, dark theme and reduced motion update together");
            const auto beforeSwap = GlassRenderStats().tileViewChanges;
            std::swap(cells[0], cells[7]);
            cells.pop_back();
            RequireMaterial(render(1.25f, true, true) == 1 && GlassRenderStats().tileViewChanges == beforeSwap + 2 &&
                brush(0).Offset().x == -(3.f + std::ceil(size * 1.25f)),
                "a sparse calendar swap only rebinds the two moved dates");
            cells[3].pressed = true;
            RequireMaterial(render(1.25f, true, true) == 1 && brush(3).Surface() != brush(0).Surface(),
                "reduced motion retains the pressed optics");
            glass.ClearBackdrop();
            RequireMaterial(!lenses[0].Brush() && !lenses[3].Brush(), "detach both resting and active lenses");
            cells[3].pressed = false;
            RequireMaterial(render(1.25f, true, true) == 1 && brush(0).Surface() != shared,
                "recovery must render into a new surface");
            cells[3].hover = .8f;
            RequireMaterial(render(1.25f, true, true) == 1, "prepare a cached lens for the hide path");
            const auto beforeHide = brush(3);
            cells[3].hover = 0;
            RequireMaterial(render(1.25f, true, true) == 0, "return the interaction lens to the cache");
            glass.ClearBackdrop();
            cells[3].hover = .8f;
            RequireMaterial(render(1.25f, true, true) == 2 && brush(3) != beforeHide,
                "hiding the group must release the idle lens alongside the atlas");
            cells[3].hover = 0;
            RequireMaterial(render() == 1 && panels[0].ImplicitAnimations() &&
                brush(0).Surface().as<CompositionDrawingSurface>().Size().Width == weeks * (size + 2),
                "downscale must shed the larger surface and restore motion");
        }
    }

    // The same glass must sample the same physical pixels regardless of how much
    // of the monitor is resident. Use a nonzero, negative desktop origin.
    void CheckCroppedRefraction(Graphics& graphics, const Compositor& compositor,
        const CompositionGraphicsDevice& device)
    {
        constexpr UINT width = 1640, height = 1232;
        constexpr RECT monitor{-1640, -128, 0, 1104};
        std::vector<uint32_t> pixels(width * height);
        for (unsigned i = 0; i < pixels.size(); ++i)
            pixels[i] = 0xff000000u | ((i * 2654435761u) & 0xffffffu);
        auto* context = graphics.ResourceContext();
        LiquidGlassBrush glass;
        uint64_t serial = 0;
        for (const float scale : {1.f, 1.5f, 2.f})
        {
            const RECT card{-1222, 226, -1222 + static_cast<int>(384 * scale), 226 + static_cast<int>(234 * scale)};
            RECT requested = card;
            const int margin = LiquidGlassBrush::SamplingMargin(scale);
            InflateRect(&requested, margin, margin);
            const auto region = BackdropDetail::PlanCopy(monitor, requested, {},
                DXGI_MODE_ROTATION_IDENTITY, width, height);
            RequireMaterial(region.cropped, "synthetic glass scene must exercise a real crop");
            const auto frame = [&](const BackdropDetail::CopyRegion& area) {
                BackdropFrame value;
                value.screenBounds = area.screenBounds;
                winrt::check_hresult(context->CreateBitmap(D2D1::SizeU(area.Width(), area.Height()),
                    pixels.data() + area.box.top * width + area.box.left, width * 4,
                    D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96),
                    &value.bitmap));
                return value;
            };
            auto full = frame(BackdropDetail::PlanCopy(monitor, monitor, {}, DXGI_MODE_ROTATION_IDENTITY, width, height));
            auto cropped = frame(region);
            for (const double amount : {0., .35, 1.})
            {
                RequireMaterial(glass.Update(compositor, 384 * scale, 234 * scale,
                    scale, {MaterialKind::LiquidGlass, amount}, false), "configure glass sampling radius");
                const auto render = [&](BackdropFrame& f) {
                    f.serial = ++serial;
                    RequireMaterial(glass.RenderBackdrop(graphics, compositor, device, f, card), "sample glass source");
                    return ReadCellPixels(context, glass.Scene());
                };
                const auto a = render(full), b = render(cropped);
                RequireMaterial(a.size() == b.size() && !a.empty(), "cropping preserves the drawing extent");
                int maxDelta = 0;
                for (size_t i = 0; i < a.size(); ++i)
                    maxDelta = std::max(maxDelta, std::abs(int(a[i]) - int(b[i])));
                if (maxDelta > 1) std::cerr << "Cropped glass scale=" << scale << " blur=" << amount
                    << " maxDelta=" << maxDelta << std::endl;
                RequireMaterial(maxDelta <= 1, "cropped refraction must preserve the full scene");
            }
        }
    }

    void CheckGlassReadingContrast(Graphics& graphics, const Compositor& compositor,
        const CompositionGraphicsDevice& device)
    {
        static constexpr int width = 512, height = 160;
        // Seven grays and a blue patch. Keep the samples well outside the bevel.
        constexpr uint32_t colors[]{0xff000000, 0xff202020, 0xff404040, 0xff808080,
                                    0xffc0c0c0, 0xffe0e0e0, 0xffffffff, 0xff3072cb};
        constexpr uint32_t translucent[]{0, 0x40404040, 0x80808080, 0xc8c8c8c8,
                                         0x40000000, 0x80000000, 0xc8000000, 0x80184870};
        std::vector<uint32_t> pixels(width * height);
        for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
                pixels[y * width + x] = (y >= 105 && y < 135 ? translucent : colors)[x / 64];

        auto* context = graphics.ResourceContext();
        BackdropFrame frame;
        frame.screenBounds = {0, 0, width, height};
        frame.serial = 1;
        winrt::check_hresult(context->CreateBitmap(D2D1::SizeU(width, height), pixels.data(), width * 4,
            D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96),
            &frame.bitmap));
        LiquidGlassBrush glass;
        // Reuse the same frame serial. A theme switch alone must invalidate the result.
        for (bool dark : {true, false})
        {
            RequireMaterial(glass.Update(compositor, width, height, 1.f, {MaterialKind::LiquidGlass, 0.}, dark) &&
                glass.RenderBackdrop(graphics, compositor, device, frame, frame.screenBounds),
                "render contrasting themes on a static source");
            const auto scene = ReadCellPixels(context, glass.Scene());
            const auto sample = [&](int patch, int y = height / 2) {
                return scene.data() + (width * y + patch * 64 + 32) * 4;
            };
            for (int i = 0; i < 7; ++i)
            {
                const auto p = sample(i);
                RequireMaterial(p[3] == 255 && std::abs(int(p[0]) - p[1]) <= 1 && std::abs(int(p[2]) - p[1]) <= 1,
                    "neutral backdrop stays neutral and opaque");
                if (i) RequireMaterial(p[1] > sample(i - 1)[1], "reading contrast preserves gray level order");
            }
            const auto blue = sample(7);
            RequireMaterial(blue[0] > blue[1] + 20 && blue[1] > blue[2] + 12, "a blue scene retains its hue");
            const int low = sample(0)[1], high = sample(6)[1];
            RequireMaterial(dark ? low <= 1 && high >= 80 && high <= 100 : low >= 165 && low <= 185 && high >= 254,
                "protect text from the opposite backdrop extreme without flattening both ends");
            // White reflections can lift either theme. The reading adjustment
            // must never introduce a dark band on the way to the rim.
            const int patch = dark ? 6 : 0;
            const int body = dark ? high : low;
            RequireMaterial(sample(patch, 0)[1] > body + 3, "the lip reflects light in both themes");
            for (int y = 1; y <= 22; ++y)
                RequireMaterial(sample(patch, y)[1] >= body - 1, "no dark inner edge");
            for (int i = 0; i < 8; ++i)
            {
                const auto p = sample(i, 120);
                RequireMaterial(p[3] == (translucent[i] >> 24) && p[0] <= p[3] && p[1] <= p[3] && p[2] <= p[3],
                    "contrast adjustment preserves alpha and premultiplication, even for transparent input");
                if (i < 7)
                    RequireMaterial(std::abs(int(p[1]) - (i < 4 ? high : low) * p[3] / 255) <= 1,
                        "a translucent backdrop uses the same shoulder as an opaque one");
            }

            // A child must not reapply exposure, vibrancy or the fallback tint.
            const float x = dark ? 406.f : 22.f;
            CellLensGrid grid{20, 20, 4.f, 1.f, {{x, 70.f}}};
            RefractionSurface atlas;
            RequireMaterial(atlas.RenderCells(graphics, device, glass.Scene(), grid), "render a nested lens");
            const auto nested = ReadCellPixels(context, atlas.Scene());
            const int center = nested[(11 * 22 + 11) * 4 + 1];
            const int parent = dark ? high : low;
            RequireMaterial(std::abs(center - parent) <= 1,
                "nested glass must not apply the reading adjustment twice");

            MaterialSettings material{MaterialKind::LiquidGlass, 0., .7, .5};
            const auto render = [&] {
                RequireMaterial(glass.Update(compositor, width, height, 1.f, material, dark) &&
                    !glass.Scene() && glass.RenderBackdrop(graphics, compositor, device, frame, frame.screenBounds),
                    "a new style cannot expose stale pixels to children");
            };
            render();
            const auto mixed = ReadCellPixels(context, glass.Scene());
            const int expected = (parent + (dark ? 255 : 0)) / 2;
            RequireMaterial(std::abs(mixed[(width * 80 + patch * 64 + 32) * 4 + 1] - expected) <= 1 &&
                glass.Visual().Opacity() == 1, "opacity blends the source exactly once");
            grid.optics.opacity = .5f;
            RequireMaterial(atlas.RenderCells(graphics, device, glass.Scene(), grid), "half-opacity nested lens");
            const auto half = ReadCellPixels(context, atlas.Scene());
            RequireMaterial(std::abs(half[(11 * 22 + 11) * 4 + 1] - expected) <= 1, "no double-mixing under controls");
            const auto count = glass.RenderedFrames();
            material.glassOpacity = 0;
            render();
            RequireMaterial(!glass.LiveActive() && !glass.Scene() && glass.Visual().Opacity() == 0 &&
                count == glass.RenderedFrames(), "invisible glass neither renders nor holds a live scene");
            material.glassOpacity = 1;
            render();
            RequireMaterial(glass.RenderedFrames() == count + 1 && ReadCellPixels(context, glass.Scene()) == scene,
                "restoring opacity with a stationary wallpaper restores the exact image");
        }
    }

    void CheckGlassRefraction(Graphics& graphics, const Compositor& compositor, const CompositionGraphicsDevice& device)
    {
        constexpr int width = 384;
        constexpr int height = 248;
        std::vector<uint8_t> sourcePixels(static_cast<size_t>(width) * height * 4);
        for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
            {
                const bool bright = ((x / 16) + (y / 16)) % 2 == 0;
                const uint8_t value = bright ? 240 : 20;
                const auto index = (static_cast<size_t>(y) * width + x) * 4;
                sourcePixels[index] = value;
                sourcePixels[index + 1] = value;
                sourcePixels[index + 2] = value;
                sourcePixels[index + 3] = 255;
            }

        auto* context = graphics.ResourceContext();
        Microsoft::WRL::ComPtr<ID2D1Bitmap1> source;
        HRESULT hr = context->CreateBitmap(
            D2D1::SizeU(width, height), sourcePixels.data(), width * 4,
            D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96),
            source.GetAddressOf());
        RequireMaterialResult(SUCCEEDED(hr), hr, "create monochrome checkerboard backdrop");

        LiquidGlassBrush glass;
        RequireMaterialResult(glass.Update(compositor, width, height, 1.f, {MaterialKind::LiquidGlass, 0.}, true),
            glass.LastResult(), "prepare glass for live refraction check");
        RequireMaterial(!glass.LiveActive() && glass.RenderedFrames() == 0,
            "fresh glass must report fallback until a desktop frame renders");

        BackdropFrame frame;
        frame.bitmap = source;
        frame.screenBounds = { 0, 0, width, height };
        frame.serial = 1;
        RequireMaterialResult(glass.RenderBackdrop(graphics, compositor, device, frame, frame.screenBounds),
            glass.LastResult(), "render live rounded-rect refraction and spectral dispersion");
        RequireMaterial(glass.LiveActive() && glass.RenderedFrames() == 1 && glass.Scene() != nullptr &&
            glass.Diagnostic() == L"live-refraction",
            "live refraction pass must record active state, frame counter and scene bitmap");

        Microsoft::WRL::ComPtr<ID2D1Bitmap1> readback;
        hr = context->CreateBitmap(
            D2D1::SizeU(width, height), nullptr, 0,
            D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_CPU_READ | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96),
            readback.GetAddressOf());
        RequireMaterialResult(SUCCEEDED(hr), hr, "create refraction readback bitmap");
        const D2D1_POINT_2U origin{};
        const D2D1_RECT_U copyRect{ 0, 0, static_cast<UINT32>(width), static_cast<UINT32>(height) };
        hr = readback->CopyFromBitmap(&origin, glass.Scene(), &copyRect);
        RequireMaterialResult(SUCCEEDED(hr), hr, "copy refracted scene bitmap for readback");
        D2D1_MAPPED_RECT mapped{};
        hr = readback->Map(D2D1_MAP_OPTIONS_READ, &mapped);
        RequireMaterialResult(SUCCEEDED(hr), hr, "map refracted scene bitmap");

        int maxBevelDispersion = 0;
        int maxInteriorChroma = 0;
        int refractedShiftedPixels = 0;
        for (int y = 2; y < height - 2; ++y)
            for (int x = 2; x < width - 2; ++x)
            {
                const uint8_t* p = mapped.bits + static_cast<size_t>(y) * mapped.pitch + static_cast<size_t>(x) * 4;
                const int b = p[0], g = p[1], r = p[2];
                const int chroma = (std::max)(std::abs(r - b), (std::max)(std::abs(r - g), std::abs(g - b)));
                const bool inInterior = x >= 60 && x < width - 60 && y >= 60 && y < height - 60;
                const bool inBevel = x < 24 || x >= width - 24 || y < 24 || y >= height - 24;
                if (inInterior) maxInteriorChroma = (std::max)(maxInteriorChroma, chroma);
                if (inBevel)
                {
                    maxBevelDispersion = (std::max)(maxBevelDispersion, chroma);
                    const auto srcIndex = (static_cast<size_t>(y) * width + x) * 4;
                    if (std::abs(g - static_cast<int>(sourcePixels[srcIndex + 1])) > 80) ++refractedShiftedPixels;
                }
            }
        readback->Unmap();

        RequireMaterial(refractedShiftedPixels > 400,
            "bevel lens must noticeably refract and bend high-contrast backdrop stripes inward");
        RequireMaterial(maxBevelDispersion >= 20 && maxInteriorChroma <= 2,
            "chromatic dispersion must split R/G/B along refracted contrast edges while keeping interior neutral");

        glass.ClearBackdrop();
        RequireMaterial(!glass.LiveActive() && glass.Scene() == nullptr,
            "ClearBackdrop must return status to non-live fallback");
        frame.serial = 2;
        RequireMaterialResult(glass.RenderBackdrop(graphics, compositor, device, frame, frame.screenBounds),
            glass.LastResult(), "re-render live refraction after fallback");
        RequireMaterial(glass.LiveActive() && glass.RenderedFrames() == 2,
            "re-entering live refraction must increment rendered frame counter");

        // The input is stationary. Strength changes only the bevel; the full
        // resolution interior at zero blur retains a one-pixel discontinuity.
        const auto render = [&](double strength, double blur) {
            RequireMaterial(glass.Update(compositor, width, height, 1.f,
                {MaterialKind::LiquidGlass, blur, strength}, true) &&
                glass.RenderBackdrop(graphics, compositor, device, frame, frame.screenBounds),
                "render optics on a stationary frame");
            return ReadCellPixels(context, glass.Scene());
        };
        const auto soft = render(0, 0);
        const auto strong = render(1, 0);
        const auto hazy = render(1, 1);
        const auto contrast = [&](const auto& pixels) {
            const auto i = (104 * width + 192) * 4;
            return std::abs(int(pixels[i]) - pixels[i - 4]);
        };
        RequireMaterial(contrast(strong) > 50 && contrast(hazy) < 4, "zero bypasses Gaussian, full blur filters the interior");
        for (int y = 20; y < height - 20; ++y)
            RequireMaterial(std::memcmp(soft.data() + (y * width + 20) * 4, strong.data() + (y * width + 20) * 4,
                (width - 40) * 4) == 0, "strength never tints or blurs the reading area");
        RequireMaterial(soft != strong, "strength must refresh the optical band");
        const auto count = glass.RenderedFrames();
        RequireMaterial(render(1, 1) == hazy && glass.RenderedFrames() == count, "identical optics reuse the GPU scene");

        // Keep the Gaussian and both inputs bound. Only the frame changes.
        // A uniform field isolates the angular response from the wallpaper.
        std::fill(sourcePixels.begin(), sourcePixels.end(), 64);
        for (size_t i = 3; i < sourcePixels.size(); i += 4) sourcePixels[i] = 255;
        winrt::check_hresult(source->CopyFromMemory(nullptr, sourcePixels.data(), width * 4));
        ++frame.serial;
        const auto field = render(1, 1);
        const auto gray = [&](int x, int y) { return int(field[(y * width + x) * 4 + 1]); };
        const auto body = gray(width / 2, height / 2);
        RequireMaterial(field != hazy && glass.RenderedFrames() == count + 1 && body > 50 && body <= 64,
            "a changing wallpaper must refresh through the cached Gaussian");
        const int upper = gray(2, 2), lower = gray(width - 3, height - 3);
        RequireMaterial(upper > lower && lower > gray(width - 3, 2) + 20 && lower > gray(2, height - 3) + 20 &&
            upper > gray(width / 2, 0) + 20 && lower > gray(width / 2, height - 1) + 20,
            "white glints must peak on opposing corners rather than form a uniform outline");
        for (int i = 0; i < 24; ++i)
            RequireMaterial(gray(width / 2, i) >= body - 1 && gray(width / 2, height - 1 - i) >= body - 1 &&
                gray(i, height / 2) >= body - 1 && gray(width - 1 - i, height / 2) >= body - 1,
                "all four edges preserve the interior brightness beneath the reflection");
    }

    struct MaterialServices : CardHostServices
    {
        void OnRequest(const std::wstring&, const std::wstring&) override {}
        void OnHideCards(const std::wstring&) override {}
        void OnOpenSettings() override {}
        void OnLayoutInvalidated() override {}
        void OnGraphicsFailure(HRESULT result) override { RequireMaterialResult(false, result, "card graphics failure"); }
    };

    void CheckMaterialCards(CardEnvironment environment, const Snapshot& snapshot)
    {
        environment.reducedMotion = true;
        auto fixture = snapshot;
        fixture.media.isPlaying = false;
        fixture.lyrics.isPlaying = false;
        fixture.weather.alerts.clear();
        AudioEndpoint endpoint;
        endpoint.id = L"material-test-output"; endpoint.name = L"Test output";
        endpoint.isDefault = true; endpoint.volume = .5;
        fixture.audio.outputs = { endpoint };
        PeripheralDevice peripheral;
        peripheral.id = L"material-test-device"; peripheral.name = L"Test device";
        peripheral.showInCard = true; peripheral.canRead = true;
        peripheral.connection = L"connected";
        PeripheralBatteryReading battery; battery.percentage = 75;
        peripheral.batteries.push_back(battery);
        fixture.peripheralBattery.revision = 1;
        fixture.peripheralBattery.devices = { peripheral };
        MaterialServices services;
        for (auto kind : { Kind::Weather, Kind::Traffic, Kind::Device, Kind::Media, Kind::Update, Kind::PeripheralBattery })
        {
            std::wcout << L"Material transitions: " << IdOf(kind) << std::endl;
            CardWindow card(kind, services);
            RequireMaterial(card.Create(environment, GetModuleHandleW(nullptr)), "create material card");
            card.SetSnapshot(fixture);
            const auto window = card.Handle();
            for (bool dark : { false, true })
            for (float scale : { 1.f, 1.25f, 2.f })
            {
                environment.dark = dark;
                const RECT bounds{ -30000, -30000, -30000 + static_cast<LONG>(Layout::WidthDip(kind) * scale),
                    -30000 + static_cast<LONG>(Layout::DefaultHeightDip(kind) * scale) };
                card.Place(bounds, scale);
                card.Show(false);
                const auto content = card.ContentBrush();
                const auto regions = card.Regions().All();
                struct Appearance { const wchar_t* material; double blur; bool highContrast; };
                for (const auto& appearance : {
                    Appearance{L"LiquidGlass", 0, false}, Appearance{L"LiquidGlass", 1, false},
                    Appearance{L"LiquidGlass", .35, true}, Appearance{L"Mica", .35, false},
                    Appearance{L"Solid", .35, false}, Appearance{L"LiquidGlass", .35, false} })
                {
                    const bool highContrast = appearance.highContrast;
                    environment.highContrast = highContrast;
                    environment.material.Set(appearance.material, appearance.blur);
                    card.ApplyEnvironment(environment);
                    RequireMaterialResult(!FAILED(card.MaterialResult()), card.MaterialResult(), "card material transition");
                    const bool expectedGlass = environment.material.kind == MaterialKind::LiquidGlass &&
                        !highContrast && LiquidGlassBrush::EffectsEnabled();
                    RequireMaterial(card.HasLiquidGlass() == expectedGlass, "glass must follow material/accessibility policy");
                    RECT actual{};
                    const auto stored = card.Bounds();
                    RequireMaterial(card.Handle() == window && GetWindowRect(window, &actual) &&
                        EqualRect(&actual, &bounds) && EqualRect(&stored, &bounds) && card.DpiScale() == scale,
                        "material switch must preserve HWND and pixel geometry");
                    RequireMaterial(card.HasRenderedContent() && card.ContentBrush() == content,
                        "material switch must retain the independently rendered content brush");
                    const auto& current = card.Regions().All();
                    RequireMaterial(current.size() == regions.size(), "material must preserve input region count");
                    for (size_t i = 0; i < regions.size(); ++i)
                    {
                        const auto& a = regions[i]; const auto& b = current[i];
                        RequireMaterial(a.id == b.id && a.action == b.action && a.enabled == b.enabled &&
                            EqualRect(&a.bounds, &b.bounds), "material must preserve input identities and bounds");
                    }
                    const auto input = std::find_if(current.begin(), current.end(), [](const auto& region) {
                        return region.enabled && region.type == Layout::RegionType::Button; });
                    if (input != current.end())
                    {
                        const auto region = *input;
                        POINT point{ bounds.left + static_cast<LONG>((region.bounds.left + region.bounds.right) * scale / 2),
                            bounds.top + static_cast<LONG>((region.bounds.top + region.bounds.bottom) * scale / 2) };
                        card.OnPointer(WM_LBUTTONDOWN, point, true);
                        RequireMaterial(card.CurrentInteraction().pressed == region.id,
                            "scaled pointer must still press the original control after a material switch");
                        card.CancelPointer(); // Exercise input without firing external commands.
                        card.OnMouseLeave();
                    }
                }
                const auto paints = card.ContentPaintCount();
                const auto builds = card.RegionBuildCount();
                for (int repeat = 0; repeat < 8; ++repeat) card.Place(bounds, scale);
                RequireMaterial(card.ContentPaintCount() == paints && card.RegionBuildCount() == builds &&
                    card.ContentBrush() == content, "unchanged glass placement must not redraw or rebuild content");
                auto resized = bounds; resized.right += 20;
                card.Place(resized, scale);
                RequireMaterial(card.HasRenderedContent() && card.ContentBrush() == content,
                    "glass resize must resize content surfaces without replacing their brush");
                card.Place(bounds, scale);
            }
            card.CancelPointer(); card.OnMouseLeave();
            const auto paints = card.ContentPaintCount();
            int timers = 0;
            const auto deadline = GetTickCount64() + 120;
            while (GetTickCount64() < deadline)
            {
                MSG message{};
                while (GetTickCount64() < deadline && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
                {
                    if (message.hwnd == window && message.message == WM_TIMER) ++timers;
                    TranslateMessage(&message); DispatchMessageW(&message);
                }
                Sleep(5);
            }
            RequireMaterial(timers == 0 && card.ContentPaintCount() == paints,
                "idle glass must not introduce a resident redraw timer");
            card.Hide(false);
        }
    }
}

void TestCardMaterials(Cards::CardEnvironment environment, const Cards::Snapshot& snapshot)
{
    try
    {
        std::cout << "Material protocol and graph checks" << std::endl;
        CheckMaterialProtocol();
        CheckGlassGraph(environment.compositor);
        CheckGlassControlGraph(*environment.graphics, environment.compositor, environment.device);
        CheckGlassReadingContrast(*environment.graphics, environment.compositor, environment.device);
        CheckGlassRefraction(*environment.graphics, environment.compositor, environment.device);
        CheckCroppedRefraction(*environment.graphics, environment.compositor, environment.device);
        CheckCellAtlas(*environment.graphics, environment.compositor, environment.device);
        CheckMaterialCards(environment, snapshot);
        std::cout << "Material wire defaults/revisions, real glass graph reuse, card transitions and idle timer checks passed.\n";
    }
    catch (const winrt::hresult_error& error)
    {
        std::cerr << "Material probe HRESULT=0x" << std::hex << error.code().value << std::dec << ": " <<
            winrt::to_string(error.message()) << '\n';
        throw;
    }
}
