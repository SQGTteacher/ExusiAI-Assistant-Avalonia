# ExusiAI -> Avalonia 迁移映射表（完整版）

生成时间: 2026-10-25 16:25:35
扫描范围: src/ 与 plugins/（排除 bin/obj）
文件总数: 125
有 UI/平台依赖: 37

## 区域统计

| 区域 | 文件 | High | Medium | Low |
|---|---|---|---|---|
| App | 33 | 2 | 2 | 29 |
| Other | 43 | 3 | 0 | 40 |
| Plugin.ArkPets | 12 | 0 | 0 | 12 |
| Plugin.ClassIsland | 8 | 0 | 0 | 8 |
| Plugin.Other | 8 | 0 | 0 | 8 |
| PluginSdk | 21 | 0 | 0 | 21 |

## 插件清单

| Id | 名称 | 版本 | 入口 | 有 XAML | cs 文件 |
|---|---|---|---|---|---|
| exusiai.ark-pets | ArkPets 桌宠 | 0.2.1 | ExusiAI.Plugin.ArkPets.dll / plugin | False | 11 |
| exusiai.classisland | ClassIsland | 1.1.0 | ExusiAI.Plugin.ClassIsland.dll / plugin | False | 7 |
| exusiai.file-viewer | 文件查看器 | 0.2.1 | ExusiAI.Plugin.FileViewer.dll / plugin | False | 2 |
| exusiai.roll-call | 课堂点名器 | 0.2.1 | ExusiAI.Plugin.RollCall.dll / plugin | False | 4 |

## 高风险文件

| 文件 | 区域 | 依赖 | 替代方案 | 阶段 |
|---|---|---|---|---|
| src\ExusiAI.Desktop\ExusiAI.Desktop.csproj | App | WinForms.Host | NativeControlHost 或独立进程 | P3/P4 |
| src\ExusiAI.Desktop\MainWindow.xaml.cs | App | WPF.Media;WPF.Interop;WinForms.Host;DWM;TrayIcon;Dispatcher | Dispatcher.UIThread | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\FileViewerPage.cs | Other | WPF.Controls;WPF.Media;Print;Clipboard;Dispatcher | Dispatcher.UIThread | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\VideoPreviewControl.cs | Other | WPF.Controls;Media;Dispatcher | Dispatcher.UIThread | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\ViewerPackageProbe.cs | Other | Media | LibVLCSharp 或第三方播放器 | P3/P4 |

## 阶段
- P0: Avalonia 壳骨架与服务层复用
- P1/P2: 设计 token、控件库、窗口壳、设置页
- P3: 插件宿主与插件页迁移
- P4: 桌面集成（DPI/圆角/模糊/托盘/剪贴板/媒体/打印）与打包

完整清单: mapping.csv；插件清单: plugins.csv。
