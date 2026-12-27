// TaskBarDlg.cpp : 实现文件
//

#include "stdafx.h"
#include "TrafficMonitor.h"
#include "TaskBarDlg.h"
#include "afxdialogex.h"
#include "TrafficMonitorDlg.h"
#include "WindowsSettingHelper.h"
#include "WIC.h"
#include "Nullable.hpp"
#include "DrawCommonFactory.h"
#include "WindowsWebExperienceDetector.h"
#include "TaskbarHelper.h"
#include "TaskbarRowLayout.h"
#include "../Builtins/BatteryReadings.h"
#include "TaskbarRingFrame.h"

static constexpr UINT_PTR RingAnimationTimer = 1251;

#ifdef DEBUG
// DX调试信息捕获
#include "dxgi1_3.h"
#include "DXProgrammableCapture.h"
#endif

// CTaskBarDlg 对话框

IMPLEMENT_DYNAMIC(CTaskBarDlg, CDialogEx)

CTaskBarDlg::CTaskBarDlg(CWnd* pParent /*=NULL*/)
    : CDialogEx(IDD_TASK_BAR_DIALOG, pParent)
{
}

CTaskBarDlg::~CTaskBarDlg()
{
    m_media_host.reset();
    for (auto iter = m_map_history_data.begin(); iter != m_map_history_data.end(); ++iter)
    {
        iter->second.clear();
    }
}

void CTaskBarDlg::DoDataExchange(CDataExchange* pDX)
{
    CDialogEx::DoDataExchange(pDX);
}

BEGIN_MESSAGE_MAP(CTaskBarDlg, CDialogEx)
    ON_WM_RBUTTONUP()
    ON_WM_INITMENU()
    ON_WM_MOUSEMOVE()
    ON_WM_MOUSELEAVE()
    ON_WM_LBUTTONDBLCLK()
    ON_WM_TIMER()
    ON_WM_PAINT()
    ON_WM_CLOSE()
    ON_WM_LBUTTONUP()
    ON_MESSAGE(WM_TABLET_QUERYSYSTEMGESTURESTATUS, &CTaskBarDlg::OnTabletQuerysystemgesturestatus)
    ON_WM_MOUSEWHEEL()
END_MESSAGE_MAP()

// CTaskBarDlg 消息处理程序

void CTaskBarDlg::ShowInfo(CDC* pDC)
{
    // A native draw buffer commits on destruction, even after an early return.
    // Keep monitoring idle while the media composition surface owns presentation.
    if (m_media_presented) return;
    HWND current_hwnd = this->GetSafeHwnd();
    if (current_hwnd == NULL || !IsWindow(this->GetSafeHwnd()))
        return;
    if (m_rect.IsRectEmpty() || m_rect.IsRectNull())
        return;
    if (m_supported_render_enums.IsD2D1Enabled())
    {
        auto last_update_layered_window_error =
            theApp.m_taskbar_data.update_layered_window_error_code;
        if (last_update_layered_window_error)
        {
            m_supported_render_enums.DisableD2D1();
            if (!m_supported_render_enums.IsD2D1WithDCompositionEnabled())
            {
                m_supported_render_enums.EnableDefaultOnly();
                LogWin32ApiErrorMessage(last_update_layered_window_error);
                CString error_info{};
                error_info.Format(
                    _T("Call UpdateLayeredWindowIndirect failed. Use GDI render instead. Error code = %ld."),
                    last_update_layered_window_error);
                CCommon::WriteLog(error_info, theApp.m_log_path.c_str());
                // 禁用D2D
                theApp.m_taskbar_data.disable_d2d = true;
                // 展示错误信息
                ::MessageBox(NULL, CCommon::LoadText(IDS_UPDATE_TASKBARDLG_FAILED_TIP), NULL, MB_OK | MB_ICONWARNING);
            }
        }
    }
    auto render_type = m_supported_render_enums.GetAutoFitEnum();
    CRect draw_rect{m_rect}; // 绘图的矩形区域
    draw_rect.MoveToXY(0, 0);

#ifdef DEBUG
    Microsoft::WRL::ComPtr<IDXGraphicsAnalysis> p_dxgi_analysis{};
#endif
    // 初始化DrawBuffer和DrawCommon栈内存
    AllInvolvedDrawCommonObjectsStorage all_involved_draw_common_objects{};
    IDrawCommon* draw_common_interface{nullptr};
    std::tie(std::ignore, draw_common_interface) =
        GetInterfaceFromAllInvolvedDrawCommonObjects(
            all_involved_draw_common_objects,
            render_type,
            {{DrawCommonHelper::RenderType::DEFAULT,
              [&](IDrawBuffer* p_draw_buffer_interface, IDrawCommon* p_draw_common_interface)
              {
                  auto p_draw_buffer = static_cast<CDrawDoubleBuffer*>(p_draw_buffer_interface);
                  auto p_draw_common = static_cast<CDrawCommon*>(p_draw_common_interface);

                  // 必须先于绘图对象构造
                  EmplaceAt(p_draw_buffer, pDC, draw_rect);
                  // 这里构造绘图对象
                  EmplaceAt(p_draw_common);
                  p_draw_common->Create(p_draw_buffer->GetMemDC(), nullptr);
                  p_draw_common->FillRect(draw_rect, theApp.m_taskbar_data.back_color); // 填充背景色
                  p_draw_common->SetFont(&m_font);
                  p_draw_common->SetBackColor(theApp.m_taskbar_data.back_color);
              }},
             {DrawCommonHelper::RenderType::D2D1_WITH_DCOMPOSITION,
              [&](IDrawBuffer* p_draw_buffer_interface, IDrawCommon* p_draw_common_interface)
              {
                  auto p_draw_buffer = static_cast<CTaskBarDlgDrawBufferUseDComposition*>(p_draw_buffer_interface);
                  auto p_draw_common = static_cast<CTaskBarDlgDrawCommon*>(p_draw_common_interface);

                  auto& ref_d2d1_app_support = theApp.m_d2d_taskbar_draw_common_support.Get();
                  m_d2d1_device_context_support.Get().SetWorkingDevice(
                      ref_d2d1_app_support.GetDCompositionDevice(),
                      ref_d2d1_app_support.GetD3D10Device1(),
                      m_hWnd);
                  // 这里与上面相反，是先构造DrawCommon再构造Buffer
                  // 这里构造绘图对象
                  EmplaceAt(p_draw_common);
                  D2D1_SIZE_U d2d_size;
                  d2d_size.width = draw_rect.Width();
                  d2d_size.height = draw_rect.Height();
                  p_draw_common->Create(
                      this->m_taskbar_draw_common_window_support.Get(),
                      this->m_d2d1_device_context_support.Get(),
                      d2d_size);
                  // 仅透明时，且UpdateLayeredWindowIndirect失败时，启用此渲染器，默认初始化为全黑，alpha=1
                  p_draw_common->FillRect(draw_rect, theApp.m_taskbar_data.back_color,
                      theApp.m_taskbar_data.IsTaskbarTransparent() ? 0 : static_cast<BYTE>(theApp.m_taskbar_data.backgroundOpacity * 255 / 100));
                  p_draw_common->SetFont(&m_font);
                  p_draw_common->SetBackColor(theApp.m_taskbar_data.back_color);
                  // 构造buffer
                  EmplaceAt(p_draw_buffer, this->m_d2d1_device_context_support.Get());
              }},
             {DrawCommonHelper::RenderType::D2D1,
              [&](IDrawBuffer* p_draw_buffer_interface, IDrawCommon* p_draw_common_interface)
              {
                  auto p_draw_buffer = static_cast<CTaskBarDlgDrawBuffer*>(p_draw_buffer_interface);
                  auto p_draw_common = static_cast<CTaskBarDlgDrawCommon*>(p_draw_common_interface);

                  auto& ref_d2d1_app_support = theApp.m_d2d_taskbar_draw_common_support.Get();
                  m_d2d1_device_context_support.Get().SetWorkingDevice(ref_d2d1_app_support.GetD3D10Device1());
                  // 这里与上面相反，是先构造DrawCommon再构造Buffer
                  // 这里构造绘图对象
                  EmplaceAt(p_draw_common);
                  D2D1_SIZE_U d2d_size;
                  d2d_size.width = draw_rect.Width();
                  d2d_size.height = draw_rect.Height();
                  p_draw_common->Create(
                      this->m_taskbar_draw_common_window_support.Get(),
                      this->m_d2d1_device_context_support.Get(),
                      d2d_size);
                  // 仅透明时启用此渲染器，默认初始化为全黑，alpha=1
                  p_draw_common->FillRect(draw_rect, 0x00000000, 1);
                  p_draw_common->SetFont(&m_font);
                  p_draw_common->SetBackColor(theApp.m_taskbar_data.back_color);
                  // 构造buffer
                  CSize draw_size{draw_rect.Width(), draw_rect.Height()};
                  EmplaceAt(p_draw_buffer,
                            this->m_taskbar_draw_common_window_support.Get(),
                            this->m_d2d1_device_context_support.Get(),
                            draw_size,
                            current_hwnd);

#ifdef DEBUG
                  DXGIGetDebugInterface1(0, IID_PPV_ARGS(&p_dxgi_analysis));
                  if (p_dxgi_analysis)
                  {
                      p_dxgi_analysis->BeginCapture();
                  }
#endif
              }}});
    IDrawCommon& draw = *draw_common_interface;
    if (m_mouse_inside)
    {
        CRect hover_rect=draw_rect;
        hover_rect.DeflateRect(1, 1);
        draw.DrawRectOutLine(hover_rect, theApp.GetThemeColor(), 1, false, 128, DPI(4));
    }
    if (m_ring_position.side > 0) DrawStatusRing(draw);
    // 绘制任务栏项目
    for (auto iter = m_item_widths.begin(); iter != m_item_widths.end(); ++iter)
    {
        CRect item_rect = m_item_rects[*iter];
        if (!item_rect.IsRectEmpty())
        {
            if (iter->IsPlugin())
                DrawPluginItem(draw, iter->PluginItem(), item_rect, iter->item_width.label_width, iter->is_double_line);
            else
                DrawDisplayItem(draw, iter->ItemType(), item_rect, iter->item_width.label_width, iter->is_double_line);
        }
    }

#ifdef DEBUG
    if (p_dxgi_analysis)
    {
        p_dxgi_analysis->EndCapture();
    }
#endif
}

