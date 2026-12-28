#include "stdafx.h"
#include <Windows.h>
#include <cstddef>
#include <functional>
#include <unordered_map>
#include <locale>
#include <initializer_list>
#include <string.h>
#include "DrawTextManager.h"
#include "PluginManager.h"
#include "Common.h"
#include "TrafficMonitor.h"
#include "../Builtins/BuiltinFeatures.h"
#include "../Builtins/Peripherals/PeripheralTaskbar.h"
#include "SettingsHelper.h"

#define PLUGIN_UNSUPPORT_VERSION 0      //不被支持的插件版本

CPluginManager::CPluginManager()
{
}

CPluginManager::~CPluginManager()
{

}

static wstring WcharArrayToWString(const wchar_t* str)
{
    if (str == nullptr)
        return wstring();
    else
        return wstring(str);
}

void CPluginManager::LoadPlugins()
{
    if (!m_modules.empty()) return;
    // Only actual taskbar selections grant startup placeholder membership.
    // Dormant ordering/labels/colors are configuration, not discovery evidence.
    auto& peripherals = PeripheralTaskbar::Provider::Instance();
    peripherals.SetChinese(theApp.m_str_table.IsSimplifiedChinese() ||
        theApp.m_str_table.GetLanguageInfo().bcp_47 == L"zh-TW");
    CSettingsHelper ini;
    ini.LoadPeripheralAliases();
    std::vector<std::wstring> saved;
    CCommon::StringSplit(ini.GetString(L"task_bar", L"plugin_display_item", L""), L',', saved);
    for (auto id : saved)
    {
        if (id.starts_with(L"builtin_")) id.erase(0, 8);
        peripherals.Ensure(PeripheralTaskbar::DeviceId(id));
    }
    const std::pair<const wchar_t*, ITMPlugin*> features[] = {
        {L"Battery.dll", BatteryTMPluginGetInstance()},
        {L"PowerMonPlugin.dll", PowerTMPluginGetInstance()},
        {L"WeatherPro.dll", WeatherTMPluginGetInstance()},
        {L"Peripherals", &peripherals}
    };
    const std::wstring config_dir = theApp.m_data_dir + L"\\config\\";
    CreateDirectoryW(config_dir.c_str(), nullptr);
    for (const auto& feature : features)
    {
        PluginInfo info;
        info.file_path = feature.first; // legacy identity for settings/config migration
        info.plugin = feature.second;
        info.state = PluginState::PS_SUCCEED;
        info.plugin->OnExtenedInfo(ITMPlugin::EI_CONFIG_DIR, config_dir.c_str());
        for (int i = 0; i < ITMPlugin::TMI_MAX; ++i)
        {
            const auto index = static_cast<ITMPlugin::PluginInfoIndex>(i);
            info.properties[index] = WcharArrayToWString(info.plugin->GetInfo(index));
        }
        for (int i = 0; auto* item = info.plugin->GetItem(i); ++i)
        {
            info.plugin_items.push_back(item);
            m_plugins.push_back(item);
            m_plguin_item_map[item] = info.plugin;
        }
        m_modules.push_back(std::move(info));
    }
    ReplaceMfcDrawTextFunction();
    for (const auto& item : AllDisplayItems) m_all_display_items_with_plugins.insert(item);
    for (auto* item : m_plugins) m_all_display_items_with_plugins.insert(item);
}

