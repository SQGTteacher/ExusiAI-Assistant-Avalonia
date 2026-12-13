# ExusiAI to Avalonia Migration Map

Generated: 2026-10-25 16:18:56
Scope: src/ and plugins/ (bin/obj excluded); files with UI/platform dependencies: 36

## By area

| Area | Files | High | Medium | Low |
|---|---|---|---|---|
| App | 25 |  | 2 | 22 |
| Other | 6 | 2 | 0 | 4 |
| Plugin.ArkPets | 2 | 0 | 0 | 2 |
| Plugin.ClassIsland | 1 | 0 | 0 |  |
| Plugin.Other | 2 | 0 | 0 | 2 |

## High risk files (first 60)

| File | Area | Dependencies | Phase |
|---|---|---|---|
| src\ExusiAI.Desktop\MainWindow.xaml.cs | App | WPF.Media;WPF.Interop;WinForms.Host;DWM;TrayIcon;Dispatcher | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\VideoPreviewControl.cs | Other | WPF.Controls;Media;Dispatcher | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\ViewerPackageProbe.cs | Other | Media | P3/P4 |

Full list: mapping.csv (same folder).
