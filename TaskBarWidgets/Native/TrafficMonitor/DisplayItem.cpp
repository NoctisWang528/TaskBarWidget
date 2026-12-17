#include "stdafx.h"
#include "DisplayItem.h"
#include "Common.h"
#include "TrafficMonitor.h"

CommonDisplayItem::CommonDisplayItem(DisplayItem item)
{
    is_plugin = false;
    item_type = item;
    plugin_item = nullptr;
}

CommonDisplayItem::CommonDisplayItem(IPluginItem* item)
{
    is_plugin = true;
    plugin_item = item;
}

bool CommonDisplayItem::operator<(const CommonDisplayItem& item) const
{
    if (is_plugin && !item.is_plugin)
        return false;
    else if (!is_plugin && item.is_plugin)
        return true;
    else if (!is_plugin)
        return item_type < item.item_type;
    else
        return theApp.m_plugins.GetItemIndex(plugin_item) < theApp.m_plugins.GetItemIndex(item.plugin_item);
}

bool CommonDisplayItem::operator==(const CommonDisplayItem& item) const
{
    if (is_plugin != item.is_plugin)
        return false;
    else if (!is_plugin)
        return item_type == item.item_type;
    else
        return plugin_item == item.plugin_item;
}

std::wstring CommonDisplayItem::StableId() const
{
    return is_plugin ? L"builtin_" + std::wstring(plugin_item->GetItemId())
                     : L"native_" + std::to_wstring(static_cast<int>(item_type));
}

bool CommonDisplayItem::IsPlugin() const
{
    return is_plugin;
}

DisplayItem CommonDisplayItem::ItemType() const
{
    return item_type;
}

IPluginItem* CommonDisplayItem::PluginItem() const
{
    return plugin_item;
}

CString CommonDisplayItem::GetItemName() const
{
    if (is_plugin)
    {
        if (plugin_item != nullptr)
            return plugin_item->GetItemName();
        else
            return CString();
    }
    else
    {
        switch (item_type)
        {
        case TDI_UP: return CCommon::LoadText(IDS_UPLOAD);
        case TDI_DOWN: return CCommon::LoadText(IDS_DOWNLOAD);
        case TDI_TOTAL_SPEED: return CCommon::LoadText(IDS_TOTAL_NET_SPEED);
        case TDI_CPU: return CCommon::LoadText(IDS_CPU_USAGE);
        case TDI_MEMORY: return CCommon::LoadText(IDS_MEMORY_USAGE);
        case TDI_GPU_USAGE: return CCommon::LoadText(IDS_GPU_USAGE);
        case TDI_CPU_TEMP: return CCommon::LoadText(IDS_CPU_TEMPERATURE);
        case TDI_GPU_TEMP: return CCommon::LoadText(IDS_GPU_TEMPERATURE);
        case TDI_HDD_TEMP: return CCommon::LoadText(IDS_HDD_TEMPERATURE);
        case TDI_MAIN_BOARD_TEMP: return CCommon::LoadText(IDS_MAINBOARD_TEMPERATURE);
        case TDI_HDD_USAGE: return CCommon::LoadText(IDS_HDD_USAGE);
        case TDI_CPU_FREQ: return CCommon::LoadText(IDS_CPU_FREQ);
        case TDI_TODAY_TRAFFIC: return CCommon::LoadText(IDS_TRAFFIC_USED);
        default:
            ASSERT(false);
            break;
        }
    }
    return CString();
}

