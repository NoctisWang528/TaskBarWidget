using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace TaskBarWidgets.Media.DisplayControl;

// Brief per-monitor number overlay used by the "identify monitors" action.
internal static class DisplayIdentifyOverlay
{
    private static readonly List<Window> ActiveWindows = [];
    private static readonly List<DispatcherTimer> Timers = [];

    public static void Show(IReadOnlyList<(string GdiDeviceName, int Number)> monitors)
    {
        CloseAll();
        var screens = Forms.Screen.AllScreens;
        foreach (var monitor in monitors)
        {
            var screen = screens.FirstOrDefault(item =>
                string.Equals(item.DeviceName, monitor.GdiDeviceName, StringComparison.OrdinalIgnoreCase));
            if (screen is null) continue;
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 0,
                Top = 0,
                Width = 160,
                Height = 160,
                Content = new Viewbox
                {
                    Child = new Border
                    {
                        Width = 160,
                        Height = 160,
                        CornerRadius = new CornerRadius(80),
                        Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE8, 0x10, 0x10, 0x10)),
                        BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2)),
                        BorderThickness = new Thickness(4),
                        Child = new TextBlock
                        {
                            Text = monitor.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            FontSize = 96,
                            FontWeight = FontWeights.Bold,
                            Foreground = System.Windows.Media.Brushes.White,
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                            VerticalAlignment = System.Windows.VerticalAlignment.Center,
                        },
                    },
                },
            };
            window.Show();
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
            {
                var style = GetWindowLongPtr(handle, -20);
                SetWindowLongPtr(handle, -20, (IntPtr)((long)style | 0x20 | 0x80000 | 0x08000000 | 0x80));
                var size = Math.Clamp(Math.Min(screen.Bounds.Width, screen.Bounds.Height) / 7, 120, 220);
                SetWindowPos(handle, new IntPtr(-1),
                    screen.Bounds.Left + (screen.Bounds.Width - size) / 2,
                    screen.Bounds.Top + (screen.Bounds.Height - size) / 2,
                    size, size, 0x0010 | 0x0040);
            }
            ActiveWindows.Add(window);
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            CloseAll();
        };
        timer.Start();
        Timers.Add(timer);
    }

    public static void CloseAll()
    {
        foreach (var timer in Timers) timer.Stop();
        Timers.Clear();
        foreach (var window in ActiveWindows)
        {
            try { window.Close(); } catch { }
        }
        ActiveWindows.Clear();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);
}
