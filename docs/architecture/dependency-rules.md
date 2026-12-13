# Dependency rules

* Core, extension abstractions and theme target `net8.0` and do not reference any UI framework.
* Runtime references abstractions, never the SDK.
* SDK references abstractions and is for extension authors.
* Avalonia extension APIs are isolated in `ExusiAI.Extension.Avalonia`; WPF 时代的
  `ExusiAI.Extension.Wpf` 已归档到 `legacy/`，不再参与构建。
* Infrastructure and theme are host services; `ExusiAI.Desktop.Avalonia` composes them.
* Plugins may reference abstractions, SDK and (only for UI) `ExusiAI.Extension.Avalonia`.
  They never reference the desktop host.
* Plugins that need ClassIsland APIs reference `third_party/ClassIsland` with
  `Private="false"`: the host already loads that assembly, a plugin must not ship a second copy.
* Project references must point toward lower layers and must not form cycles.

## 上游（`third_party/ClassIsland`）

* 上游项目不在 `ExusiAI.sln` 里，只作为宿主/插件的 `ProjectReference`；
* 不要在 solution 级用 `dotnet build ExusiAI.sln -c Release`：MSBuild 会把 solution 之外的引用退回
  Debug 配置，Debug 常量下编译的 `#if DEBUG` 代码需要 Release 配置里没有的包；
* 对上游的改动只有 `docs/classisland/upstream-patches.md` 里列出的 7 处。