bool CPluginManager::SyncPeripheralItems()
{
    auto& provider = PeripheralTaskbar::Provider::Instance();
    static std::uint64_t syncedAliasGeneration{};
    const bool aliasesChanged = syncedAliasGeneration != provider.AliasGeneration();
    bool changed = aliasesChanged;
    const auto savedOrder = theApp.m_taskbar_data.item_order.ToStableString();
    std::vector<IPluginItem*> added;
    for (int index = 0; auto* item = provider.GetItem(index); ++index)
    {
        if (m_plguin_item_map.find(item) == m_plguin_item_map.end())
        {
            m_plugins.push_back(item);
            m_plguin_item_map[item] = &provider;
            added.push_back(item);
            changed = true;
        }
        changed |= m_all_display_items_with_plugins.insert(item).second;
        for (auto& module : m_modules)
            if (module.plugin == &provider && std::find(module.plugin_items.begin(), module.plugin_items.end(), item) == module.plugin_items.end())
                module.plugin_items.push_back(item);
    }
    // Keep m_plugins and its indices stable: CommonDisplayItem's ordered maps
    // compare by those indices, including maps held by open settings drafts.
    for (auto it = m_all_display_items_with_plugins.begin(); it != m_all_display_items_with_plugins.end();)
    {
        if (it->IsPlugin() && !provider.Active(it->PluginItem()))
        { it = m_all_display_items_with_plugins.erase(it); changed = true; }
        else ++it;
    }
    for (auto& module : m_modules)
        if (module.plugin == &provider) std::erase_if(module.plugin_items, [&](auto* item) { return !provider.Active(item); });
    if (changed)
    {
        CSettingsHelper settings;
        theApp.m_taskbar_data.item_order.Init();
        // Rebuild against today's active set, then restore the captured order;
        // otherwise registration/removal normalization can move unrelated slots.
        theApp.m_taskbar_data.item_order.FromStableString(
            PeripheralTaskbar::CanonicalList(provider.Aliases(), savedOrder));
        CSettingsHelper::CanonicalizePeripheralItems(theApp.m_taskbar_data);
        for (auto* item : added) settings.LoadPeripheralTaskbarItem(item, theApp.m_taskbar_data);
        theApp.m_taskbar_default_style.RegisterPeripheralItems();
        if (aliasesChanged || !provider.Aliases().empty()) theApp.SaveConfig();
        syncedAliasGeneration = provider.AliasGeneration();
    }
    return changed;
}

const std::vector<IPluginItem*>& CPluginManager::GetPluginItems() const
{
    return m_plugins; // Historical indices remain valid; presentation enumerators filter retired items.
}

const std::vector<CPluginManager::PluginInfo>& CPluginManager::GetPlugins() const
{
    return m_modules;
}

IPluginItem* CPluginManager::GetItemById(const std::wstring& item_id)
{
    const auto canonical = PeripheralTaskbar::CanonicalItemId(PeripheralTaskbar::Provider::Instance().Aliases(), item_id);
    for (const auto& item : m_plugins)
    {
        if (item->GetItemId() == canonical)
            return item;
    }
    return nullptr;
}

IPluginItem* CPluginManager::GetItemByIndex(int index)
{
    if (index >= 0 && index < static_cast<int>(m_plugins.size()))
        return m_plugins[index];
    return nullptr;
}

int CPluginManager::GetItemIndex(IPluginItem* item) const
{
    for (auto iter = m_plugins.begin(); iter != m_plugins.end(); ++iter)
    {
        if (*iter == item)
            return iter - m_plugins.begin();
    }
    return -1;
}

ITMPlugin* CPluginManager::GetPluginByItem(IPluginItem* pItem)
{
    if (pItem == nullptr)
        return nullptr;
    return m_plguin_item_map[pItem];
}

int CPluginManager::GetPluginIndex(ITMPlugin* plugin) const
{
    for (auto iter = m_modules.begin(); iter != m_modules.end(); ++iter)
    {
        if (iter->plugin == plugin)
            return iter - m_modules.begin();
    }
    return -1;
}

void CPluginManager::EnumPlugin(std::function<void(ITMPlugin*)> func) const
{
    for (const auto& item : m_modules)
    {
        if (item.plugin != nullptr)
        {
            func(item.plugin);
        }
    }
}

void CPluginManager::EnumPluginItem(std::function<void(IPluginItem*)> func) const
{
    for (const auto& item : m_plugins)
    {
        if (item != nullptr && PeripheralTaskbar::Provider::Instance().Active(item))
        {
            func(item);
        }
    }
}

const std::set<CommonDisplayItem>& CPluginManager::AllDisplayItemsWithPlugins()
{
    return m_all_display_items_with_plugins;
}