std::wstring CommonDisplayItem::DefaultString(bool is_main_window) const
{
    std::wstring default_text;
    if (is_plugin)
    {
        default_text = plugin_item->GetItemLableText();
        default_text += L' ';
    }
    else
    {
        switch (item_type)
        {
        case TDI_UP:
            if (is_main_window)
                default_text = CCommon::LoadText(IDS_UPLOAD_DISP, _T(": "));
            else
                default_text = _T("↑: ");
            break;
        case TDI_DOWN:
            if (is_main_window)
                default_text = CCommon::LoadText(IDS_DOWNLOAD_DISP, _T(": "));
            else
                default_text = _T("↓: ");
            break;
        case TDI_TOTAL_SPEED:
            default_text = _T("↑↓: ");
            break;
        case TDI_TODAY_TRAFFIC:
            default_text = CCommon::LoadText(IDS_TRAFFIC_USED, _T(": "));
            break;
        case TDI_CPU:
            default_text = _T("CPU: ");
            break;
        case TDI_CPU_TEMP:
            default_text = _T("CPU: ");
            break;
        case TDI_CPU_FREQ:
            default_text = CCommon::LoadText(IDS_CPU_FREQ, _T(": "));
            break;
        case TDI_MEMORY:
            default_text = CCommon::LoadText(IDS_MEMORY_DISP, _T(": "));
            break;
        case TDI_GPU_USAGE:
            default_text = CCommon::LoadText(IDS_GPU_DISP, _T(": "));
            break;
        case TDI_GPU_TEMP:
            default_text = CCommon::LoadText(IDS_GPU_DISP, _T(": "));
            break;
        case TDI_HDD_TEMP:
            default_text = CCommon::LoadText(IDS_HDD_DISP, _T(": "));
            break;
        case TDI_MAIN_BOARD_TEMP:
            default_text = CCommon::LoadText(IDS_MAINBOARD_DISP, _T(": "));
            break;
        case TDI_HDD_USAGE:
            default_text = CCommon::LoadText(IDS_HDD_DISP, _T(": "));
            break;
        default:
            ASSERT(false);
            break;
        }
    }

    return default_text;
}

const wchar_t* CommonDisplayItem::GetItemIniKeyName() const
{
    if (is_plugin)
    {
        return plugin_item->GetItemId();
    }
    else
    {
        switch (item_type)
        {
        case TDI_UP: return L"up_string";
        case TDI_DOWN: return L"down_string";
        case TDI_CPU: return L"cpu_string";
        case TDI_MEMORY: return L"memory_string";
        case TDI_GPU_USAGE: return L"gpu_string";
        case TDI_CPU_TEMP: return L"cpu_temp_string";
        case TDI_GPU_TEMP: return L"gpu_temp_string";
        case TDI_HDD_TEMP: return L"hdd_temp_string";
        case TDI_MAIN_BOARD_TEMP: return L"main_board_temp_string";
        case TDI_HDD_USAGE: return L"hdd_string";
        case TDI_TOTAL_SPEED: return L"total_speed_string";
        case TDI_CPU_FREQ: return L"cpu_freq_string";
        case TDI_TODAY_TRAFFIC: return L"today_traffic_string";
        }
        ASSERT(FALSE);
        return L"";
    }
}

