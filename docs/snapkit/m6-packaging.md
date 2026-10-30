# M6: branding and portable ZIP

## Branding

| Item | Upstream Ta | snapkit |
|---|---|---|
| Product name (tray, result bar, Settings, welcome) | 拓 / Ta | snapkit |
| Tagline | — | 一键截图，信息到手。 |
| Brand colour (`TaPalette.Cinnabar`, field name kept) | #D6402F | #006EE6 |
| Icon (exe, tray, welcome, result bar badge) | single glyph 拓 | blue rounded square with crop corners, `windows/tools/MakeIcon` |
| Main exe | Ta.Shell.exe | snapkit.exe |
| Settings exe | Ta.Settings.exe | snapkit.Settings.exe |
| CLI | ta.exe | ta.exe (unchanged: Agent skills call `ta`) |
| Data | %LOCALAPPDATA%\Ta | %LOCALAPPDATA%\snapkit (since M0) |

Namespaces, project names and the Agent protocol identity (`system.handshake` → `server: "Ta"`) stay as they were so upstream changes still merge.
`ta status` now reports `app: snapkit`.

User-visible strings that named 拓 were replaced, for example 开始拓取 → 开始截图 and 打开拓 → 设置 → 打开 snapkit → 设置.

Regenerate the icon with:

```
dotnet run -c Release --project windows\tools\MakeIcon -- windows\assets
```

## Version

`windows/Directory.Build.props` sets `Version` 0.1.0 and Product/Company/Copyright for every project.
`AppVersion.Current` (tray) and `TaServices.Version` (welcome window) read `AssemblyInformationalVersion`, so bumping the version is a one-line change.

## Portable ZIP

```
powershell -ExecutionPolicy Bypass -File windows\tools\publish.ps1
```

- Output: `windows\artifacts\snapkit-windows-x64-v0.1.0.zip` (git-ignored).
- Self-contained win-x64 with ReadyToRun, so no .NET install is needed. Pass `-NoReadyToRun` for a smaller package.
- Contents: snapkit.exe, snapkit.Settings.exe, ta.exe, the shared runtime, LICENSE.txt (upstream MIT), NOTICE.txt (credits Ta and .NET) and README.txt.
- Size: 83.9 MB zipped, 206 MB extracted, 282 files.

## Fixed along the way

- The welcome window showed Mac symbols (⇧⌥⌘2) for hotkeys. It now shows Shift+Alt+Win+2.
- The welcome window showed a hard-coded v1.0.0.
- In dev builds, `SettingsAppLauncher` looked for the Settings exe under the wrong TFM folder.

## Smoke test (extracted ZIP, %TEMP%)

- snapkit.exe starts in the tray (69 MB working set) and opens the welcome window on first run through the side-by-side snapkit.Settings.exe.
- `snapkit.exe --capture-interactive` forwarded to the running instance shows the overlay in about 300 ms, counting the second-process start. Esc closes it.
- `ta.exe status` returns bridge ready, version 0.1.0 and app snapkit.
- File version info: Product snapkit 0.1.0 on all three exes.
- Tests: 1,349 passing.

## Single hotkey: Alt+A (M6b)

As with WeChat, there is one key to remember. Alt+A starts a region capture, and every function is on the toolbar after selecting.
The other five actions are unassigned by default (VK 0, never registered) and can be bound in Settings → 快捷键. Backspace clears a binding.

- Shell (`Ta.HotKeys`) and Settings now share the same defaults. Upstream disagreed: Settings showed Win+Alt+Shift+N while the shell registered Ctrl+Alt+Shift+N.
- On startup, `HotKeyPreferences.ForgetLegacyDefaults` drops stored values that still equal the upstream Ctrl+Alt+Shift+1..6 defaults. Custom bindings are kept.
- If Alt+A is taken (for example by WeChat's own Alt+A), the error tells the user to change one side.
- The welcome window and tray menu hide the key badge for unassigned actions.
- Live check: Alt+A opened the overlay 97 ms after the keypress, with 59 ms capture latency.

## Not done (out of V1 scope)

- No installer, Start-menu entry or start-at-login option. To start at login, put a shortcut to snapkit.exe in `shell:startup`.
- No code signing, so SmartScreen may warn on first run ("More info" → "Run anyway").
- No auto-update.