int CPluginManager::GetItemWidth(IPluginItem* pItem, CDC* pDC)
{
    int width = 0;
    ITMPlugin* plugin = GetPluginByItem(pItem);
    if (plugin != nullptr && plugin->GetAPIVersion() >= 3)
    {
        width = pItem->GetItemWidthEx(pDC->GetSafeHdc());       //优先使用GetItemWidthEx接口获取宽度
    }
    if (width == 0)
    {
        width = theApp.DPI(pItem->GetItemWidth());
    }
    return width;
}

std::wstring CPluginManager::PluginInfo::Property(ITMPlugin::PluginInfoIndex index) const
{
    auto iter = properties.find(index);
    if (iter != properties.end())
        return iter->second;
    return wstring();
}

template <class T>
void inline CopyData(void* from, T* to)
{
    ::memcpy(to, from, sizeof(T));
}

auto inline GetCLocale() noexcept
    -> const std::locale&
{
    const static std::locale restlt{"C"};
    return restlt;
};

/**
 * @brief 将输入的dll名称转大写
 *
 * @param dll_name 输入的dll名称
 * @param expected_length 期望的dll名称长度，不匹配则无操作
 * @return std::string 大写的dll名称
 */
std::string UpperDllName(const char* dll_name, std::size_t expected_length)
{
    std::string result{};
    result.resize(expected_length);
    const char* dll_name_last = &dll_name[expected_length];
    std::transform(dll_name, dll_name_last, result.begin(),
                   [](char c) -> char
                   { return std::toupper(c, GetCLocale()); });
    return result;
}

std::string UpperDllName(const char* dll_name)
{
    std::string result{};
    for (std::size_t i = 0; i < 256; ++i)
    {
        auto current_char = dll_name[i];
        if (current_char == '\0')
        {
            result += '\0';
            break;
        }
        result += std::toupper(current_char, GetCLocale());
    }
    return result;
}

class DllName
{
public:
    class FunctionNameImpl
    {
        using Handler = std::function<void(void**, void*)>;
        friend DllName;

    public:
        /**
         * @brief Construct a new Function Name Impl object
         *
         * @param function_name 函数名称
         * @param on_function_find_handler 当查找到函数时执行的方法，
         类型为std::function<void(void** pp_found_function_address, void* p_args)>
         */
        FunctionNameImpl(const std::string& function_name, Handler on_function_find_handler)
            : m_function_name{function_name}, m_on_function_find_handler{on_function_find_handler}, m_p_function{}
        {
        }
        ~FunctionNameImpl() = default;

        void OnFunctionFind(void** pp_found_fuction, void* p_args) const
        {
            m_on_function_find_handler(pp_found_fuction, p_args);
        }

        auto NameString() const noexcept
            -> const std::string&
        {
            return m_function_name;
        }

    private:
        void* m_p_function;
        Handler m_on_function_find_handler;
        std::string m_function_name;
    };
    using FunctionName = FunctionNameImpl;

private:
    std::unordered_map<void*, FunctionName> m_function_name_map{};
    std::string m_dll_name;

public:
    DllName(const char* dll_name, std::size_t expected_length, std::initializer_list<FunctionName> function_names_in_dll)
        : m_dll_name{UpperDllName(dll_name, expected_length)}
    {
        auto h_dll = ::LoadLibraryA(dll_name);
        if (h_dll)
        {
            for (auto function_name : function_names_in_dll)
            {
                auto* function_pointer =
                    reinterpret_cast<void*>(::GetProcAddress(h_dll, function_name.NameString().c_str()));

                auto exist_it = m_function_name_map.find(function_pointer);
                if (exist_it == m_function_name_map.end())
                {
                    m_function_name_map.emplace(std::move(std::make_pair(function_pointer, function_name)));
                }
            }
            ::FreeLibrary(h_dll);
        }
    }
    ~DllName() = default;

    auto NameString() const noexcept
        -> const std::string&
    {
        return m_dll_name;
    }

    auto MatchFunctionPointer(void* found_pointer) const noexcept
        -> const FunctionName*
    {
        auto it = m_function_name_map.find(found_pointer);
        if (it != m_function_name_map.end())
        {
            return &it->second;
        }
        return nullptr;
    }
};