void CTaskBarDlg::RefreshRingContrast()
{
    HIGHCONTRASTW contrast{ sizeof(contrast) };
    m_ring_high_contrast = SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0) &&
        (contrast.dwFlags & HCF_HIGHCONTRASTON);
    BOOL motion{};
    m_ring_motion = !m_ring_high_contrast &&
        SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &motion, 0) && motion;
}

int CTaskBarDlg::RingAt(POINT client) const
{
    if (m_media_presented || m_ring_position.side <= 0) return -1;
    return m_ring_strip.Hit(client.x - m_ring_position.x, client.y - m_ring_position.y);
}

int CTaskBarDlg::RingAction(int index, bool right) const
{
    const auto& settings = theApp.m_taskbar_data;
    if (index < 0 || m_media_presented || !settings.status_ring) return 0;
    const auto& items = settings.ring_settings.Layout().items;
    if (static_cast<size_t>(index) >= items.size() || !items[index].enabled) return 0;
    return right ? items[index].rightClick : items[index].click;
}

void CTaskBarDlg::DrawStatusRing(IDrawCommon& drawer)
{
    const auto& settings = theApp.m_taskbar_data;
    const auto bg = settings.back_color;
    const bool light = settings.IsTaskbarTransparent() || settings.backgroundOpacity < 50
        ? CWindowsSettingHelper::IsWindows10LightTheme()
        : GetRValue(bg) * 299 + GetGValue(bg) * 587 + GetBValue(bg) * 114 > 145000;
    auto palette = TaskbarStatusRing::Colors(light);
    if (m_ring_high_contrast)
    {
        const auto ink = ::GetSysColor(COLOR_WINDOWTEXT);
        const auto argb = 0xff000000u | (GetRValue(ink) << 16) | (GetGValue(ink) << 8) | GetBValue(ink);
        palette = {argb, argb, argb, true};
    }
    const auto& layout = settings.ring_settings.Layout();
    const auto& strip = m_ring_strip;
    if (strip.slots.empty()) return;
    auto frame = TaskbarStatusRing::SampleFrame(theApp.m_readings, TaskbarStatusRing::RequiredSources(layout));
    bool animate{};
    if (frame.charging && m_ring_motion) frame.phase = 1 + static_cast<int>(GetTickCount64() % 2000 / 20);

    // Upload the whole strip once. The D2D backend intentionally owns a single
    // upload surface; drawing mixed sizes separately would recreate it per icon.
    m_ring_pixels.assign(static_cast<size_t>(strip.width) * strip.height, 0u);
    for (size_t i = 0; i < strip.slots.size(); ++i)
    {
        const auto& slot = strip.slots[i];
        if (static_cast<size_t>(slot.index) >= layout.items.size()) continue;
        const auto& design = layout.items[slot.index];
        auto& image = m_ring_images[i];
        const auto scene = TaskbarStatusRing::ResolveLive(design, frame, palette);
        if (!image.Update(slot.side, design, scene, palette)) continue;
        animate |= scene.animating;
        for (int y = 0; y < slot.side; ++y)
            std::copy_n(image.Pixels() + y * slot.side, slot.side,
                m_ring_pixels.data() + (slot.y + y) * strip.width + slot.x);
    }
    if (animate != m_ring_timer)
    {
        if (animate) m_ring_timer = SetTimer(RingAnimationTimer, 33, nullptr) != 0;
        else { KillTimer(RingAnimationTimer); m_ring_timer = false; }
    }
    drawer.DrawPixels(CPoint(m_ring_position.x, m_ring_position.y), CSize(strip.width, strip.height), m_ring_pixels.data());
}

void CTaskBarDlg::DrawDisplayItem(IDrawCommon& drawer, DisplayItem type, CRect rect, int label_width, bool vertical)
{
    // 绘制状态条
    if (type == TDI_CPU || type == TDI_MEMORY || type == TDI_GPU_USAGE || type == TDI_CPU_TEMP
        || type == TDI_GPU_TEMP || type == TDI_HDD_TEMP || type == TDI_MAIN_BOARD_TEMP || type == TDI_HDD_USAGE
        || type == TDI_UP || type == TDI_DOWN || type == TDI_TOTAL_SPEED/* ||type==TDI_CPU_FREQ*/)
    {
        int figure_value{};
        switch (type)
        {
        case TDI_CPU:
            figure_value = theApp.m_readings.cpuUsage;
            break;
        case TDI_MEMORY:
            figure_value = theApp.m_readings.memoryUsage;
            break;
        case TDI_GPU_USAGE:
            figure_value = theApp.m_readings.gpuUsage;
            break;
        case TDI_CPU_TEMP:
            figure_value = theApp.m_readings.cpuTemperature;
            break;
        case TDI_GPU_TEMP:
            figure_value = theApp.m_readings.gpuTemperature;
            break;
        case TDI_HDD_TEMP:
            figure_value = theApp.m_readings.diskTemperature;
            break;
        case TDI_MAIN_BOARD_TEMP:
            figure_value = theApp.m_readings.boardTemperature;
            break;
        case TDI_HDD_USAGE:
            figure_value = theApp.m_readings.diskUsage;
            break;
        //case TDI_CPU_FREQ:
        //    figure_value = theApp.m_readings.cpuFrequency;
        //    break;
        case TDI_UP:
            figure_value = CalculateNetspeedPercent(theApp.m_readings.upBytesPerSecond);
            break;
        case TDI_DOWN:
            figure_value = CalculateNetspeedPercent(theApp.m_readings.downBytesPerSecond);
            break;
        case TDI_TOTAL_SPEED:
            figure_value = CalculateNetspeedPercent(theApp.m_readings.downBytesPerSecond + theApp.m_readings.upBytesPerSecond);
            break;
        default:
            break;
        }

        if ((type != TDI_UP && type != TDI_DOWN && type != TDI_TOTAL_SPEED) && theApp.m_taskbar_data.show_status_bar
            || (type == TDI_UP || type == TDI_DOWN || type == TDI_TOTAL_SPEED) && theApp.m_taskbar_data.show_netspeed_figure)
        {
            if (theApp.m_taskbar_data.cm_graph_type)
            {
                AddHisToList(type, figure_value);
                TryDrawGraph(drawer, rect, type);
            }
            else
            {
                TryDrawStatusBar(drawer, rect, figure_value);
            }
        }
    }

    DrawItemContent(drawer, type, rect, label_width, vertical);
}

