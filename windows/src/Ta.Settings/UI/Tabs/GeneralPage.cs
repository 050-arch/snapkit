using System.Windows.Controls;
using Ta.Settings.Core;
using Ta.Settings.Services;

namespace Ta.Settings.UI.Tabs;

/// <summary>
/// 常规页。对应 macOS <c>GeneralSettingsView</c>（SettingsView.swift:183-226）。
/// 三个区块：截图完成后 / 结果胶囊 / 历史与隐私。
/// 读写全部走 <see cref="SettingsKeys"/> 里的键（参考文档 §10.6）。
/// </summary>
public sealed class GeneralPage : TaTabPage
{
    private TaPicker _postCapturePicker = null!;
    private Slider _durationSlider = null!;
    private TextBlock _durationValue = null!;
    private TaToggleRow _saveHistory = null!;
    private TextBlock _historyHint = null!;
    private TaToggleRow _recordSystemAudio = null!;
    private TaToggleRow _recordMicrophone = null!;
    private TaToggleRow _launchAtLogin = null!;

    /// <summary>构造。</summary>
    public GeneralPage(TaServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    protected override FrameworkElement Build()
    {
        var action = PostCaptureActions.FromRaw(Services.Settings.GetString(SettingsKeys.PostCaptureAction));
        _postCapturePicker = new TaPicker(
            PostCaptureActionsDisplayNames(),
            PostCaptureActions.DisplayName(action),
            320);
        _postCapturePicker.SelectionChanged += (_, _) =>
        {
            var selected = PostCaptureActions.All
                .FirstOrDefault(a => string.Equals(PostCaptureActions.DisplayName(a), _postCapturePicker.SelectedItem, StringComparison.Ordinal));
            Services.Settings.SetString(SettingsKeys.PostCaptureAction, PostCaptureActions.Raw(selected));
        };

        _durationValue = TaPrimitives.Text(
            FormatDuration(Services.Settings.GetDouble(SettingsKeys.ResultBarDuration, SettingsDefaults.ResultBarDuration)),
            Brand.TaTypography.Caption,
            Brand.TaBrushes.Ink,
            mono: true);
        _durationSlider = new Slider
        {
            Minimum = SettingsDefaults.ResultBarDurationMin,
            Maximum = SettingsDefaults.ResultBarDurationMax,
            TickFrequency = SettingsDefaults.ResultBarDurationStep,
            IsSnapToTickEnabled = true,
            Value = Services.Settings.GetDouble(SettingsKeys.ResultBarDuration, SettingsDefaults.ResultBarDuration),
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _durationSlider.ValueChanged += (_, _) =>
        {
            Services.Settings.SetDouble(SettingsKeys.ResultBarDuration, _durationSlider.Value);
            _durationValue.Text = FormatDuration(_durationSlider.Value);
        };

        _saveHistory = new TaToggleRow(
            "在本机保存截图历史",
            detail: null,
            isOn: Services.Settings.GetBool(SettingsKeys.SaveHistory, SettingsDefaults.SaveHistory));
        _saveHistory.Toggled += (_, _) =>
        {
            Services.Settings.SetBool(SettingsKeys.SaveHistory, _saveHistory.IsOn);
            Refresh();
        };

        _historyHint = TaPrimitives.Text(
            HistoryHint(Services.Settings.GetBool(SettingsKeys.SaveHistory, SettingsDefaults.SaveHistory)),
            Brand.TaTypography.Caption,
            Brand.TaBrushes.MutedInk,
            wrap: true);

        _recordSystemAudio = new TaToggleRow(
            "录屏时录电脑声音",
            detail: "电脑正在播放的声音，比如网课、视频里的讲话",
            isOn: Services.Settings.GetBool(SettingsKeys.RecordSystemAudio, SettingsDefaults.RecordSystemAudio));
        _recordSystemAudio.Toggled += (_, _) =>
            Services.Settings.SetBool(SettingsKeys.RecordSystemAudio, _recordSystemAudio.IsOn);

        _recordMicrophone = new TaToggleRow(
            "录屏时录麦克风",
            detail: "用默认录音设备录你的讲解，和电脑声音混在一起；用外放时建议戴耳机，免得回声",
            isOn: Services.Settings.GetBool(SettingsKeys.RecordMicrophone, SettingsDefaults.RecordMicrophone));
        _recordMicrophone.Toggled += (_, _) =>
            Services.Settings.SetBool(SettingsKeys.RecordMicrophone, _recordMicrophone.IsOn);

        _launchAtLogin = new TaToggleRow(
            "开机自动启动",
            detail: "登录 Windows 后在托盘里安静启动，按 Alt+A 就能截图；可在任务管理器“启动应用”里看到",
            isOn: Services.Settings.GetBool(SettingsKeys.LaunchAtLogin, SettingsDefaults.LaunchAtLogin));
        _launchAtLogin.Toggled += (_, _) =>
            Services.Settings.SetBool(SettingsKeys.LaunchAtLogin, _launchAtLogin.IsOn);

        return Page(
            new TaCard(
                _launchAtLogin,
                new System.Windows.Thickness(14),
                12,
                Brand.TaBrushes.ElevatedPaper84),
            new TaCard(
                TaLayout.V(
                    10,
                    new TaFieldRow("默认动作", _postCapturePicker),
                    TaPrimitives.Text(
                        "这个设置只影响通用截图；极速识别、截图翻译、复制图片和钉图快捷键会直接执行。",
                        Brand.TaTypography.Caption,
                        Brand.TaBrushes.MutedInk,
                        wrap: true)),
                new System.Windows.Thickness(14),
                12,
                Brand.TaBrushes.ElevatedPaper84),
            new TaCard(
                TaLayout.H(
                    12,
                    TaPrimitives.Text("自动隐藏", Brand.TaTypography.Callout, Brand.TaBrushes.Ink),
                    _durationSlider,
                    _durationValue),
                new System.Windows.Thickness(14),
                12,
                Brand.TaBrushes.ElevatedPaper84),
            new TaCard(
                TaLayout.V(
                    8,
                    _saveHistory,
                    _historyHint),
                new System.Windows.Thickness(14),
                12,
                Brand.TaBrushes.ElevatedPaper84),
            new TaCard(
                TaLayout.V(
                    8,
                    _recordSystemAudio,
                    _recordMicrophone),
                new System.Windows.Thickness(14),
                12,
                Brand.TaBrushes.ElevatedPaper84));
    }

    /// <inheritdoc />
    public override void Refresh()
    {
        _historyHint.Text = HistoryHint(_saveHistory.IsOn);
    }

    private static string HistoryHint(bool on) => on
        ? "复制和钉图的截图各存一份到“图片\\snapkit\\最近截图”，只留最近 200 张；点托盘图标就能看到最近的截图和录屏。只存在这台电脑上。"
        : "截图只放进剪贴板，不存文件；托盘面板里只显示 Ctrl+S 保存的截图和录屏。";

    private static string FormatDuration(double seconds)
        => seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 秒";

    private static string[] PostCaptureActionsDisplayNames()
        => PostCaptureActions.All.Select(PostCaptureActions.DisplayName).ToArray();
}
