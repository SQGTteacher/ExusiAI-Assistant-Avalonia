# Phase 2 goals

> 历史文档：本节描述 0.2.0-preview.4 的 WPF 时代。当前分支 `feat/avalonia-native` 已把表现层
> 整体换成 Avalonia（`ExusiAI.Desktop.Avalonia`），WPF 的 `ExusiAI.Desktop` / `ExusiAI.Extension.Wpf` /
> 文件查看器 / ArkPets 已归档到 `legacy/`。最新的计划与状态见 `docs/classisland/avalonia-progress.md`。

Phase 2 turns the verified platform foundation into a usable local extension
desktop. Work is split into reviewable increments instead of adding classroom
features directly to the host.

## Delivered through 0.2.0-preview.4

- Native Windows 11 Mica and Acrylic backdrops with DWM-owned window corners.
- Eight persistent editor-style color schemes, including system-following mode.
- A fixed host navigation model and a dedicated single-page plugin workspace.
- Runtime plugin enable, disable, retry, unload, and persistent disabled state.
- Lock-free managed plugin loading so package files can be replaced safely.
- Discovery across bundled and per-user package directories.
- A searchable local resource catalog with package compatibility metadata.
- Runtime, build, architecture, data-directory, package-directory, and log diagnostics.
- Build-number stamping and automatic sample-package inclusion in publish output.
- A ClassIsland Misha feature port with seven navigation areas, persistent
  schedule state, clock, countdown, reminders, compact mode, theme resources,
  local data import/export, and a documented lifecycle boundary.
- Crash containment for host and plugin pages, global UI/background exception
  reporting, copyable diagnostics, and timestamped crash logs.
- Developer-oriented crash summaries, full-log access, direct repository Issue
  submission, and a structured GitHub Issue form with privacy safeguards.
- The ClassIsland Misha port now exposes seven functional areas: information
  display, schedule/timetable editing, component layout, reminders/automation,
  built-in modules, profile data, and complete upstream attribution.
- ClassIsland 2.2 Profile JSON interoperability for `Subjects`, `TimeLayouts`,
  `ClassPlans`, `TimeRule`, GUID relationships, and lossless preservation of
  unknown upstream fields.
- Layout/data-binding smoke tests that activate every contributed WPF page,
  preventing deferred binding failures such as the read-only progress crash.

## Next increments

1. A transactional local package installer with staging, validation, rollback,
   and explicit conflict reporting.
2. Package update and removal flows that preserve per-plugin settings.
3. Evolve the classroom showcase into data-provider-backed schedules and
   notifications while keeping it outside the desktop host.
4. Keyboard navigation, accessibility names, high-contrast validation, and a
   Windows visual smoke-test checklist.
5. Signed update metadata and an online catalog only after the local installer
   and trust model are complete.

~~The WPF shell remains replaceable.~~ 这项工作已经落地：Avalonia 宿主
（`ExusiAI.Desktop.Avalonia`）取代了 WPF 表现层，主题、包发现、设置、目录逻辑与扩展生命周期
都没有依赖具体 UI 框架，替换时只改动了表现层工程与插件契约（`ExusiAI.Extension.Avalonia`）。