void CTaskBarDlg::DrawPluginItem(IDrawCommon& drawer, IPluginItem* item, CRect rect, int label_width, bool vertical)
{
    if (item == nullptr)
        return;

    //绘制资源占用图
    ITMPlugin* plugin = theApp.m_plugins.GetPluginByItem(item);
    if (theApp.m_taskbar_data.show_status_bar && plugin != nullptr && plugin->GetAPIVersion() >= 6)
    {
        if (item->IsDrawResourceUsageGraph())
        {
             int figure_value = item->GetResourceUsageGraphValue() * 100;
            //横向滚动图
            if (theApp.m_taskbar_data.cm_graph_type)
            {
                AddHisToList(item, figure_value);
                TryDrawGraph(drawer, rect, item);
            }
            //柱状图
            else
            {
                TryDrawStatusBar(drawer, rect, figure_value);
            }
        }
    }

    if (plugin != nullptr && plugin->GetAPIVersion() >= 2)
        plugin->OnExtenedInfo(ITMPlugin::EI_DRAW_TASKBAR_WND, L"1");
    DrawItemContent(drawer, item, rect, label_width, vertical, plugin);
}

void CTaskBarDlg::DrawItemContent(IDrawCommon& drawer, CommonDisplayItem content, CRect rect,
    int label_width, bool vertical, ITMPlugin* plugin)
{
    const auto [label_text_color, value_text_color] = theApp.m_taskbar_data.ItemColors(content);
    if (label_width > 0)
    {
        CRect label = rect;
        if (vertical)
            rect.top = label.bottom = label.top + label.Height() / 2;
        else
            rect.left = label.right = label.left + label_width;
        drawer.DrawWindowText(label, theApp.m_taskbar_data.disp_str.GetConst(content).c_str(), label_text_color,
            vertical ? IDrawCommon::Alignment::CENTER : IDrawCommon::Alignment::LEFT);
    }

    auto* item = content.PluginItem();
    if (item && item->IsCustomDraw())
    {
        //根据背景色的亮度判断深色还是浅色模式
        const COLORREF& bk{ theApp.m_taskbar_data.back_color };
        int background_brightness{ (GetRValue(bk) + GetGValue(bk) + GetBValue(bk)) / 3 };
        //由插件自绘
        if (plugin != nullptr && plugin->GetAPIVersion() >= 2)
        {
            plugin->OnExtenedInfo(ITMPlugin::EI_LABEL_TEXT_COLOR, std::to_wstring(label_text_color).c_str());
            plugin->OnExtenedInfo(ITMPlugin::EI_VALUE_TEXT_COLOR, std::to_wstring(value_text_color).c_str());
        }
        drawer.SetTextColor(value_text_color);
        //需要rtti
        if (typeid(drawer) == typeid(CDrawCommon))
        {
            auto* p_dc = static_cast<CDrawCommon&>(drawer).GetDC();
            item->DrawItem(p_dc->GetSafeHdc(), rect.left, rect.top, rect.Width(), rect.Height(), background_brightness < 128);
            p_dc->SelectObject(&m_font);
        }
        else if (typeid(drawer) == typeid(CTaskBarDlgDrawCommon))
        {
            auto& ref_d2d1_drawer = static_cast<CTaskBarDlgDrawCommon&>(drawer);
            ref_d2d1_drawer.ExecuteGdiOperation(rect,
                [item, rect, background_brightness](HDC gdi_dc)
                { item->DrawItem(gdi_dc,
                    rect.left,
                    rect.top,
                    rect.Width(),
                    rect.Height(),
                    background_brightness < 128); });
        }
        if (plugin != nullptr && plugin->GetAPIVersion() >= 8)
            item->DrawItemEx(&drawer, rect.left, rect.top, rect.Width(), rect.Height(), background_brightness < 128);
        return;
    }

    const auto alignment = vertical ? IDrawCommon::Alignment::CENTER :
        theApp.m_taskbar_data.value_right_align ? IDrawCommon::Alignment::RIGHT : IDrawCommon::Alignment::LEFT;
    drawer.DrawWindowText(rect, content.GetItemValueText(false), value_text_color, alignment);
}

void CTaskBarDlg::MoveWindow(CRect rect)
{
    if (IsWindow(GetSafeHwnd()))
    {
        ::MoveWindow(GetSafeHwnd(), rect.left, rect.top, rect.Width(), rect.Height(), TRUE);
    }
}

void CTaskBarDlg::DisableRenderFeatureIfNecessary(CSupportedRenderEnums& ref_supported_render_enums)
{
    // Win11 uses one non-layered HWND for both composition surfaces and mouse input.
    if (theApp.m_win_version.IsWindows11OrLater() && ref_supported_render_enums.IsD2D1WithDCompositionEnabled())
    {
        ref_supported_render_enums.DisableD2D1();
        return;
    }
    bool is_transparent = theApp.m_taskbar_data.IsTaskbarTransparent();
    // UpdateLayeredWindowIndirect失败则禁用D2D
    if (theApp.m_taskbar_data.update_layered_window_error_code)
    {
        ref_supported_render_enums.DisableD2D1();
    }
    // 不符合条件则启用Default（MFC）
    // A transparent window must keep the alpha (D2D) renderer: forcing the default renderer paints an
    // opaque background whose color key can no longer match after the transparency colors are paired.
    if (!is_transparent || theApp.m_taskbar_data.disable_d2d)
    {
        ref_supported_render_enums.EnableDefaultOnly();
    }
}

void CTaskBarDlg::TryDrawStatusBar(IDrawCommon& drawer, const CRect& rect_bar, int usage_percent)
{
    //限制范围
    if (usage_percent > 100)
        usage_percent = 100;
    if (usage_percent < 0)
        usage_percent = 0;
    COLORREF graph_color = theApp.m_taskbar_data.GetUsageGraphColor();
    CSize fill_size = CSize(rect_bar.Width() * usage_percent / 100, rect_bar.Height());
    CRect rect_fill(rect_bar.TopLeft(), fill_size);
    if (theApp.m_taskbar_data.show_graph_dashed_box)
        drawer.DrawRectOutLine(rect_bar, graph_color, 1, true);
    drawer.FillRect(rect_fill, graph_color);
}

bool CTaskBarDlg::AdjustWindowPos(bool force_adjust)
{
    if (this->GetSafeHwnd() == NULL || !IsWindow(this->GetSafeHwnd()))
        return false;

    if (m_is_width_changed)
        force_adjust = true;

    if (force_adjust)
        ResetTaskbarPos();

    ::GetWindowRect(m_hTaskbar, m_rcTaskbar);   //获得任务栏的矩形区域

    static bool last_taskbar_on_top_or_bottom;
    CheckTaskbarOnTopOrBottom();
    if (force_adjust || m_taskbar_on_top_or_bottom != last_taskbar_on_top_or_bottom)
    {
        CalculateWindowSize();
        last_taskbar_on_top_or_bottom = m_taskbar_on_top_or_bottom;
        force_adjust = true;
    }

    AdjustTaskbarWndPos(force_adjust);

    //如果窗口没有被成功嵌入到任务栏，窗口移动到了基于屏幕左上角的绝对位置，则修正窗口的位置
    if (m_connot_insert_to_task_bar)
    {
        CRect rc_parent;
        ::GetWindowRect(GetParentHwnd(), rc_parent);
        CRect rect{ m_rect };
        rect.MoveToXY(rect.left + rc_parent.left, rect.top + rc_parent.top);
        this->MoveWindow(rect);

        if (::GetForegroundWindow() == m_hTaskbar)   //在窗口无法嵌入任务栏时，如果焦点设置在了任务栏上，则让窗口置顶
        {
            SetWindowPos(&wndTopMost, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE);         //设置置顶
        }
    }

    m_is_width_changed = false;     //调整完窗口位置重置标志
    return true;
}

