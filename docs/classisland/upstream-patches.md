# ClassIsland 上游改动记录

ExusiAI 以**源码复用**方式在宿主进程内运行 ClassIsland（`third_party/ClassIsland`），而不是打包或启动 `ClassIsland.exe`。
为了让原版在嵌入模式下可用，对上游做了最小改动；本文件是唯一的改动清单，升级上游时必须逐条重新核对。

原则：

- 只加不删，默认行为保持上游原样（新增 API 默认 `null` 时等价于原逻辑）；
- 改动必须能被注释解释清楚“为什么嵌入宿主需要它”；
- 不修改上游的许可证、程序集名、命名空间或公开类型语义。

## 改动清单

| 文件 | 类型 | 原因 |
|---|---|---|
| `ClassIsland/EmbeddedHostOptions.cs` | 新增 API | 嵌入宿主需要区分“会话窗口”和“宿主自己的窗口” |
| `ClassIsland/App.axaml.cs` | 行为修正 | 挂起会话时不再关闭宿主窗口 |
| `ClassIsland/Helpers/ShellFolderHelper.cs` | 行为修正 | 提权/受限宿主里打开目录失败 |
| `platforms/ClassIsland.Platforms.Windows/Services/DesktopService.cs` | 行为修正 | 开机启动项应指向 ExusiAI，而不是 ClassIsland |
| `ClassIsland/Views/SettingPages/GeneralSettingsPage.axaml` | 文案 | 设置项名称改为“随 ExusiAI 启动” |
| `ClassIsland/Views/SettingsWindowNew.axaml.cs` | 新增方法 | 宿主直接切换设置页，不弹独立窗口 |
| `ClassIsland.Core/ThemeBase.axaml` | 尺寸 | 设置容器宽度收窄到 720，适配嵌入窗口 |

### 1. `EmbeddedHostOptions.ShouldCloseForEmbeddedSession`

```csharp
public Func<Avalonia.Controls.Window, bool>? ShouldCloseForEmbeddedSession { get; set; }
```

`StopSessionAsync` 默认关闭会话期间打开的所有窗口。嵌入宿主的主窗口也在 `DesktopLifetime.Windows` 里，
如果一并关闭，`OnExplicitShutdown` 会让整个宿主进程退出（实测表现：禁用 ClassIsland 插件后宿主直接消失）。
新增回调让宿主声明哪些窗口不属于会话：

```csharp
EmbeddedOptions.ShouldCloseForEmbeddedSession = static window => window is not MainWindow;
```

为 `null` 时完全保持上游行为（关闭全部窗口）。

### 2. `App.axaml.cs` 的挂起窗口过滤

```csharp
foreach (var window in DesktopLifetime?.Windows.ToArray() ?? [])
{
    if (EmbeddedOptions?.ShouldCloseForEmbeddedSession?.Invoke(window) == false)
        continue;
    ...
}
```

配套第 1 条：只有回调判定属于会话的窗口才被关闭。

### 3. `ShellFolderHelper.OpenDirectory`

原实现直接 `Process.Start(explorer.exe)`：在提权进程里会返回 `0xc0000142`，在受限宿主里 ShellExecute 也可能被拒。
改为优先 `SHParseDisplayName` + `SHOpenFolderAndSelectItems`（交给已在运行的资源管理器），
失败再退回 `UseShellExecute`；两者都失败时抛出带完整路径的 `IOException`，让用户至少能手动打开。

### 4. `DesktopService` 开机启动项

原实现把启动项写成 `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\ClassIsland.lnk`，
在 ExusiAI 里会单独拉起一个 ClassIsland 进程。改为：

- 启动项文件：`ExusiAI.lnk`（`AppBase.ExecutingEntrance` 即宿主 exe，参数 `--autostartup`）；
- 启用时删除旧的 `ClassIsland.lnk`，避免重复启动。

宿主设置页的“开机自启动”与 ClassIsland 设置页的“随 ExusiAI 启动”读写同一个 `ExusiAI.lnk`，状态天然一致。

### 5. `GeneralSettingsPage.axaml`

设置项标题由“开机自启”改为“随 ExusiAI 启动”，说明改为“开机时自动启动 ExusiAI（信息岛随主程序一起启动）”，
与第 4 条的实际行为一致。

### 6. `SettingsWindowNew.NavigateTo`

```csharp
public Task NavigateTo(SettingsPageInfo? info, Uri? uri = null) => CoreNavigate(info, uri);
```

宿主需要把 ClassIsland 的设置嵌入自己的页面容器，原公开 API 只有 `Open()`（会弹独立窗口）。

### 7. `ThemeBase.axaml` 的 `SettingsContainerWidth`

`960` → `720`：嵌入窗口宽度通常小于 ClassIsland 独立窗口，960 的容器会横向溢出。

## 升级上游的核对步骤

1. `git diff -- third_party` 确认上述 7 个文件仍只有这些改动；
2. 若上游已自行修复同类问题（例如启动项、ShellExecute），删除对应 patch 并更新本文件；
3. 重新验证：禁用 ClassIsland 插件后宿主进程存活、信息岛消失；重新启用后岛恢复；
4. 更新 `docs/classisland/avalonia-progress.md` 中的兼容说明。
