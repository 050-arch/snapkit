using System.Diagnostics;
using System.Drawing;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Ta.Shell.Platform;
using Forms = System.Windows.Forms;

namespace Ta.Shell.UI.Home;

/// <summary>
/// snapkit 主界面：一个装着网页的窗口（WebView2，Windows 11 自带）。
/// 网页在 ui 文件夹里，只和本机通信，不联网。窗口跑在自己的线程上，关掉只是藏起来，再开是瞬间的。
/// </summary>
public sealed class HomeWindow
{
    private const string PageHost = "app.snapkit";

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<HomeWindow, HomeBackend> _createBackend;
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private HomeBackend _backend = null!;
    private Forms.Form? _form;
    private WebView2? _web;
    private Forms.Timer? _changed;
    private string _page = "home";
    private bool _starting;
    private bool _indexing;

    public HomeWindow(Func<HomeWindow, HomeBackend> createBackend) => _createBackend = createBackend;

    /// <summary>打开（或切到前面）。page：home / settings。任何线程都能调。</summary>
    public void Show(string page = "home")
    {
        lock (_gate)
        {
            _page = page;
            if (_form is { IsHandleCreated: true } form)
            {
                form.BeginInvoke(BringUp);
                return;
            }

            if (_starting)
            {
                return;
            }

            _starting = true;
        }

        var thread = new Thread(Run) { IsBackground = true, Name = "snapkit.Home" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>截图前先让开，免得挡住要截的东西。</summary>
    public void Minimize() => OnUi(form => form.WindowState = Forms.FormWindowState.Minimized);

    public string? PickFolder()
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "截图和录屏存到哪个文件夹？",
            UseDescriptionForTitle = true,
            SelectedPath = CaptureFolders.Root ?? string.Empty,
        };
        return dialog.ShowDialog(_form) == Forms.DialogResult.OK ? dialog.SelectedPath : null;
    }

    private void Run()
    {
        try
        {
            _backend = _createBackend(this);
            var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            _form = new Forms.Form
            {
                Text = "snapkit",
                ClientSize = new Size(Math.Min(1320, area.Width - 80), Math.Min(860, area.Height - 80)),
                MinimumSize = new Size(760, 560),
                StartPosition = Forms.FormStartPosition.CenterScreen,
                BackColor = Color.FromArgb(0xE9, 0xEC, 0xEF),
                Icon = Environment.ProcessPath is { } exe ? Icon.ExtractAssociatedIcon(exe) : null,
            };
            _form.FormClosing += (_, e) =>
            {
                if (e.CloseReason == Forms.CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    _form.Hide();
                    Post(new { @event = "hidden" });
                }
            };
            _changed = new Forms.Timer { Interval = 300 };
            _changed.Tick += (_, _) =>
            {
                _changed.Stop();
                Post(new { @event = "changed" });
                _ = IndexAsync();
            };
            _web = new WebView2 { Dock = Forms.DockStyle.Fill, DefaultBackgroundColor = _form.BackColor };
            _form.Controls.Add(_web);
            _form.Load += async (_, _) => await StartWebAsync();
            _form.Shown += (_, _) => _form.Activate();
            Forms.Application.Run(_form);
        }
        catch (Exception error)
        {
            Program.Log($"主界面启动失败: {error}");
        }
        finally
        {
            lock (_gate)
            {
                _form = null;
                _starting = false;
            }
        }
    }

    private async Task StartWebAsync()
    {
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "snapkit", "webview");
            await _web!.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, data));
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false; // F5、Ctrl+P 这些；复制粘贴不受影响
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.SetVirtualHostNameToFolderMapping(
                PageHost, Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.DenyCors);
            MapFolders();

            // 只显示自己的网页，别处一概不去。
            core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith($"https://{PageHost}/", StringComparison.Ordinal);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.WebMessageReceived += async (_, e) => await OnMessageAsync(e.WebMessageAsJson);
            core.Navigate($"https://{PageHost}/index.html#{_page}");
            _ = IndexAsync();
        }
        catch (Exception error)
        {
            Program.Log($"主界面加载失败: {error}");
            _form!.Controls.Clear();
            _form.Controls.Add(new Forms.Label
            {
                Dock = Forms.DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Microsoft YaHei", 12),
                Text = "主界面需要 Windows 的 WebView2 组件，这台电脑上没有。\n\n"
                       + "到微软官网搜“WebView2 运行时”装一个就行，截图功能不受影响，照常按 Alt+A。",
            });
        }
    }

    /// <summary>让网页能显示截图和录屏，并盯着这些文件夹，有新的就刷新。</summary>
    private void MapFolders()
    {
        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }

        _watchers.Clear();
        foreach (var (host, folder) in new[]
                 {
                     (HomeBackend.ScreenshotHost, CaptureFolders.Screenshots),
                     (HomeBackend.RecordingHost, CaptureFolders.Recordings),
                 })
        {
            Directory.CreateDirectory(folder);
            _web!.CoreWebView2.SetVirtualHostNameToFolderMapping(host, folder, CoreWebView2HostResourceAccessKind.Allow);

            var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            watcher.Created += OnFilesChanged;
            watcher.Deleted += OnFilesChanged;
            watcher.Renamed += OnFilesChanged;
            watcher.Changed += OnFilesChanged;
            _watchers.Add(watcher);
        }
    }

    private void OnFilesChanged(object sender, FileSystemEventArgs e) => OnUi(_ =>
    {
        _changed!.Stop();
        _changed.Start();
    });

    private async Task OnMessageAsync(string json)
    {
        // 先从 WebView2 的回调里出来：在回调里弹“选文件夹”会把网页卡住。
        await Task.Yield();
        using var message = JsonDocument.Parse(json);
        var id = message.RootElement.GetProperty("id").GetInt32();
        var type = message.RootElement.GetProperty("type").GetString()!;
        try
        {
            var result = await _backend.HandleAsync(type, message.RootElement.GetProperty("data"));
            if (type == "setFolder")
            {
                MapFolders();
            }

            Post(new { id, result });
        }
        catch (Exception error)
        {
            Program.Log($"主界面 {type} 失败: {error.GetType().Name}: {error.Message}");
            Post(new { id, error = error.Message });
        }
    }

    /// <summary>趁空把截图里的字都认一遍，搜索才搜得到。</summary>
    private async Task IndexAsync()
    {
        if (_indexing)
        {
            return;
        }

        _indexing = true;
        try
        {
            var read = 0;
            foreach (var path in _backend.WithoutText())
            {
                try
                {
                    await Task.Run(() => _backend.HandleTextAsync(path));
                    read++;
                }
                catch (Exception error)
                {
                    Program.Log($"认字失败 {Path.GetFileName(path)}: {error.Message}");
                }
            }

            if (read > 0)
            {
                _backend.SaveText();
                Post(new { @event = "changed" });
            }
        }
        finally
        {
            _indexing = false;
        }
    }

    private void Post(object message) => OnUi(_ => _web?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json)));

    private void BringUp()
    {
        if (_form!.WindowState == Forms.FormWindowState.Minimized)
        {
            _form.WindowState = Forms.FormWindowState.Normal;
        }

        _form.Show();
        _form.Activate();
        Post(new { @event = "show", page = _page });
    }

    private void OnUi(Action<Forms.Form> action)
    {
        if (_form is { IsHandleCreated: true, IsDisposed: false } form)
        {
            form.BeginInvoke(() => action(form));
        }
    }
}