void CTaskBarDlg::ApplyWindowTransparentColor()
{
    // Only the GDI color key must wait while the media composition surface is presented: the key
    // punches transparent holes through media pixels that match the key color. The alpha renderers
    // set plain window styles and must track settings in every presentation state, otherwise a
    // save made while media is presented leaves stale transparency until restart.
    if (m_media_presented
        && m_supported_render_enums.GetAutoFitEnum() == DrawCommonHelper::RenderType::DEFAULT)
        return;
#ifndef COMPILE_FOR_WINXP
    if (theApp.IsWindows11Taskbar())      //Windows11下背景色不使用纯黑色，以解决深色模式下右键菜单无法弹出的问题
    {
        if (theApp.m_taskbar_data.transparent_color == 0 && theApp.m_taskbar_data.back_color == 0)
        {
            theApp.m_taskbar_data.transparent_color = 1;
            theApp.m_taskbar_data.back_color = 1;
        }
    }
    if ((theApp.m_taskbar_data.transparent_color != 0) && theApp.m_taksbar_transparent_color_enable)
    {
        auto render_type = m_supported_render_enums.GetAutoFitEnum();
        switch (render_type)
        {
            using namespace DrawCommonHelper;
        case RenderType::D2D1_WITH_DCOMPOSITION:
            // D2D绘图并使用DComposition混合，不设置任何属性
            break;
        case RenderType::D2D1:
            // D2D绘图直接使用alpha混合，只设置 WS_EX_LAYERED
            SetWindowLong(m_hWnd, GWL_EXSTYLE, GetWindowLong(m_hWnd, GWL_EXSTYLE) | WS_EX_LAYERED);
            break;
        case RenderType::DEFAULT:
            // GDI绘图使用色键抠像
            // 仅在透明且不使用自动决定背景颜色时启动D2D渲染器
            SetWindowLong(m_hWnd, GWL_EXSTYLE, GetWindowLong(m_hWnd, GWL_EXSTYLE) | WS_EX_LAYERED);
            SetLayeredWindowAttributes(theApp.m_taskbar_data.transparent_color, 0, LWA_COLORKEY);
        }
    }
    else
    {
        SetWindowLong(m_hWnd, GWL_EXSTYLE, GetWindowLong(m_hWnd, GWL_EXSTYLE) & ~WS_EX_LAYERED);
    }
#endif // !COMPILE_FOR_WINXP
}

bool CTaskBarDlg::SetMediaPresentation(bool visible)
{
    if (m_media_presented == visible) return true;
    try
    {
        if (m_d2d1_device_context_support.HasValue())
        {
            auto& composition = m_d2d1_device_context_support.Get().GetNullableDCompositionHelper();
            if (composition) composition.Get().SetVisible(!visible);
        }
    }
    catch (CDCompositionException& error)
    {
        m_media_presented = false;
        m_d2d1_device_context_support.Get().RequestDCompositionDeviceRecreate(error.GetHResult());
        RedrawWindow(nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);
        return false;
    }
    m_media_presented = visible;
    // A window style application skipped while presented must be restored when the media
    // surface hides, or the window keeps the pre-presentation transparency state.
    if (!visible) ApplyWindowTransparentColor();
    if (m_media_host) m_media_host->GeometryChanged();
    // Switching surfaces never changes HWND layering or its hit-test region.
    RedrawWindow(nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);
    return true;
}

void CTaskBarDlg::MediaGeometryChanged()
{
    if (m_media_host) m_media_host->GeometryChanged();
}

//bool CTaskBarDlg::IsTaskbarChanged()
//{
//    bool is_scendary_display;
//    static HWND last_taskbar_handle{};
//    HWND taskbar_handle = FindTaskbarHandle(is_scendary_display);
//    bool changed{ false };
//    if (last_taskbar_handle != taskbar_handle)
//    {
//        changed = true;
//        last_taskbar_handle = taskbar_handle;
//    }
//    return changed;
//}

void CTaskBarDlg::WidthChanged()
{
    m_is_width_changed = true;
}

const CRect& CTaskBarDlg::GetRectForDpiCheck() const
{
    return m_rcTaskbar;
}

UINT CTaskBarDlg::GetDPI() const
{
    return m_taskbar_dpi;
}

void CTaskBarDlg::SetDPI(UINT dpi)
{
    m_taskbar_dpi = dpi;
}

UINT CTaskBarDlg::DPI(UINT pixel) const
{
    return m_taskbar_dpi * pixel / 96;
}

int CTaskBarDlg::DPI(int pixel) const
{
    return static_cast<int>(m_taskbar_dpi) * pixel / 96;
}

LONG CTaskBarDlg::DPI(LONG pixel) const
{
    return static_cast<LONG>(m_taskbar_dpi) * pixel / 96;
}

void CTaskBarDlg::DPI(CRect& rect) const
{
    rect.left = DPI(rect.left);
    rect.right = DPI(rect.right);
    rect.top = DPI(rect.top);
    rect.bottom = DPI(rect.bottom);
}

CTaskBarDlg::ClassCheckWindowMonitorDPIAndHandle CTaskBarDlg::CheckWindowMonitorDPIAndHandle{};

UINT CTaskBarDlg::ClassCheckWindowMonitorDPIAndHandle::buffered_dpi_x{0};
UINT CTaskBarDlg::ClassCheckWindowMonitorDPIAndHandle::buffered_dpi_y{0};
UINT CTaskBarDlg::ClassCheckWindowMonitorDPIAndHandle::dpi_x{0};
UINT CTaskBarDlg::ClassCheckWindowMonitorDPIAndHandle::dpi_y{0};

HWND CTaskBarDlg::FindTaskbarHandle(bool& is_scendary_display)
{
    is_scendary_display = false;
    HWND hTaskbar = nullptr;
    //显示在副显示器上
    if (theApp.m_taskbar_data.show_taskbar_wnd_in_secondary_display && CWindowsSettingHelper::IsTaskbarShowingInAllDisplays())
    {
        //获取所有副显示器的任务栏
        std::vector<HWND> secondary_taskbars;
        CTaskbarHelper::GetAllSecondaryDisplayTaskbar(secondary_taskbars);
        if (!secondary_taskbars.empty())
        {
            int index = theApp.m_taskbar_data.secondary_display_index;
            if (index < 0)
                index = 0;
            if (index >= static_cast<int>(secondary_taskbars.size()))
                index = static_cast<int>(secondary_taskbars.size()) - 1;
            hTaskbar = secondary_taskbars[index];
            if (hTaskbar != nullptr)
                is_scendary_display = true;
        }
    }
    if (hTaskbar == nullptr)
        hTaskbar = ::FindWindow(_T("Shell_TrayWnd"), NULL);

    return hTaskbar;
}

void CTaskBarDlg::SetTextFont()
{
    //如果m_font已经关联了一个字体资源对象，则释放它
    if (m_font.m_hObject)
    {
        m_font.DeleteObject();
    }
    //创建新的字体
    theApp.m_taskbar_data.font.Create(m_font, GetDPI());
}

void CTaskBarDlg::ApplySettings()
{
    SetTextFont();
    CalculateWindowSize();
    if (m_media_host) m_media_host->AppearanceChanged();
}