using FunctionName = DllName::FunctionNameImpl;

class DllMap
{
private:
    std::unordered_map<std::string, DllName> m_dll_name_map;

public:
    DllMap(std::initializer_list<DllName> dll_names)
    {
        for (auto&& dll_name : dll_names)
        {
            auto exist_dll_name = m_dll_name_map.find(dll_name.NameString());
            if (exist_dll_name == m_dll_name_map.end())
            {
                m_dll_name_map.emplace(std::make_pair(dll_name.NameString(), dll_name));
            }
        }
    }
    ~DllMap() = default;

    auto MatchDllName(const char* any_case_string) const
        -> const DllName*
    {
        std::string capital_dll_name = UpperDllName(any_case_string);
        auto it = m_dll_name_map.find(capital_dll_name);
        if (it != m_dll_name_map.end())
        {
            return &it->second;
        }
        return nullptr;
    }
};

#define ARR_ARRLENGTH(c_array) c_array, GetArrayLength(c_array)

void CPluginManager::ReplacePluginDrawTextFunction(HMODULE plgin_dll_module) noexcept
{
    auto* p_plugin_dll_module = reinterpret_cast<BYTE*>(plgin_dll_module);

    auto p_dos_header = reinterpret_cast<PIMAGE_DOS_HEADER>(plgin_dll_module);

    auto p_image_nt_headers = reinterpret_cast<PIMAGE_NT_HEADERS>(
        p_plugin_dll_module + p_dos_header->e_lfanew);

    auto p_optional_header = reinterpret_cast<PIMAGE_OPTIONAL_HEADER>(
        &p_image_nt_headers->OptionalHeader);

    auto import_table_offset =
        p_optional_header->DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress;
    auto p_current_import_desc = reinterpret_cast<PIMAGE_IMPORT_DESCRIPTOR>(
        p_plugin_dll_module + import_table_offset);

    //不区分大小写，需要输入的dll中导入表里User32.dll的4个函数
    static const char user32_dll_name[] = "User32.dll";
    static const DllName dll_names{ARR_ARRLENGTH(user32_dll_name),
                                   {{"DrawTextA", User32DrawTextManager::A::GetReplaceOperation()},
                                    {"DrawTextW", User32DrawTextManager::W::GetReplaceOperation()},
                                    {"DrawTextExA", User32DrawTextManager::ExA::GetReplaceOperation()},
                                    {"DrawTextExW", User32DrawTextManager::ExW::GetReplaceOperation()}}};
    static const DllMap dll_map{{dll_names}};

    while (p_current_import_desc->FirstThunk != NULL)
    {
        const auto* p_import_dll_name = reinterpret_cast<char*>(
            p_plugin_dll_module + p_current_import_desc->Name);

        auto* p_matched_dll_name = dll_map.MatchDllName(p_import_dll_name);
        if (p_matched_dll_name != nullptr)
        {
            //搜索IAT表
            auto p_current_chunk = reinterpret_cast<PIMAGE_THUNK_DATA>(
                p_plugin_dll_module + p_current_import_desc->FirstThunk);

            while (p_current_chunk->u1.AddressOfData != NULL)
            {
                static_assert(sizeof(p_current_chunk->u1.Function) == sizeof(void*), "Length not match!");
                auto p_target_pointer = reinterpret_cast<void**>(&p_current_chunk->u1.Function);

                auto p_matched_function =
                    p_matched_dll_name->MatchFunctionPointer(*p_target_pointer);
                if (p_matched_function != nullptr)
                {
                    p_matched_function->OnFunctionFind(p_target_pointer, nullptr);
                }
                ++p_current_chunk;
            }
        }
        ++p_current_import_desc;
    }
}

void CPluginManager::ReplaceMfcDrawTextFunction() noexcept
{
    HMODULE mfc_module = ::LoadLibraryA("mfc140u.dll");
    if (mfc_module != NULL)
    {
        ReplacePluginDrawTextFunction(mfc_module);
        ::FreeLibrary(mfc_module);
    }
}
