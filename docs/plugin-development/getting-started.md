# Plugin development

Reference `ExusiAI.Extension.Abstractions` and
`ExusiAI.Extension.SDK`. Derive from `ExtensionPluginBase`, keep construction
lightweight, and perform registration in `InitializeAsync`. Start background
work in `StartAsync` only when it can be cancelled and stopped.

Avalonia UI extensions additionally reference `ExusiAI.Extension.Avalonia` and implement
`IAvaloniaExtension`:

```csharp
public sealed class MyPlugin : ExtensionPluginBase, IAvaloniaExtension
{
    public IReadOnlyList<AvaloniaPageContribution> GetPages() =>
    [
        new("my.plugin.page", "我的页面", "Home", static () => new MyPage())
    ];

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() =>
    [
        new("my.plugin.refresh", "刷新", static _ => Task.CompletedTask)
    ];
}
```

* `GetPages` / `GetTrayCommands` 在插件进入 `Running` 之后才会被宿主读取，因此核心生命周期契约
  仍然与 UI 框架无关；
* 视图工厂在宿主 UI 线程上调用，插件不得缓存宿主创建的控件；
* 需要内嵌 ClassIsland 会话的插件（例如 `exusiai.classisland`）在 `StartAsync` 调用
  `AvaloniaExtensionHost.Session?.RequestRunning()`、在 `StopAsync` 调用 `RequestSuspended()`，
  由宿主决定启动/挂起时机；
* 不要持有宿主静态对象，或在 `StopAsync` 之外订阅事件后不取消订阅；
* WPF 时代的 `ExusiAI.Extension.Wpf` / `IWpfNavigationExtension` 已归档到 `legacy/`，
  新的插件一律走 Avalonia 契约。

Plugins whose native UI platform cannot be recreated safely in one process may
implement `ISuspendablePlugin`. `SuspendAsync` must still stop and dispose every
user-visible or background service and remove its native session resources;
only the explicitly process-scoped platform may remain. `ResumeAsync` rebuilds
the session. `StopAsync` remains the terminal path and must release the retained
platform. The runtime keeps such an instance private while its package is
disabled and exposes no UI contributions until resume succeeds.