CString CommonDisplayItem::GetItemValueText(bool is_main_window) const
{
    if (is_plugin)
    {
        return plugin_item->GetItemValueText();
    }
    else
    {
        const PublicSettingData* cfg_data{};
        if (is_main_window)
            cfg_data = &theApp.m_main_wnd_data;
        else
            cfg_data = &theApp.m_taskbar_data;
        CString str_value;
        switch (item_type)
        {
        //上传、下载、总网速
        case TDI_UP:
        case TDI_DOWN:
        case TDI_TOTAL_SPEED:
        {
            CString str_in_speed = CCommon::DataSizeToString(theApp.m_readings.downBytesPerSecond, *cfg_data);
            CString str_out_speed = CCommon::DataSizeToString(theApp.m_readings.upBytesPerSecond, *cfg_data);
            CString str_total_speed = CCommon::DataSizeToString(theApp.m_readings.downBytesPerSecond + theApp.m_readings.upBytesPerSecond, *cfg_data);
            if (!cfg_data->hide_unit || cfg_data->speed_unit == SpeedUnit::AUTO)
            {
                str_in_speed += _T("/s");
                str_out_speed += _T("/s");
                str_total_speed += _T("/s");
            }
            //交换上传和下载位置
            if (is_main_window && theApp.m_main_wnd_data.swap_up_down)
                std::swap(str_in_speed, str_out_speed);
            if (item_type == TDI_UP)
                str_value = str_out_speed;
            else if (item_type == TDI_DOWN)
                str_value = str_in_speed;
            else
                str_value = str_total_speed;
        }
            break;
        //CPU利用率
        case TDI_CPU:
            str_value = CCommon::UsageToString(theApp.m_readings.cpuUsage, *cfg_data);
            break;
        //内存利用率
        case TDI_MEMORY:
            if (cfg_data->memory_display == MemoryDisplay::MEMORY_USED)
                str_value = CCommon::DataSizeToString(static_cast<unsigned long long>(theApp.m_readings.usedMemoryKiB) * 1024, cfg_data->separate_value_unit_with_space);
            else if (cfg_data->memory_display == MemoryDisplay::MEMORY_AVAILABLE)
                str_value = CCommon::DataSizeToString((static_cast<unsigned long long>(theApp.m_readings.totalMemoryKiB) - static_cast<unsigned long long>(theApp.m_readings.usedMemoryKiB)) * 1024, cfg_data->separate_value_unit_with_space);
            else
                str_value = CCommon::UsageToString(theApp.m_readings.memoryUsage, *cfg_data);
            break;
        //显卡利用率
        case TDI_GPU_USAGE:
            str_value = CCommon::UsageToString(theApp.m_readings.gpuUsage, *cfg_data);
            break;
        //硬盘利用率
        case TDI_HDD_USAGE:
            str_value = CCommon::UsageToString(theApp.m_readings.diskUsage, *cfg_data);
            break;
        //CPU温度
        case TDI_CPU_TEMP:
            str_value = CCommon::TemperatureToString(theApp.m_readings.cpuTemperature, *cfg_data);
            break;
        //显卡温度
        case TDI_GPU_TEMP:
            str_value = CCommon::TemperatureToString(theApp.m_readings.gpuTemperature, *cfg_data);
            break;
        //硬盘温度
        case TDI_HDD_TEMP:
            str_value = CCommon::TemperatureToString(theApp.m_readings.diskTemperature, *cfg_data);
            break;
        //主板温度
        case TDI_MAIN_BOARD_TEMP:
            str_value = CCommon::TemperatureToString(theApp.m_readings.boardTemperature, *cfg_data);
            break;
        //CPU频率
        case TDI_CPU_FREQ:
            str_value = CCommon::FreqToString(theApp.m_readings.cpuFrequency, *cfg_data);
            break;
        //总流量
        case TDI_TODAY_TRAFFIC:
            str_value = CCommon::KBytesToString((theApp.m_readings.uploadedToday + theApp.m_readings.downloadedToday) / 1024u);
            break;
        default:
            break;
        }
        return str_value;
    }
}

