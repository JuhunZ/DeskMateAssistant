using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskMateAssistant.Services;

public sealed record DisplayOption(string DeviceName, string DisplayName);

public sealed class ScreenCaptureService
{
    private const int SrcCopy = 0x00CC0020;
    private const int VirtualScreenX = 76;
    private const int VirtualScreenY = 77;
    private const int VirtualScreenWidth = 78;
    private const int VirtualScreenHeight = 79;
    private const uint MonitorPrimary = 0x1;
    private HashSet<string> _excludedProcessNames = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedDisplayDevice = string.Empty;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref Rect monitorRect, IntPtr data);

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int operation);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

    public ScreenCaptureService(IEnumerable<string> excludedProcessNames, string selectedDisplayDevice = "")
    {
        UpdateExcludedProcessNames(excludedProcessNames);
        UpdateSelectedDisplayDevice(selectedDisplayDevice);
    }

    public static IReadOnlyList<DisplayOption> GetDisplayOptions()
    {
        var options = new List<DisplayOption> { new(string.Empty, "全部显示器") };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref Rect __, IntPtr ___) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>(), DeviceName = string.Empty };
            if (GetMonitorInfo(monitor, ref info))
            {
                var width = info.Monitor.Right - info.Monitor.Left;
                var height = info.Monitor.Bottom - info.Monitor.Top;
                var primary = (info.Flags & MonitorPrimary) != 0 ? "（主显示器）" : string.Empty;
                options.Add(new DisplayOption(info.DeviceName, $"{info.DeviceName} · {width}×{height}{primary}"));
            }
            return true;
        }, IntPtr.Zero);
        return options;
    }

    public void UpdateExcludedProcessNames(IEnumerable<string> processNames)
    {
        var names = processNames
            .Select(name => Path.GetFileNameWithoutExtension(name.Trim()))
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var currentProcess = Process.GetCurrentProcess();
        names.Add(currentProcess.ProcessName);
        Volatile.Write(ref _excludedProcessNames, names);
    }

    public void UpdateSelectedDisplayDevice(string deviceName) => Volatile.Write(ref _selectedDisplayDevice, deviceName.Trim());

    public bool IsForegroundExcluded()
    {
        var excludedProcessNames = Volatile.Read(ref _excludedProcessNames);
        if (excludedProcessNames.Count == 0) return false;
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var processId) == 0) return true;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return excludedProcessNames.Contains(process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception)
        {
            return true;
        }
    }

    public byte[]? CaptureVirtualDesktopPng(int maxDimension = 1920)
    {
        if (IsForegroundExcluded()) return null;
        var bounds = GetCaptureBounds();
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        if (width <= 0 || height <= 0) throw new InvalidOperationException("当前没有可捕获的显示器画面。");

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new InvalidOperationException("无法访问桌面画面。");
        var memoryDc = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero) throw new InvalidOperationException("无法分配桌面图像缓冲区。");
            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (bitmap == IntPtr.Zero) throw new InvalidOperationException("无法分配桌面图像缓冲区。");
            previous = SelectObject(memoryDc, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new InvalidOperationException("无法初始化桌面图像缓冲区。");
            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, bounds.Left, bounds.Top, SrcCopy))
                throw new InvalidOperationException("无法读取当前桌面画面。");

            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            BitmapSource encodedSource = source;
            if (maxDimension > 0 && Math.Max(source.PixelWidth, source.PixelHeight) > maxDimension)
            {
                var scale = maxDimension / (double)Math.Max(source.PixelWidth, source.PixelHeight);
                var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                scaled.Freeze();
                encodedSource = scaled;
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(encodedSource));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memoryDc, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private Rect GetCaptureBounds()
    {
        var selectedDevice = Volatile.Read(ref _selectedDisplayDevice);
        if (selectedDevice.Length == 0)
        {
            var x = GetSystemMetrics(VirtualScreenX);
            var y = GetSystemMetrics(VirtualScreenY);
            return new Rect { Left = x, Top = y, Right = x + GetSystemMetrics(VirtualScreenWidth), Bottom = y + GetSystemMetrics(VirtualScreenHeight) };
        }

        Rect selectedBounds = default;
        var found = false;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref Rect __, IntPtr ___) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>(), DeviceName = string.Empty };
            if (GetMonitorInfo(monitor, ref info) && string.Equals(info.DeviceName, selectedDevice, StringComparison.OrdinalIgnoreCase))
            {
                selectedBounds = info.Monitor;
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        if (!found) throw new InvalidOperationException("所选显示器当前不可用。请在服务设置中选择可用显示器。");
        return selectedBounds;
    }
}