void CTaskBarDlg::CalculateWindowSize()
{
    bool horizontal_arrange = theApp.m_taskbar_data.horizontal_arrange && m_taskbar_on_top_or_bottom;
    if (!theApp.m_taskbar_data.status_ring && theApp.m_taskbar_data.display_item.IsEmpty() &&
        theApp.m_taskbar_data.plugin_display_item.data().empty())
        theApp.m_taskbar_data.display_item.Add(TDI_UP);        //至少显示一项

    m_item_widths.clear();
    m_item_rects.clear();
    //显示项目的宽度
    std::map<CommonDisplayItem, ItemWidth> item_widths;

    auto* previous_font = m_pDC->SelectObject(&m_font);
    //计算标签和数值的宽度
    //const auto& item_map = theApp.m_taskbar_data.disp_str.GetAllItems();
    for (auto iter = theApp.m_plugins.AllDisplayItemsWithPlugins().begin(); iter != theApp.m_plugins.AllDisplayItemsWithPlugins().end(); ++iter)
    {
        if (iter->IsPlugin())
        {
            auto plugin = iter->PluginItem();
            if (plugin != nullptr && theApp.m_taskbar_data.plugin_display_item.Contains(plugin->GetItemId()))
            {
                //标签宽度
                int& label_width{ item_widths[*iter].label_width };
                //数值宽度
                int& value_width{ item_widths[plugin].value_width };
                const bool custom = plugin->IsCustomDraw();
                const auto& label = theApp.m_taskbar_data.disp_str.GetConst(plugin);
                // Only the system battery opts into a host label ahead of custom artwork.
                const bool drawLabel = !custom || (plugin->GetItemId() == std::wstring_view(BatteryReadings::System)
                    && label.find_first_not_of(L" \t") != std::wstring::npos);
                label_width = drawLabel ? m_pDC->GetTextExtent(label.c_str()).cx : 0;
                value_width = custom ? theApp.m_plugins.GetItemWidth(plugin, m_pDC)
                    : m_pDC->GetTextExtent(plugin->GetItemValueSampleText()).cx;
            }
        }
        else
        {
            //标签宽度
            item_widths[*iter].label_width = m_pDC->GetTextExtent(theApp.m_taskbar_data.disp_str.GetConst(*iter).c_str()).cx;
            //数值宽度
            CString sample_str = iter->GetItemValueSampleText(false);
            item_widths[*iter].value_width = m_pDC->GetTextExtent(sample_str).cx;
        }
    }

    auto item_order{ theApp.m_taskbar_data.item_order.GetAllDisplayItemsWithOrder() };
    for (const auto& item : item_order)
    {
        if (theApp.IsTaksbarItemDisplayed(item))
        {
            ItemWidthInfo width_info = item;
            width_info.item_width = item_widths[item];
            m_item_widths.push_back(width_info);
        }
    }

    int item_count = static_cast<int>(m_item_widths.size());

    auto last_window_width{ m_window_width };
    auto last_window_height{ m_window_height };

    //计算窗口总宽度/高度和矩形区域
    if (IsTasksbarOnTopOrBottom())  //任务栏在桌面的顶部或底部时
    {
        if (!horizontal_arrange)
            m_window_height = TASKBAR_WND_HEIGHT;
        else
            m_window_height = TASKBAR_WND_HEIGHT * 2 / 3;

        m_window_width = 0;
        if (theApp.m_taskbar_data.horizontal_arrange)   //水平排列时
        {
            CRect item_rect{};
            int index = 0;
            for (auto iter = m_item_widths.begin(); iter != m_item_widths.end(); ++iter)
            {
                m_window_width += iter->item_width.TotalWidth();
                if (index > 0)
                    item_rect.MoveToX(item_rect.right + DPI(theApp.m_taskbar_data.item_space));
                item_rect.right = item_rect.left + iter->item_width.TotalWidth();
                item_rect.bottom = item_rect.top + m_window_height;
                m_item_rects[*iter] = item_rect;
                index++;
            }
            m_window_width += DPI(theApp.m_taskbar_data.item_space) * item_count;   //加上每个标签间的空隙
        }
        else if (theApp.m_taskbar_data.explicit_item_rows)
        {
            std::vector<TaskbarRowLayout::Item> rows;
            for (const auto& item : m_item_widths)
            {
                const auto found = theApp.m_taskbar_data.item_rows.find(item.StableId());
                const int row = found == theApp.m_taskbar_data.item_rows.end() ? 0 : found->second;
                rows.push_back({row, item.item_width.label_width, item.item_width.value_width, item.IsDoubleLineExclusive()});
            }
            const auto layout = TaskbarRowLayout::Calculate(rows, DPI(theApp.m_taskbar_data.item_space),
                m_window_height, DPI(theApp.m_taskbar_data.vertical_margin));
            for (size_t index = 0; index < m_item_widths.size(); ++index)
            {
                auto& item = m_item_widths[index];
                const auto& placement = layout.items[index];
                m_item_rects[item].SetRect(placement.left, placement.top, placement.right, placement.bottom);
                item.is_double_line = placement.double_line;
            }
            m_window_width = layout.width;
        }
        else        // Legacy imported layouts retain their original paired/full-height arrangement.
        {
            int current_x = DPI(theApp.m_taskbar_data.item_space); // 初始 X 坐标为左侧空隙
            int item_space = DPI(theApp.m_taskbar_data.item_space);

            //计算两个一组时上下区域的垂直位置
            int item_height = m_window_height / 2;
            int y_pos_up = -DPI(theApp.m_taskbar_data.vertical_margin) / 2;
            int y_pos_down = y_pos_up + item_height + DPI(theApp.m_taskbar_data.vertical_margin);

            int width0 = 0;
            int max_width0 = 0;
            bool has_first_item = false;
            auto first_iter = m_item_widths.end(); // 用于保存当前列第一个项目的迭代器，以便后续修正其宽度

            for (auto iter = m_item_widths.begin(); iter != m_item_widths.end(); ++iter)
            {
                if (iter->IsDoubleLineExclusive())
                {
                    // 如果前面有未配对的单行项目，它现在被迫单独成列，应该占两行
                    if (has_first_item)
                    {
                        int col_width = max_width0; // 占两行时，宽度使用 MaxWidth()
                        m_item_rects[*first_iter].SetRect(current_x, 0, current_x + col_width, m_window_height);
                        first_iter->is_double_line = true;

                        current_x += col_width + item_space;
                        has_first_item = false;
                    }

                    // 处理当前的独占双行项目，单独成列，占两行
                    int col_width = iter->item_width.MaxWidth();
                    m_item_rects[*iter].SetRect(current_x, 0, current_x + col_width, m_window_height);
                    iter->is_double_line = true;

                    current_x += col_width + item_space;
                }
                else
                {
                    iter->is_double_line = false;
                    if (!has_first_item)
                    {
                        // 当前列的第一个项目（上半部分），占一行
                        width0 = iter->item_width.TotalWidth();
                        max_width0 = iter->item_width.MaxWidth();

                        first_iter = iter;
                        // 暂时设置 rect，right 边界会在配对成功或循环结束时根据列最大宽度进行修正
                        m_item_rects[*iter].SetRect(current_x, y_pos_up, current_x + width0, y_pos_up + item_height);

                        has_first_item = true;
                    }
                    else
                    {
                        // 当前列的第二个项目（下半部分），占一行，与第一个项目组成一列
                        int col_width = max(width0, iter->item_width.TotalWidth());

                        // 修正第一个项目的右边界，确保同一列的两个项目宽度一致
                        m_item_rects[*first_iter].right = current_x + col_width;

                        // 设置第二个项目的矩形区域
                        m_item_rects[*iter].SetRect(current_x, y_pos_down, current_x + col_width, y_pos_down + item_height);

                        current_x += col_width + item_space;
                        has_first_item = false;
                    }
                }
            }

            // 循环结束后，如果还有未配对的单行项目（例如项目总数为奇数，且最后一个不是独占双行），它单独成列，应该占两行
            if (has_first_item)
            {
                int col_width = max_width0; // 占两行时，宽度使用 MaxWidth()
                m_item_rects[*first_iter].SetRect(current_x, 0, current_x + col_width, m_window_height);
                first_iter->is_double_line = true;

                current_x += col_width + item_space;
            }

            // 保存总宽度
            m_window_width = current_x;
        }
    }
    else        //任务栏在桌面两侧时
    {
        m_window_width = 0;
        m_window_height = 0;
        CRect item_rect;
        for (auto iter = m_item_widths.begin(); iter != m_item_widths.end(); ++iter)
        {
            //所有标签中最大的宽度即为窗口宽度
            if (m_window_width < iter->item_width.TotalWidth())
                m_window_width = iter->item_width.TotalWidth();

            int item_height = TASKBAR_WND_HEIGHT / 2;
            if (iter->IsDoubleLineExclusive())
                item_height = TASKBAR_WND_HEIGHT;

            //计算矩形区域
            item_rect.top = m_window_height;
            item_rect.bottom = item_rect.top + item_height;
            int item_width = min(m_window_width, m_rcTaskbar.Width() - DPI(2));
            item_rect.left = 0;
            item_rect.right = item_rect.left + item_width;
            m_item_rects[*iter] = item_rect;

            m_window_height += item_height;
            m_window_height += DPI(theApp.m_taskbar_data.item_space);
        }
    }

    // Reserve the leading strip without renumbering modules or disturbing row pairing.
    const bool horizontal = IsTasksbarOnTopOrBottom();
    const int side = horizontal ? m_window_height : TASKBAR_WND_HEIGHT;
    const int available = horizontal ? m_window_width : (std::min)(static_cast<int>(m_rcTaskbar.Width()) - DPI(2),
        (std::max)(m_window_width, side));
    // Paired rows already leave a gap before the first label.
    const int gap = m_item_rects.empty() || (horizontal && !horizontal_arrange)
        ? 0 : DPI(theApp.m_taskbar_data.item_space);
    m_ring_position = TaskbarStatusRing::Place(theApp.m_taskbar_data.status_ring, horizontal, side, gap, available);
    if (m_ring_position.side > 0)
    {
        const auto& layout = theApp.m_taskbar_data.ring_settings.Layout();
        m_ring_strip.Arrange(layout, horizontal, m_ring_position.side, DPI(layout.spacing));
        m_ring_images.resize(m_ring_strip.slots.size());
        if (horizontal) m_ring_position.offsetX = m_ring_strip.width + gap;
        else m_ring_position.offsetY = m_ring_strip.height + gap;
        for (auto& entry : m_item_rects)
            entry.second.OffsetRect(m_ring_position.offsetX, m_ring_position.offsetY);
        if (!horizontal) m_window_width = (std::max)(m_window_width, m_ring_position.side);
        if (horizontal && m_item_rects.empty()) m_window_width = 0;
        m_window_width += m_ring_position.offsetX;
        m_window_height += m_ring_position.offsetY;
    }
    else if (!m_ring_images.empty())
    {
        m_ring_images.clear();
        m_ring_strip = {};
        std::vector<std::uint32_t>().swap(m_ring_pixels);
        if (m_ring_timer) { KillTimer(RingAnimationTimer); m_ring_timer = false; }
    }

    // 如果窗口尺寸发生变化，则重新调整任务栏窗口位置
    if (last_window_width != m_window_width || last_window_height != m_window_height) {
        WidthChanged();
    }

    m_rect.right = m_rect.left + m_window_width;
    m_rect.bottom = m_rect.top + m_window_height;
    m_pDC->SelectObject(previous_font); // Do not retain a font across the next settings edit.

}

