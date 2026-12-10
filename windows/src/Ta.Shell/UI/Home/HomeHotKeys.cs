using System.Text.Json;
using Ta.HotKeys;

namespace Ta.Shell.UI.Home;

/// <summary>主界面改快捷键要用的东西。真实现在 Composition/HomeHotKeys.cs。</summary>
public interface IHomeHotKeys
{
    IReadOnlyDictionary<GlobalHotKeyAction, HotKeyShortcut> Shortcuts { get; }

    /// <summary>快捷键被别的软件占着，现在按了没反应。</summary>
    bool Blocked { get; }

    /// <summary>录新键时暂时放开所有快捷键，不然按到旧的会真的开始截图。</summary>
    void Pause(bool on);

    /// <summary>改一个快捷键；失败返回原因，原来的不变。</summary>
    Task<string?> ChangeAsync(GlobalHotKeyAction action, HotKeyShortcut shortcut);
}

/// <summary>哪些键能当快捷键、怎么显示。</summary>
internal static class HomeHotKeyRules
{
    private static string NameOf(GlobalHotKeyAction action) => action switch
    {
        GlobalHotKeyAction.InteractiveCapture => "截图",
        GlobalHotKeyAction.ImageCapture => "截完直接复制",
        GlobalHotKeyAction.IntelligentCapture => "截完直接取字",
        GlobalHotKeyAction.TranslationCapture => "截完直接翻译",
        GlobalHotKeyAction.PinCapture => "截完直接钉住",
        _ => "长截图",
    };

    private static readonly GlobalHotKeyAction[] Order =
    {
        GlobalHotKeyAction.InteractiveCapture,
        GlobalHotKeyAction.ImageCapture,
        GlobalHotKeyAction.IntelligentCapture,
        GlobalHotKeyAction.TranslationCapture,
        GlobalHotKeyAction.PinCapture,
        GlobalHotKeyAction.LongCapture,
    };

    public static object Describe(IHomeHotKeys keys) => new
    {
        blocked = keys.Blocked,
        items = Order.Select(action =>
        {
            var shortcut = keys.Shortcuts[action];
            return new
            {
                action = action.RawValue(),
                name = NameOf(action),
                keys = shortcut.IsUnassigned ? Array.Empty<string>() : shortcut.DisplayText.Split('+'),
                isDefault = shortcut.Identity == action.DefaultShortcut().Identity,
            };
        }),
    };

    /// <summary>vk 为 0 表示恢复默认（截图是 Alt+A，其余是不设）。</summary>
    public static async Task ChangeAsync(IHomeHotKeys keys, JsonElement data)
    {
        var raw = data.GetProperty("action").GetString();
        var action = GlobalHotKeyActions.All.First(a => a.RawValue() == raw);
        var key = data.GetProperty("vk").GetUInt16();
        HotKeyShortcut shortcut;
        if (key == 0)
        {
            shortcut = action.DefaultShortcut();
        }
        else
        {
            bool Held(string name) => data.GetProperty(name).GetBoolean();
            var result = HotKeyRecorder.Capture(key, Held("control"), Held("alt"), Held("shift"), Held("win"));
            shortcut = result.Shortcut ?? throw new InvalidOperationException("这个键用不了，换一个");
            Check(shortcut);
        }

        foreach (var (other, taken) in keys.Shortcuts)
        {
            if (other != action && !shortcut.IsUnassigned && taken.Identity == shortcut.Identity)
            {
                throw new InvalidOperationException($"这个键已经给“{NameOf(other)}”用了，换一个");
            }
        }

        if (await keys.ChangeAsync(action, shortcut).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException("这个键被别的软件占用了，换一个");
        }
    }

    private static void Check(HotKeyShortcut shortcut)
    {
        var functionKey = shortcut.VirtualKey is >= 0x70 and <= 0x7B;
        var strong = shortcut.Modifiers & ~HotKeyModifiers.Shift;
        if (strong == HotKeyModifiers.None && !functionKey)
        {
            throw new InvalidOperationException("要和 Ctrl 或 Alt 一起按，不然会影响打字");
        }

        // 抢走这些，电脑上别的软件就没法用了。
        var everyday = (shortcut.Modifiers == HotKeyModifiers.Control && "ACVXZYSFPNOWT".Contains((char)shortcut.VirtualKey))
            || (shortcut.Modifiers == HotKeyModifiers.Alt && shortcut.VirtualKey is 0x73 or 0x09);
        if (everyday)
        {
            throw new InvalidOperationException("这个键别的软件天天要用，换一个");
        }
    }
}
