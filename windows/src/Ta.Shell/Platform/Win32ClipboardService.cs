using System.Runtime.InteropServices;
using Ta.Shell.Orchestration;

namespace Ta.Shell.Platform;

/// <summary>
/// Win32 剪贴板服务。
///
/// 对应 Mac 版 <c>ClipboardService</c>（<c>NSPasteboard</c>）。
///
/// # 竞态保护的分工
///
/// 本类<b>只负责「怎么写」</b>；「该不该写」由
/// <see cref="ClipboardCommitPolicy"/> 判定，判定发生在调用本类<b>之前</b>。
/// 因此不存在「写了又撤回」的中间态 —— 用户要么拿到新内容，要么保留自己的，
/// 不会出现「复制成功了但内容被换掉了」这种最难排查的情况。
///
/// # 两个必须注意的 Win32 细节
///
///   1. <b>必须是 STA 线程</b>。OLE 剪贴板要求 STA，MTA 线程上
///      <c>OpenClipboard</c> 会静默失败。
///   2. <b>句柄所有权移交</b>。<c>SetClipboardData</c> 成功后系统接管 HGLOBAL，
///      调用方不能再释放它 —— 也不能再写它。因此失败路径必须释放，
///      成功路径必须<b>不</b>释放。
/// </summary>
public sealed class Win32ClipboardService : IClipboardService, IDisposable
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    private const uint CF_HDROP = 15;
    private const uint CF_PNG = 17;   // "PNG" 注册格式，可用 RegisterClipboardFormat("PNG")
    private const int MaxOpenAttempts = 10;
    private uint _pngFormat;
    private bool _disposed;

    /// <summary>当前剪贴板序号。对应 NSPasteboard.changeCount。</summary>
    public int ChangeCount => (int)GetClipboardSequenceNumber();

    public void Write(ClipboardPayload payload)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(Win32ClipboardService));
        }

        switch (payload.Kind)
        {
            case ClipboardContentKind.Text:
                WriteText(payload.Text ?? string.Empty);
                break;

            case ClipboardContentKind.Image:
                if (payload.ImagePng is not { Length: > 0 } png)
                {
                    throw new InvalidOperationException("图片剪贴板内容缺少 PNG 字节。");
                }

                WritePng(png);
                break;

            case ClipboardContentKind.File:
                WriteFileDrop(payload.Text ?? throw new InvalidOperationException("文件剪贴板内容缺少路径。"));
                break;
        }
    }

    /// <summary>
    /// CF_HDROP：DROPFILES 头（20 字节，fWide = 1）+ UTF-16 路径 + 双 NUL 结尾。
    /// 资源管理器的「复制文件」就是这个格式，微信、文件夹都能直接粘贴。
    /// </summary>
    private static void WriteFileDrop(string path)
    {
        const int headerSize = 20;
        var chars = (path + "\0\0").ToCharArray();
        var size = headerSize + chars.Length * sizeof(char);

        var handle = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)size);
        if (handle == IntPtr.Zero)
        {
            throw new OutOfMemoryException("分配剪贴板文件内存失败。");
        }

        try
        {
            var target = GlobalLock(handle);
            if (target == IntPtr.Zero)
            {
                throw new InvalidOperationException("GlobalLock 失败，无法写入剪贴板。");
            }

            try
            {
                Marshal.WriteInt32(target, 0, headerSize); // pFiles：路径列表的偏移
                Marshal.WriteInt32(target, 16, 1);         // fWide：路径是 UTF-16
                Marshal.Copy(chars, 0, target + headerSize, chars.Length);
            }
            finally
            {
                GlobalUnlock(handle);
            }

            CommitToClipboard(CF_HDROP, handle);
        }
        catch
        {
            GlobalFree(handle);
            throw;
        }
    }

    /// <summary>任意换行（LF / CRLF / CR）统一成 CRLF。</summary>
    public static string ToCrLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", "\r\n", StringComparison.Ordinal);

    private static void WriteText(string text)
    {
        // snapkit O1：Windows 剪贴板文本约定用 CRLF 换行。只写 LF 时，记事本以外的不少程序
        // （旧版输入框、部分聊天软件）会把多行粘成一行。
        var bytes = (ToCrLf(text) + "\0").AsSpan();

        // GMEM_MOVEABLE：剪贴板必须用可移动内存块。
        var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(bytes.Length * sizeof(char)));
        if (handle == IntPtr.Zero)
        {
            throw new OutOfMemoryException("分配剪贴板文本内存失败。");
        }

        try
        {
            var target = GlobalLock(handle);
            if (target == IntPtr.Zero)
            {
                throw new InvalidOperationException("GlobalLock 失败，无法写入剪贴板。");
            }

            try
            {
                Marshal.Copy(bytes.ToArray(), 0, target, bytes.Length);
            }
            finally
            {
                GlobalUnlock(handle);
            }

            CommitToClipboard(CF_UNICODETEXT, handle);
        }
        catch
        {
            GlobalFree(handle);
            throw;
        }
    }

    /// <summary>
    /// snapkit：同时写 CF_DIB 和 "PNG" 两种格式。上游只写 "PNG"，微信、飞书、QQ、
    /// Word、画图等读的是 CF_DIB（系统再据此合成 CF_BITMAP / CF_DIBV5），只有 PNG 时
    /// 它们粘贴不出任何东西。CF_DIB 放在前面，按“越通用越靠前”的约定。
    /// </summary>
    private void WritePng(byte[] png)
    {
        var format = _pngFormat != 0 ? _pngFormat : (_pngFormat = RegisterClipboardFormatW("PNG"));

        var dib = AllocCopy(BuildDib(png));
        IntPtr pngHandle;
        try
        {
            pngHandle = AllocCopy(png);
        }
        catch
        {
            GlobalFree(dib);
            throw;
        }

        CommitToClipboard((CF_DIB, dib), (format, pngHandle));
    }

    /// <summary>
    /// PNG → CF_DIB：BITMAPINFOHEADER（40 字节，24 位，BI_RGB）+ 自下而上的 BGR 行，
    /// 每行补齐到 4 字节。24 位是所有程序都认的写法；截图本身不透明，不需要 alpha。
    /// </summary>
    public static byte[] BuildDib(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        using var source = new System.Drawing.Bitmap(stream);
        var width = source.Width;
        var height = source.Height;
        var stride = (width * 3 + 3) & ~3;
        const int headerSize = 40;
        var dib = new byte[headerSize + stride * height];

        BitConverter.TryWriteBytes(dib.AsSpan(0), headerSize);  // biSize
        BitConverter.TryWriteBytes(dib.AsSpan(4), width);       // biWidth
        BitConverter.TryWriteBytes(dib.AsSpan(8), height);      // biHeight > 0：自下而上
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);   // biPlanes
        BitConverter.TryWriteBytes(dib.AsSpan(14), (short)24);  // biBitCount
        BitConverter.TryWriteBytes(dib.AsSpan(20), stride * height); // biSizeImage；biCompression = BI_RGB = 0

        var data = source.LockBits(
            new System.Drawing.Rectangle(0, 0, width, height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[Math.Abs(data.Stride)];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                Buffer.BlockCopy(row, 0, dib, headerSize + (height - 1 - y) * stride, width * 3);
            }
        }
        finally
        {
            source.UnlockBits(data);
        }

        return dib;
    }

    /// <summary>把字节复制进一块可移动的全局内存，供 SetClipboardData 接管。</summary>
    private static IntPtr AllocCopy(byte[] bytes)
    {
        var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
        if (handle == IntPtr.Zero)
        {
            throw new OutOfMemoryException("分配剪贴板图片内存失败。");
        }

        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            throw new InvalidOperationException("GlobalLock 失败，无法写入剪贴板。");
        }

        try
        {
            Marshal.Copy(bytes, 0, target, bytes.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        return handle;
    }

    /// <summary>
    /// 打开剪贴板 → 清空 → 设置 → 关闭。
    ///
    /// <b>重试</b>是必要的：别的应用短时间占着剪贴板时 OpenClipboard 会失败，
    /// 这正是 Mac 版结果条里「剪贴板被其他应用占用」那条文案对应的真实场景。
    /// </summary>
    /// 单一格式：失败时句柄仍归调用方，由调用方释放。
    private static void CommitToClipboard(uint format, IntPtr handle) =>
        CommitOnce(new[] { (format, handle) }, new bool[1], MaxOpenAttempts);

    /// <summary>
    /// 一次打开剪贴板写入多种格式。系统接管成功设置的句柄；没设置上的由本方法释放，
    /// 所以调用方在调用后不再管任何句柄。
    /// </summary>
    private static void CommitToClipboard(params (uint Format, IntPtr Handle)[] items)
    {
        var owned = new bool[items.Length];

        try
        {
            CommitOnce(items, owned, MaxOpenAttempts);
        }
        finally
        {
            for (var i = 0; i < items.Length; i++)
            {
                if (!owned[i])
                {
                    GlobalFree(items[i].Handle);
                }
            }
        }
    }

    private static void CommitOnce((uint Format, IntPtr Handle)[] items, bool[] owned, int maxAttempts)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    if (!EmptyClipboard())
                    {
                        throw new InvalidOperationException(
                            $"EmptyClipboard 失败，Win32 错误 {Marshal.GetLastWin32Error()}。");
                    }

                    for (var i = 0; i < items.Length; i++)
                    {
                        if (SetClipboardData(items[i].Format, items[i].Handle) == IntPtr.Zero)
                        {
                            // 失败：系统没有接管句柄，由外层释放。
                            throw new InvalidOperationException(
                                $"SetClipboardData 失败，Win32 错误 {Marshal.GetLastWin32Error()}。");
                        }

                        // 成功：系统已接管 handle，**绝不能**释放。
                        owned[i] = true;
                    }

                    return;
                }
                finally
                {
                    CloseClipboard();
                }
            }

            if (attempt == maxAttempts - 1)
            {
                throw new InvalidOperationException("剪贴板被其他应用占用，写入失败。");
            }

            Thread.Sleep(15);
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);
}