bool CTaskBarDlg::IsTaskbarCloseToIconEnable(bool taskbar_wnd_on_left)
{
    //在Windows11中，当任务栏窗口显示在右侧时，如果勾选“任务栏窗口靠近图标而不是靠近任务栏窗口”会导致和图标重叠
    //因为"MSTaskSwWClass"窗口的矩形区域不再是任务栏图标最小化按钮所在区域
    return theApp.m_win_version.IsWindows11OrLater() &&
        CWindowsSettingHelper::IsTaskbarCenterAlign() && taskbar_wnd_on_left;
}

BOOL CTaskBarDlg::OnInitDialog()
{
    CDialogEx::OnInitDialog();
    RefreshRingContrast();

    // TODO:  在此添加额外的初始化
    SetWindowText(TASKBAR_WINDOW_NAME);
    // 检测系统是否安装了 MicrosoftWindows.Client.WebExperience (aka Windows Web Experience Pack)
    theApp.m_taskbar_data.is_windows_web_experience_detected =
        WindowsWebExperienceDetector::IsDetected();
    // 根据任务栏窗口的设置禁用必要的渲染选项，仅透明且支持D2D渲染时才会使用D2D渲染
    DisableRenderFeatureIfNecessary(m_supported_render_enums);
    //设置隐藏任务栏图标
    ModifyStyleEx(0, WS_EX_TOOLWINDOW);

    m_pDC = GetDC();

    m_hTaskbar = FindTaskbarHandle(m_is_secondary_display); //查找任务栏的句柄
    ::GetWindowRect(m_hTaskbar, m_rcTaskbar);   //获得任务栏的矩形区域

    //设置窗口透明色
    ApplyWindowTransparentColor();

    InitTaskbarWnd();
    m_connot_insert_to_task_bar = !(::SetParent(this->m_hWnd, GetParentHwnd())); //把程序窗口设置成任务栏的子窗口

    //根据已经确定的任务栏最小化窗口区域得到屏幕并获得所在屏幕的DPI（Windows 8.1及其以上）
    if (theApp.m_win_version.IsWindows8Point1OrLater())
    {
        UINT dpi_x, dpi_y;
        if (theApp.DPIFromRect(GetRectForDpiCheck(), &dpi_x, &dpi_y))
            SetDPI(dpi_x);
        else
            SetDPI(theApp.GetDpi());
    }
    else
    {
        SetDPI(theApp.GetDpi());
    }

    //设置字体
    SetTextFont();
    m_pDC->SelectObject(&m_font);

    CheckTaskbarOnTopOrBottom();
    CalculateWindowSize();
    m_rect.SetRectEmpty();
    m_rect.bottom = m_window_height;
    m_rect.right = m_rect.left + m_window_width;
    m_error_code = GetLastError();
    AdjustWindowPos(true);

    SetBackgroundColor(theApp.m_taskbar_data.back_color);

    theApp.m_taskbar_data.show_tool_tip = false;

    SetTimer(TASKBAR_TIMER, 1000, NULL);
    m_media_host = std::make_unique<NativeMediaHost>(GetSafeHwnd());

    return TRUE;  // return TRUE unless you set the focus to a control
                  // 异常: OCX 属性页应返回 FALSE
}

void CTaskBarDlg::OnCancel()
{
    // TODO: 在此添加专用代码和/或调用基类
    //SaveConfig();

    //关闭所有以任务栏窗口为父窗口的窗口
    for (const auto& item : CBaseDialog::AllUniqueHandels())
    {
        HWND parent = ::GetParent(item.second);
        if (parent == GetSafeHwnd())
        {
            ::SendMessage(item.second, WM_COMMAND, IDCANCEL, 0);
        }
    }

    m_media_host.reset();
    DestroyWindow();
    ResetTaskbarPos();

    //CDialogEx::OnCancel();
}

