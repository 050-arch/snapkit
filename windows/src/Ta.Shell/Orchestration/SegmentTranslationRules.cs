using System.Text.RegularExpressions;

namespace Ta.Shell.Orchestration;

/// <summary>
/// 逐行翻译时哪些行原样保留、不发给模型（snapkit O1，纯逻辑）。
/// 只挑“翻译了只会出错”的：网址、邮箱、路径、文件名/版本号/代码标识符、没有字母的数字符号。
/// 普通单词（包括全大写的 RUNNING 这类状态词）照常交给模型。
/// </summary>
public static partial class SegmentTranslationRules
{
    public static bool KeepAsIs(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || !trimmed.Any(char.IsLetter))
        {
            return true;
        }

        return Url().IsMatch(trimmed)
               || Email().IsMatch(trimmed)
               || WindowsPath().IsMatch(trimmed)
               || UnixPath().IsMatch(trimmed)
               || CodeToken().IsMatch(trimmed);
    }

    [GeneratedRegex(@"^(https?://|www\.)\S+$", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")]
    private static partial Regex Email();

    [GeneratedRegex(@"^[A-Za-z]:\\\S*$")]
    private static partial Regex WindowsPath();

    [GeneratedRegex(@"^(~|\.{1,2})?/\S+$")]
    private static partial Regex UnixPath();

    /// <summary>
    /// 不含空格、中间带 . _ / \ : + 的 ASCII 片段：snapkit.exe、v0.1.0、MF_E_INVALIDMEDIATYPE、Ctrl+Shift+S。
    /// 符号只在末尾的不算（“Done.”“Name:” 仍要翻译）。
    /// </summary>
    [GeneratedRegex(@"^(?=\S*[._/\\:+]\S)[A-Za-z0-9._\-/\\:+#@()\[\]]+$")]
    private static partial Regex CodeToken();
}
