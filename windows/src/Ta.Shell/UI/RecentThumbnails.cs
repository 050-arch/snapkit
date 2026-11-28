using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Ta.Shell.Platform;

namespace Ta.Shell.UI;

/// <summary>
/// snapkit：托盘“最近”区的缩略图，以及打开文件、在文件夹中显示。
///
/// 缩略图向 Windows 资源管理器要（IShellItemImageFactory），图片和 MP4 都有，和资源管理器里看到的一样；
/// 按路径 + 修改时间缓存，面板每次重绘不用重新取。取不到时返回 null，由调用方画占位。
/// </summary>
public static class RecentThumbnails
{
    private static readonly Dictionary<(string Path, DateTime Time), Bitmap?> Cache = new();

    public static Bitmap? Get(RecentCapture item, Size size)
    {
        var key = (item.Path, item.Time);
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        // 只留当前面板会用到的几张，别越积越多。
        if (Cache.Count > 32)
        {
            foreach (var bitmap in Cache.Values)
            {
                bitmap?.Dispose();
            }

            Cache.Clear();
        }

        var thumbnail = FromShell(item.Path, size);
        Cache[key] = thumbnail;
        return thumbnail;
    }

    private static Bitmap? FromShell(string path, Size size)
    {
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            try
            {
                // 要大一点再缩，缩小后更清楚。
                var request = new NativeSize { cx = size.Width * 2, cy = size.Height * 2 };
                if (factory.GetImage(request, SIIGBF_BIGGERSIZEOK, out var hBitmap) != 0 || hBitmap == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    using var source = Image.FromHbitmap(hBitmap);
                    return new Bitmap(source);
                }
                finally
                {
                    DeleteObject(hBitmap);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (Exception error) when (error is COMException or ArgumentException or ExternalException or FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>用默认程序打开（图片查看器、视频播放器）。</summary>
    public static void Open(string path) => Launch(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>打开所在文件夹并选中这个文件。</summary>
    public static void Reveal(string path) =>
        Launch(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });

    /// <summary>打开文件夹，不存在就先建好（第一次用时还没有）。</summary>
    public static void OpenFolder(string directory)
    {
        Directory.CreateDirectory(directory);
        Launch(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = false });
    }

    private static void Launch(ProcessStartInfo start)
    {
        try
        {
            Process.Start(start)?.Dispose();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Ta.Shell.Program.Log($"打开失败: {start.FileName} {start.Arguments}: {error.Message}");
        }
    }

    private const int SIIGBF_BIGGERSIZEOK = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