CString CommonDisplayItem::GetItemValueSampleText(bool is_main_window, int usage_sample) const
{
    if (is_plugin)
    {
        return plugin_item->GetItemValueSampleText();
    }
    //主窗口（用于绘制预览图）
    else if (is_main_window)
    {
        CString sample_str;
        switch (item_type)
        {
        case TDI_UP:
            sample_str = _T("88.8 KB/s");
            break;
        case TDI_DOWN:
            sample_str = _T("88.9 KB/s");
            break;
        case TDI_TOTAL_SPEED:
            sample_str = _T("90 KB/s");
            break;
        case TDI_TODAY_TRAFFIC:
            sample_str = _T("100 MB");
            break;
        case TDI_CPU:
            sample_str = _T("50 %");
            break;
        case TDI_MEMORY:
            sample_str = _T("51 %");
            break;
        case TDI_CPU_TEMP: case TDI_GPU_TEMP: case TDI_HDD_TEMP: case TDI_MAIN_BOARD_TEMP:
            sample_str = _T("40 °C");
            break;
        case TDI_CPU_FREQ:
            sample_str = _T("1.0 GHz");
            break;
        default:
            sample_str = _T("99");
            break;
        }
        return sample_str;
    }
    //任务栏窗口（用于计算任务栏窗口宽度）
    else
    {
        CString sample_str;
        switch (item_type)
        {
        //网速
        case TDI_UP:
        case TDI_DOWN:
        case TDI_TOTAL_SPEED:
        {
            wstring digits(theApp.m_taskbar_data.digits_number, L'8');      //根据数据位数生成指定个数的“8”
            bool hide_unit{ theApp.m_taskbar_data.hide_unit && theApp.m_taskbar_data.speed_unit != SpeedUnit::AUTO };
            if (theApp.m_taskbar_data.speed_short_mode)
            {
                if (hide_unit)
                    sample_str.Format(_T("%s."), digits.c_str());
                else
                    sample_str.Format(_T("%s.M/s"), digits.c_str());
            }
            else
            {
                if (hide_unit)
                    sample_str.Format(_T("%s.8"), digits.c_str());
                else
                    sample_str.Format(_T("%s.8MB/s"), digits.c_str());
            }
            if (!hide_unit && theApp.m_taskbar_data.separate_value_unit_with_space)
                sample_str += _T(' ');
            if (theApp.m_taskbar_data.speed_short_mode && !theApp.m_taskbar_data.unit_byte && !theApp.m_taskbar_data.hide_unit)
                sample_str += _T('b');
        }
            break;
        //占用率百分比
        case TDI_CPU:
        case TDI_MEMORY:
        case TDI_GPU_USAGE:
        case TDI_HDD_USAGE:
        {
            sample_str.Format(_T("%d"), usage_sample);
            if (!theApp.m_taskbar_data.hide_percent)
            {
                if (theApp.m_taskbar_data.separate_value_unit_with_space)
                    sample_str += _T(" %");
                else
                    sample_str += _T("%");
            }
            //内存显示不为已使用百分比时
            if (item_type == TDI_MEMORY)
            {
                if (theApp.m_taskbar_data.memory_display == MemoryDisplay::MEMORY_USED || theApp.m_taskbar_data.memory_display == MemoryDisplay::MEMORY_AVAILABLE)
                {
                    //宽度为总内存的宽度
                    sample_str = CCommon::DataSizeToString(static_cast<unsigned long long>(theApp.m_readings.totalMemoryKiB) * 1024, theApp.m_taskbar_data.separate_value_unit_with_space);
                }
            }
        }
            break;
        //温度
        case TDI_CPU_TEMP:
        case TDI_GPU_TEMP:
        case TDI_HDD_TEMP:
        case TDI_MAIN_BOARD_TEMP:
        {
            if (theApp.m_taskbar_data.separate_value_unit_with_space)
                sample_str = _T("99 °C");
            else
                sample_str = _T("99°C");
        }
            break;
        //CPU频率
        case TDI_CPU_FREQ:
        {
            if (theApp.m_taskbar_data.separate_value_unit_with_space)
                sample_str = _T("1.00 GHz");
            else
                sample_str = _T("1.00GHz");
        }
            break;
        //流量
        case TDI_TODAY_TRAFFIC:
        {
            if (theApp.m_taskbar_data.separate_value_unit_with_space)
                sample_str = _T("999.99 MB");
            else
                sample_str = _T("999.99MB");
        }
            break;
        }
        return sample_str;
    }
}

bool CommonDisplayItem::IsDoubleLineExclusive() const
{
    if (is_plugin)
    {
        auto* plugin = theApp.m_plugins.GetPluginByItem(plugin_item);
        if (plugin != nullptr && plugin->GetAPIVersion() >= 8)
        {
            return plugin_item->IsDoubleLineExclusive() == 1;
        }
    }
    return false;
}