void CTaskBarDlg::OnRButtonUp(UINT nFlags, CPoint point)
{
    if (m_media_host && !(GetKeyState(VK_CONTROL) & 0x8000))
    {
        m_media_host->Menu();
        return;
    }

    // TODO: 在此添加消息处理程序代码和/或调用默认值
    ITMPlugin* plugin{};
    bool is_plugin_item_clicked = (CheckClickedItem(point) && m_clicked_item.IsPlugin() && m_clicked_item.PluginItem() != nullptr);
    if (is_plugin_item_clicked)
    {
        plugin = theApp.m_plugins.GetPluginByItem(m_clicked_item.PluginItem());
        if (plugin != nullptr && plugin->GetAPIVersion() >= 3)
        {
            if (m_clicked_item.PluginItem()->OnMouseEvent(IPluginItem::MT_RCLICKED, point.x, point.y, (void*)GetSafeHwnd(), IPluginItem::MF_TASKBAR_WND) != 0)
                return;
        }
    }

    CPoint point1;  //定义一个用于确定光标位置的位置
    GetCursorPos(&point1);  //获取当前光标的位置，以便使得菜单可以跟随光标
    CMenu* pMenu = (is_plugin_item_clicked ? theApp.m_taskbar_menu_plugin.GetSubMenu(0) : theApp.m_taskbar_menu.GetSubMenu(0));
    if (pMenu != nullptr)
    {
        if (plugin != nullptr)
        {
            //将右键菜单中插件菜单的显示文本改为插件名
            const int PLUGIN_ITEM_INDEX = pMenu->GetMenuItemCount() - 1;    //插件项目为菜单中的最后一项
            pMenu->ModifyMenu(PLUGIN_ITEM_INDEX, MF_BYPOSITION, PLUGIN_ITEM_INDEX, plugin->GetInfo(ITMPlugin::TMI_NAME));
            //获取插件图标
            HICON plugin_icon{};
            if (plugin->GetAPIVersion() >= 5)
                plugin_icon = (HICON)plugin->GetPluginIcon();
            //设置插件图标
            if (plugin_icon != nullptr)
                CMenuIcon::AddIconToMenuItem(pMenu->GetSafeHmenu(), PLUGIN_ITEM_INDEX, TRUE, plugin_icon);
        }
        //更新插件子菜单
        theApp.UpdatePluginMenu(&theApp.m_taskbar_menu_plugin_sub_menu, plugin, 2);
        //弹出菜单
        pMenu->TrackPopupMenu(TPM_LEFTALIGN | TPM_RIGHTBUTTON, point1.x, point1.y, this);
    }
    CDialogEx::OnRButtonUp(nFlags, point1);
}

void CTaskBarDlg::OnInitMenu(CMenu* pMenu)
{
    CDialogEx::OnInitMenu(pMenu);

    // TODO: 在此处添加消息处理程序代码
    pMenu->CheckMenuItem(ID_SHOW_MAIN_WND, MF_BYCOMMAND | (!theApp.m_cfg_data.m_hide_main_window ? MF_CHECKED : MF_UNCHECKED));

    pMenu->EnableMenuItem(ID_SELECT_ALL_CONNECTION, MF_BYCOMMAND | (theApp.m_general_data.show_all_interface ? MF_GRAYED : MF_ENABLED));
    pMenu->EnableMenuItem(ID_CHECK_UPDATE, MF_BYCOMMAND | (theApp.IsCheckingForUpdate() ? MF_GRAYED : MF_ENABLED));

    //pMenu->SetDefaultItem(ID_NETWORK_INFO);
    //设置默认菜单项
    switch (theApp.m_taskbar_data.double_click_action)
    {
    case DoubleClickAction::CONNECTION_INFO:
        pMenu->SetDefaultItem(ID_NETWORK_INFO);
        break;
    case DoubleClickAction::HISTORY_TRAFFIC:
        pMenu->SetDefaultItem(ID_TRAFFIC_HISTORY);
        break;
    case DoubleClickAction::SHOW_MORE_INFO:
        pMenu->SetDefaultItem(ID_SHOW_CPU_MEMORY2);
        break;
    case DoubleClickAction::OPTIONS:
        pMenu->SetDefaultItem(ID_OPTIONS2);
        break;
    case DoubleClickAction::TASK_MANAGER:
        pMenu->SetDefaultItem(ID_OPEN_TASK_MANAGER);
        break;
    default:
        pMenu->SetDefaultItem(-1);
        break;
    }

    //设置插件命令的勾选状态
    ITMPlugin* plugin = theApp.m_plugins.GetPluginByItem(m_clicked_item.PluginItem());
    if (plugin != nullptr && plugin->GetAPIVersion() >= 5)
    {
        for (int i = ID_PLUGIN_COMMAND_START; i <= ID_PLUGIN_COMMAND_MAX; i++)
        {
            bool checked = (plugin->IsCommandChecked(i - ID_PLUGIN_COMMAND_START) != 0);
            pMenu->CheckMenuItem(i, MF_BYCOMMAND | (checked ? MF_CHECKED : MF_UNCHECKED));
        }
    }

    ::SendMessage(theApp.m_pMainWnd->GetSafeHwnd(), WM_TASKBAR_MENU_POPED_UP, 0, 0); //通知主窗口菜单已弹出
}

LRESULT CTaskBarDlg::WindowProc(UINT message, WPARAM wParam, LPARAM lParam)
{
    if (message == WM_MEDIA_HOST_WAKE)
    {
        // A wake consumed without a tick leaves the process-wide queue's uiWakePosted stuck and
        // every later request unprocessed; always drain it, even without a bound window host.
        if (m_media_host) m_media_host->Tick();
        else NativeMediaHost::TickShared();
        return 0;
    }
    if (message == WM_SIZE)
    {
        if (m_media_host) m_media_host->GeometryChanged();
        return CDialogEx::WindowProc(message, wParam, lParam);
    }
    if (message == WM_DPICHANGED || message == WM_DISPLAYCHANGE)
    {
        if (m_media_host) m_media_host->GeometryChanged();
    }
    if (message == WM_THEMECHANGED ||
        (message == WM_SETTINGCHANGE && (wParam == SPI_SETCLIENTAREAANIMATION ||
            wParam == SPI_SETHIGHCONTRAST)))
    {
        RefreshRingContrast();
        if (m_media_host) m_media_host->AppearanceChanged();
    }
    // Both queued pointer input and synchronous capture/cancel notifications use this path.
    if (m_media_host && m_media_host->MouseInput(message, wParam, lParam)) return 0;
    return CDialogEx::WindowProc(message, wParam, lParam);
}

BOOL CTaskBarDlg::PreTranslateMessage(MSG* pMsg)
{
    // TODO: 在此添加专用代码和/或调用基类
    //屏蔽按回车键和ESC键退出
    if (pMsg->message == WM_KEYDOWN && pMsg->wParam == VK_ESCAPE) {
        if (m_media_host) m_media_host->MouseInput(WM_CANCELMODE, 0, 0);
        return TRUE;
    }
    if (pMsg->message == WM_KEYDOWN && pMsg->wParam == VK_RETURN) return TRUE;

    if (pMsg->message == WM_KEYDOWN)
    {
        bool ctrl = (GetKeyState(VK_CONTROL) & 0x80);
        bool shift = (GetKeyState(VK_SHIFT) & 0x8000);
        bool alt = (GetKeyState(VK_MENU) & 0x8000);
        ITMPlugin* plugin = theApp.m_plugins.GetPluginByItem(m_clicked_item.PluginItem());
        if (plugin != nullptr && plugin->GetAPIVersion() >= 4)
        {
            if (m_clicked_item.PluginItem()->OnKeboardEvent(pMsg->wParam, ctrl, shift, alt, (void*)GetSafeHwnd(), IPluginItem::KF_TASKBAR_WND) != 0)
                return TRUE;
        }
    }

    return CDialogEx::PreTranslateMessage(pMsg);
}

void CTaskBarDlg::OnMouseMove(UINT nFlags, CPoint point)
{
    if (!m_mouse_inside)
    {
        m_mouse_inside=true;
        TRACKMOUSEEVENT tracking{sizeof(tracking), TME_LEAVE, GetSafeHwnd(), 0};
        TrackMouseEvent(&tracking);
        Invalidate(FALSE);
    }
    CDialogEx::OnMouseMove(nFlags, point);
}

void CTaskBarDlg::OnLButtonDblClk(UINT nFlags, CPoint point)
{

}

void CTaskBarDlg::OnTimer(UINT_PTR nIDEvent)
{
    if (nIDEvent == RingAnimationTimer)
    {
        if (m_media_presented || !m_ring_motion || !theApp.m_taskbar_data.status_ring || !IsWindowVisible())
        {
            KillTimer(RingAnimationTimer);
            m_ring_timer = false;
        }
        else Invalidate(FALSE);
        return;
    }
    if (nIDEvent == MEDIA_ANIMATION_TIMER && m_media_host) m_media_host->Tick();

    // TODO: 在此添加消息处理程序代码和/或调用默认值
    if (nIDEvent == TASKBAR_TIMER)
    {
        if (m_media_host) m_media_host->RetryMissedWake();
        //每秒钟重新计算窗口的宽度
        CalculateWindowSize();
    }

    CDialogEx::OnTimer(nIDEvent);
}

