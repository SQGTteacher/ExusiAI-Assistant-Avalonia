# ClassIsland 插件（2.0.0）

信息岛本体由 ExusiAI 宿主内嵌的 ClassIsland 提供，本插件不再启动第二份运行时。

## 职责

- 在托盘菜单里注册「显示信息岛 / 隐藏信息岛」。
- 不注册导航页：ClassIsland 的完整设置已由宿主提供，插件再放一个状态页只是重复入口。
- 通过宿主共享的 `ClassIsland` 程序集读写 `Settings.IsMainWindowVisible`。

## 与 1.x 的区别

1.x 会从 `NativeClassIsland` 目录反射启动一份独立的 ClassIsland.Desktop，和宿主内嵌的实例重复。
2.0.0 删除了 `ClassIslandHost`、`ClassIslandRuntimeLoadContext` 与 `NativeClassIsland` 打包，只保留控制逻辑。

## 依赖

- `ExusiAI.Extension.Avalonia`（表现层契约）
- `ClassIsland`（宿主提供，`Private=false` 不打包）
