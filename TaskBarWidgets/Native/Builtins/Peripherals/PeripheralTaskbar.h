#pragma once
#include "../../Ipc/PeripheralAliases.h"
#include "../../Ipc/PeripheralPresentation.h"
#include "../../include/PluginInterface.h"
#include <algorithm>
#include <cstdint>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

// Memory-only built-in items. Creation, snapshot application and rendering belong
// to the native main thread; DataRequired never enumerates or queries hardware.
namespace PeripheralTaskbar
{
    inline std::wstring DeviceId(const std::wstring& itemId)
    {
        constexpr std::wstring_view prefix = L"peripheral_";
        if (!itemId.starts_with(prefix)) return {};
        auto id = itemId.substr(prefix.size());
        return ValidId(id) ? id : std::wstring{};
    }

    struct Battery
    {
        std::wstring role = L"main";
        std::optional<int> percentage;
        std::wstring levelText;
        bool estimated{};
        std::optional<bool> charging;
    };

    struct Device
    {
        std::wstring id, name;
        std::wstring state = L"unavailable";
        bool stale = true;
        std::vector<Battery> batteries;
        std::wstring kind;
        bool isHistory{};
    };

    struct Snapshot
    {
        std::uint64_t revision{};
        bool hideDisconnected{}; // Card preference; taskbar selection stays authoritative.
        std::vector<Device> devices;
        AliasMap aliases;
        std::set<std::wstring> forgottenIds;
    };

    class Item final : public IPluginItem
    {
    public:
        explicit Item(const std::wstring& id, bool chinese = false) : m_id(L"peripheral_" + id), m_chinese(chinese)
        {
            m_device.id = id;
            m_device.name = L"Peripheral " + id.substr(0, 8);
            Update(m_device);
        }

        bool Update(Device device)
        {
            const auto previousName = m_device.name;
            const auto previousValue = m_value;
            const bool kindChanged = device.kind != m_device.kind;
            if (device.name.empty()) device.name = m_device.name;
            const bool live = IsLive(device);
            if (!live)
            {
                if (device.batteries.empty()) device.batteries = m_device.batteries;
                // Also covers omitted devices, Media disconnects and alias migration.
                for (auto& battery : device.batteries) battery.charging.reset();
            }
            m_device = std::move(device);
            m_label = m_device.name + L":";
            m_value.clear();
            bool hasReading = false;
            const auto primary = std::find_if(m_device.batteries.begin(), m_device.batteries.end(),
                [](const auto& b) { return (b.role == L"main" || b.role == L"primary") &&
                    (b.percentage.has_value() || !b.levelText.empty()); });
            for (const auto& b : m_device.batteries)
            {
                if (primary != m_device.batteries.end() && &b != &*primary) continue;
                if (!m_value.empty()) m_value += L" / ";
                if (primary == m_device.batteries.end() && !b.role.empty())
                {
                    const auto role = PartLabel(b.role, m_chinese);
                    if (!role.empty()) m_value += role + L" ";
                }
                const bool valid = b.percentage && *b.percentage >= 0 && *b.percentage <= 100;
                hasReading = hasReading || valid || !b.levelText.empty();
                if (b.estimated && (valid || !b.levelText.empty())) m_value += L"\u2248";
                m_value += valid ? std::to_wstring(*b.percentage) + L"%"
                    : b.levelText.empty() ? L"\u2014" : b.levelText;
                if (b.charging.value_or(false)) m_value += m_chinese ? L" (\u5145\u7535\u4e2d)" : L" (charging)";
            }
            if (m_value.empty()) m_value = L"\u2014";
            if (hasReading && !live)
                m_value = (m_chinese ? L"\u4e0a\u6b21\u8bfb\u6570: " : L"last: ") + m_value;
            // The actual component/level text can be wider than a percentage.
            m_sample = m_value.size() > 4 ? m_value : L"100%";
            return kindChanged || previousName != m_device.name || previousValue != m_value;
        }