BOOL CTaskBarDlg::OnCommand(WPARAM wParam, LPARAM lParam)
{
    // TODO: 在此添加专用代码和/或调用基类
    UINT uMsg = LOWORD(wParam);
    if (uMsg == ID_SELECT_ALL_CONNECTION || uMsg == ID_SELETE_CONNECTION
        || (uMsg > ID_SELECT_ALL_CONNECTION && uMsg <= ID_SELETE_CONNECTION_MAX))
    {
        ::SendMessage(theApp.m_pMainWnd->GetSafeHwnd(), WM_COMMAND, wParam, lParam);    //如果点击了“选择网络连接”子菜单项，将消息转发到主窗口
        return TRUE;
    }

    //选择了“显示项目”中的插件项目
    if (uMsg >= ID_SHOW_PLUGIN_ITEM_START && uMsg <= ID_SHOW_PLUGIN_ITEM_MAX)
    {
        IPluginItem* item = theApp.m_plugins.GetItemByIndex(uMsg - ID_SHOW_PLUGIN_ITEM_START);
        if (item != nullptr)
        {
            bool displayed = theApp.m_taskbar_data.plugin_display_item.Contains(item->GetItemId());
            theApp.m_taskbar_data.plugin_display_item.SetStrContained(item->GetItemId(), !displayed);
            ::PostMessage(theApp.m_pMainWnd->GetSafeHwnd(), WM_REOPEN_TASKBAR_WND, 0, 0);
        }
    }
    //选择了插件命令
    if (uMsg >= ID_PLUGIN_COMMAND_START && uMsg <= ID_PLUGIN_COMMAND_MAX)
    {
        int index = uMsg - ID_PLUGIN_COMMAND_START;
        if (m_clicked_item.IsPlugin() && m_clicked_item.PluginItem() != nullptr)
        {
            ITMPlugin* plugin = theApp.m_plugins.GetPluginByItem(m_clicked_item.PluginItem());
            if (plugin != nullptr && plugin->GetAPIVersion() >= 5)
            {
                plugin->OnPluginCommand(index, (void*)GetSafeHwnd(), nullptr);
            }
        }
    }

    return CDialogEx::OnCommand(wParam, lParam);
}

void CTaskBarDlg::OnPaint()
{

    CPaintDC dc(this); // device context for painting
                       // TODO: 在此处添加消息处理程序代码
                       // 不为绘图消息调用 CDialogEx::OnPaint()

    try
    {
        ShowInfo(&dc);
    }
    catch (CD3D10Exception1& ex)
    {
        DrawCommonHelper::DefaultD2DDrawCommonExceptionHandler{ex}(
            [p_window_support_wrapper = &this->m_taskbar_draw_common_window_support](CHResultException& ex)
            {
                return DrawCommonHelper::HandleIfNeedRecreate(
                    ex,
                    [p_window_support_wrapper]()
                    { p_window_support_wrapper->Get().RequestD3D10Device1Recreate(); });
            });
    }
    catch (CD2D1Exception& ex)
    {
        DrawCommonHelper::DefaultD2DDrawCommonExceptionHandler{ex}(
            [p_device_context_support_wrapper = &this->m_d2d1_device_context_support](CHResultException& ex)
            {
                return DrawCommonHelper::HandleIfD2D1DeviceNeedRecreate(
                    ex,
                    [&]()
                    { p_device_context_support_wrapper->Get().RequestD2D1DeviceRecreate(ex.GetHResult()); });
            });
    }
    catch (CDCompositionException& ex)
    {
        DrawCommonHelper::DefaultD2DDrawCommonExceptionHandler{ex}(
            [p_device_context_support_wrapper = &this->m_d2d1_device_context_support](CHResultException& ex)
            {
                p_device_context_support_wrapper->Get().RequestDCompositionDeviceRecreate(ex.GetHResult());
                return true;
            });
    }
    catch (CHResultException& ex)
    {
        DrawCommonHelper::DefaultD2DDrawCommonExceptionHandler{ex}();
    }
    catch (std::runtime_error& ex)
    {
        auto* log = ex.what();
        CCommon::WriteLog(log, theApp.m_log_path.c_str());
        // 目前只有它会主动抛异常，所有异常全部算它头上
        DrawCommonHelper::DefaultD2DDrawCommonExceptionHandler::IncreaseErrorCountManually();
        DrawCommonHelper::DefaultD2DDrawCommonExceptionHandler::HandleErrorCountIncrement();
    }

}

void CTaskBarDlg::AddHisToList(CommonDisplayItem item_type, int current_usage_percent)
{
    int& data_count{ m_history_data_count[item_type] };
    std::list<int>& list = m_map_history_data[item_type];
    //将数累加到加链表的头部，直到添加的数据数量达到TASKBAR_GRAPH_STEP的倍数时计算平均数
    if (data_count % TASKBAR_GRAPH_STEP == 0)
    {
        //计算前面累加的TASKBAR_GRAPH_STEP个数据的平均数
        if (!list.empty())
            list.front() /= TASKBAR_GRAPH_STEP;
        //将新的数据添加到末尾
        list.push_front(current_usage_percent);
    }
    else
    {
        //数累加到加链表的头部
        list.front() += current_usage_percent;
    }
    size_t graph_max_length = m_item_rects[item_type].Width();
    //判断是否超过最大长度，如果超过，将链表尾部数据移除
    if (list.size() > graph_max_length)
    {
        list.pop_back();
    }
    data_count++;
}

int CTaskBarDlg::CalculateNetspeedPercent(unsigned __int64 net_speed)
{
    int percet = 0;
    unsigned __int64 max_value{ theApp.m_taskbar_data.GetNetspeedFigureMaxValueInBytes() };

    if (net_speed >= max_value)
        percet = 100;
    else if (max_value > 0)
        percet = net_speed * 100 / max_value;
    return percet;
}

bool CTaskBarDlg::CheckClickedItem(CPoint point)
{
    for (const auto& item : m_item_rects)
    {
        if (item.second.PtInRect(point))
        {
            m_clicked_item = item.first;
            return true;
        }
    }
    m_clicked_item = TDI_UP;
    return false;
}

void CTaskBarDlg::TryDrawGraph(IDrawCommon& drawer, const CRect& value_rect, CommonDisplayItem item_type)
{
    std::list<int>& list = m_map_history_data[item_type];
    COLORREF graph_color = theApp.m_taskbar_data.GetUsageGraphColor();
    if (theApp.m_taskbar_data.show_graph_dashed_box)
        drawer.DrawRectOutLine(value_rect, graph_color, 1, true);
    int i{ -1 };
    for (int value : list)
    {
        i++;
        if (i == 0)     //不绘制链表头部的数据，因为在累加中，还未取平均数
            continue;
        if (i >= value_rect.Width())
            break;
        //限制范围
        if (value > 100)
            value = 100;
        if (value < 0)
            value = 0;
        //从右往左画线
        CPoint start_point = CPoint(value_rect.right - i, value_rect.bottom);
        int height = value * value_rect.Height() / 100;
        drawer.DrawLine(start_point, height, graph_color);
    }
}

void CTaskBarDlg::OnClose()
{
    // TODO: 在此添加消息处理程序代码和/或调用默认值
    ::SendMessage(theApp.m_pMainWnd->GetSafeHwnd(), WM_TASKBAR_WND_CLOSED, 0, 0);

    CDialogEx::OnClose();
}

void CTaskBarDlg::OnLButtonUp(UINT nFlags, CPoint point)
{
    // The native gesture owner handles release in WindowProc.
}

afx_msg LRESULT CTaskBarDlg::OnTabletQuerysystemgesturestatus(WPARAM wParam, LPARAM lParam)
{
    return 0;
}


BOOL CTaskBarDlg::OnMouseWheel(UINT nFlags, short zDelta, CPoint pt)
{
    if (m_media_host) m_media_host->Wheel(zDelta);
    return TRUE;
}

void CTaskBarDlg::OnMouseLeave()
{
    m_mouse_inside=false;
    Invalidate(FALSE);
    CDialogEx::OnMouseLeave();
}