        const wchar_t* GetItemName() const override { return m_device.name.c_str(); }
        const wchar_t* GetItemId() const override { return m_id.c_str(); }
        const wchar_t* GetItemLableText() const override { return m_label.c_str(); }
        const wchar_t* GetItemValueText() const override { return m_value.c_str(); }
        const wchar_t* GetItemValueSampleText() const override { return m_sample.c_str(); }
        const Device& Current() const { return m_device; }
        bool ClearReading()
        {
            if (m_device.batteries.empty()) return false;
            m_device.batteries.clear(); // Disable Update's offline fallback for this identity.
            return Update(m_device);
        }
        void SetChinese(bool chinese) { m_chinese = chinese; Update(m_device); }

    private:
        Device m_device;
        std::wstring m_id, m_label, m_value, m_sample;
        bool m_chinese{};
    };

    class Provider final : public ITMPlugin
    {
    public:
        static Provider& Instance()
        {
            // MFC saves theme presets during global teardown. Keep item pointers
            // valid through that phase, after function-local destructors run.
            static auto* provider = new Provider;
            return *provider;
        }
        Item* Ensure(const std::wstring& id)
        {
            if (!ValidId(id)) return nullptr;
            const auto canonical = ResolveAlias(m_aliases, id);
            auto found = m_items.find(canonical);
            if (found != m_items.end()) return found->second.get();
            auto item = std::make_unique<Item>(canonical, m_chinese);
            auto* result = item.get();
            m_items.emplace(canonical, std::move(item));
            m_order.push_back(result);
            return result;
        }
        const AliasMap& Aliases() const { return m_aliases; }
        std::uint64_t AliasGeneration() const { return m_aliasGeneration; }
        const auto& OrderedItems() const { return m_order; }
        void RestoreAliases(const AliasMap& aliases) { SetAliases(MergeAliases(m_aliases, aliases)); }
        bool Retired(IPluginItem* item) const
        { return item && m_aliases.contains(DeviceId(item->GetItemId())); }
        bool Active(IPluginItem* item) const
        {
            return item && (DeviceId(item->GetItemId()).empty() ||
                std::find(m_order.begin(), m_order.end(), item) != m_order.end());
        }
        bool Apply(const Snapshot& snapshot, const std::set<std::wstring>& selected = {})
        {
            if (m_hasRevision && snapshot.revision <= m_revision) return false;
            auto aliases = MergeAliases(m_aliases, snapshot.aliases, snapshot.forgottenIds);
            std::set<std::wstring> canonicalIds;
            for (const auto& device : snapshot.devices)
                if (!ValidId(device.id) || !canonicalIds.insert(ResolveAlias(aliases, device.id)).second)
                    throw std::invalid_argument("Conflicting peripheral devices.");
            const auto previousOrder = m_order;
            // Retired pointers mirror their former target's reading. Clear both
            // before any migration can copy a forgotten value into a new item.
            bool changed = false;
            if (!snapshot.forgottenIds.empty())
                for (const auto& [id, item] : m_items)
                {
                    // An existing target will refresh its mirrors below. A mirror
                    // becoming independent must never fall back to the old target.
                    if (aliases.contains(id) && m_items.contains(aliases.at(id))) continue;
                    if (canonicalIds.contains(id) && !m_aliases.contains(id)) continue;
                    if (snapshot.forgottenIds.contains(id) || snapshot.forgottenIds.contains(ResolveAlias(m_aliases, id)))
                        changed |= item->ClearReading();
                }
            changed |= SetAliases(std::move(aliases));
            // Keep ownership and plugin IDs of retired objects forever. Existing
            // settings drafts/renderers can still hold these IPluginItem pointers.
            std::erase_if(m_order, [&](auto* item) { return Retired(item); });
            for (const auto& [oldId, retained] : m_aliases)
            {
                const auto old = m_items.find(oldId);
                if (old == m_items.end() || m_items.contains(retained)) continue;
                auto device = old->second->Current();
                device.id = retained;
                Ensure(retained)->Update(std::move(device));
            }
            m_revision = snapshot.revision;
            m_hasRevision = true;
            std::set<std::wstring> retainedSelection;
            for (const auto& id : selected)
                if (auto* item = Ensure(id)) retainedSelection.insert(DeviceId(item->GetItemId()));
            // Accept newer state/revisions even when their rendered text is
            // identical. Timestamp, refreshing and card-preference churn must
            // not request native taskbar invalidation or relayout.
            std::set<std::wstring> seen;
            for (auto device : snapshot.devices)
            {
                device.id = ResolveAlias(m_aliases, device.id);
                // History may supply a pinned reading, but cannot advertise a new item.
                if (device.isHistory && !retainedSelection.contains(device.id)) continue;
                const bool known = m_items.contains(device.id);
                if (auto* item = Ensure(device.id))
                {
                    const bool presentationChanged = item->Update(device);
                    changed = changed || !known || presentationChanged;
                    seen.insert(device.id);
                }
            }
            // Omitted objects keep their reading/configuration and pointer lifetime,
            // but only actual taskbar selections retain an offline presentation row.
            for (auto& [id, item] : m_items)
            {
                if (m_aliases.contains(id)) continue;
                if (seen.contains(id)) continue;
                auto device = item->Current();
                device.state = L"disconnected";
                device.stale = true;
                const bool presentationChanged = item->Update(std::move(device));
                changed = changed || presentationChanged;
            }
            for (const auto& [oldId, retained] : m_aliases)
            {
                const auto old = m_items.find(oldId), current = m_items.find(retained);
                if (old == m_items.end() || current == m_items.end()) continue;
                auto device = current->second->Current();
                device.id = oldId;
                old->second->Update(std::move(device));
            }
            std::erase_if(m_order, [&](auto* item)
            {
                const auto id = DeviceId(item->GetItemId());
                return !seen.contains(id) && !retainedSelection.contains(id);
            });
            // Ensure(existing) deliberately never reactivates a dormant object.
            // A new authoritative snapshot/selection is what grants membership.
            for (const auto& id : seen)
                if (auto* item = Ensure(id); !Active(item)) m_order.push_back(item);
            for (const auto& id : retainedSelection)
                if (auto* item = Ensure(id); !Active(item)) m_order.push_back(item);
            return changed || previousOrder != m_order;
        }
        void Disconnected()
        {
            m_hasRevision = false; // A restarted Media service starts a new sequence.
            for (auto& [id, item] : m_items)
            {
                auto device = item->Current();
                device.stale = true;
                item->Update(std::move(device));
            }
        }
        bool Visible(const std::wstring&) const
        {
            // Keep the existing native predicate entry point: hiding offline
            // devices is card-only. Selected taskbar slots retain their place.
            return true;
        }
        IPluginItem* GetItem(int index) override
        { return index >= 0 && static_cast<size_t>(index) < m_order.size() ? m_order[index] : nullptr; }
        void DataRequired() override {}
        void SetChinese(bool chinese)
        {
            m_chinese = chinese;
            for (auto& [id, item] : m_items) item->SetChinese(chinese);
        }
        const wchar_t* GetInfo(PluginInfoIndex index) override
        {
            return index == TMI_NAME ? L"Peripheral batteries"
                : index == TMI_DESCRIPTION ? L"Built-in peripheral battery snapshot items" : L"";
        }
    private:
        bool SetAliases(AliasMap aliases)
        {
            if (m_aliases == aliases) return false;
            m_aliases = std::move(aliases);
            ++m_aliasGeneration;
            return true;
        }
        std::map<std::wstring, std::unique_ptr<Item>> m_items;
        AliasMap m_aliases;
        std::uint64_t m_aliasGeneration{};
        std::vector<Item*> m_order;
        std::uint64_t m_revision{};
        bool m_hasRevision{}, m_chinese{};
    };
}
