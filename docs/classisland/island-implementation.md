# ClassIsland 原版信息岛实现分析（照搬映射）

分析对象：`third_party/ClassIsland`（net8.0 / Avalonia 11.3.17）。
目标：把原版信息岛的窗口、行、组件、课表数据与状态计算逐层对照到 ExusiAI 的原生实现，
不再依赖 `ClassIsland.Desktop.exe`，也不重写一套与原版无关的 UI。

## 1. 窗口层

| 原版位置 | 行为 |
| --- | --- |
| `MainWindow.axaml` 135-160 行 | 窗口 `Background=Transparent`、`TransparencyLevelHint=Transparent`、`SystemDecorations=None`、`CanResize/Maximize/Minimize=False` |
| `MainWindow.axaml.cs` `OldWindowPosUpdateImpl` (890-960 行) | `Width = screen.WorkingArea.Width / dpiX`，宽度铺满工作区；`Position` 使用物理像素 |
| 同上 | 停靠：`WindowDockingLocation` 0/1/2 = 顶部，3/4/5 = 底部；顶部 `y = offsetAreaTop + oy - safeT`，底部 `y = offsetAreaBottom - ah + oy + safeB` |
| `MainWindow.axaml` 744-745 行 | 伪类 `:dock-top`（0/1/2）、`:dock-bottom`（3/4/5），用于行内容对齐 |
| `Settings.cs` | `Scale` 用于 `LayoutTransformControl` 缩放；`Opacity`、`RadiusX`、`BackgroundColor`、`WindowDockingLocation`、`WindowDockingOffsetX/Y`、`IsIgnoreWorkAreaEnabled` |
| `MainWindowStylesAssist` | 把 `RadiusX`、`Opacity`、`BackgroundColor`、`IsCustomBackgroundColorEnabled` 以附加属性下发给行背景 |

ExusiAI 对应：`ClassIsland/ClassIslandIsland.cs`
- `CreateWindow`：无边框、透明、`Topmost`、`SizeToContent=Height`。
- `PlaceWindow`：照搬宽度与停靠计算（当前为全宽 + 底部停靠，对应 Settings 的 `WindowDockingLocation=3`）。
- `SurfaceBrush`：读取 `Opacity` 与 `BackgroundColor`，默认 `#29292B`。

## 2. 行层

| 原版位置 | 行为 |
| --- | --- |
| `XamlThemes/FluentTheme/Styles.axaml` 41-53 行 | `Border.line-background`：`Opacity = Settings.Opacity`、`Background = SolidBackgroundFillColorSecondaryBrush`、`BorderBrush = ControlElevationBorderBrush`、`BorderThickness = 1`、`CornerRadius = Settings.RadiusX`、`BoxShadow = "0 4 8 2 #48000000"` |
| `Controls/MainWindowLine.axaml` 41-79 行 | `:dock-left/:dock-center/:dock-right` 决定整行水平对齐；行 `Opacity = Settings.Opacity` |
| `MainWindowLine.cs` | `BackgroundWidth` 由组件总宽度（含 Margin）计算，用于裁剪与背景宽度 |
| `MainWindow.axaml` 337-347 行 | 行容器 `StackPanel Spacing = Settings.MainWindowLineVerticalMargin` |
| 行高常量 | `MainWindowLine.axaml` 资源 `IslandContainerHeight = 40` |

ExusiAI 对应：`ClassIslandIsland.Refresh`
- 每行一个 `Border`：`Background=SurfaceBrush()`、`BorderThickness=1`、`BorderBrush=#33FFFFFF`、
  `BoxShadow=0 4 8 2 #48000000`、`CornerRadius=Settings.RadiusX`、`Padding=(14*scale, 6*scale)`。
- 行水平对齐按 `WindowDockingLocation % 3`（左/中/右），照搬 `:dock-left/center/right`。

## 3. 组件层

| 原版位置 | 行为 |
| --- | --- |
| `ClassIsland.Core/Controls/ComponentPresenter.axaml` | 组件外壳：`TextElement.FontSize = MainWindowBodyFontSize`；`Opacity = Settings.Opacity`；宽高/对齐由 `ComponentSettings` 控制；`Margin="6 0"` |
| `MainWindow.axaml` 348-447 行 | 行内 `EditableComponentsListBox`（横向）承载组件，每个 `ComponentPresenter` |
| `ComponentSettings.cs` | `Id`（组件类型 Guid）、`Settings`、字号、透明度、宽度、对齐、`RelativeLineNumber`、隐藏规则 |
| `ComponentsService.cs` 33-52 行 | 默认布局：`df3f8295…`（时间） + `1db2017d…`（课程表） |

ExusiAI 对应：组件 Id 常量 `CiComponentKinds.Time/Schedule/CustomText`，
渲染在 `RenderClock/RenderSchedule`；未知 Id（原版插件组件）直接跳过，不再显示“未知组件”。

## 4. 课程表组件

| 原版位置 | 行为 |
| --- | --- |
| `Controls/Components/ScheduleComponent.axaml` | `LessonsListBox` 横向列出 `ClassPlan.TimeLayout.Layouts` 的全部时间点；`Height=40`；占位文字 `PlaceholderTextNoClass` / `PlaceholderTextAllClassEnded` |
| `Core/Controls/LessonsControls/LessonsListBox.axaml` | 每节课一个 `LessonControlExpanded`（当前/展开）或 `LessonControlMinimized`；分隔线用 `LessonControlSeparator`；完成课程 `Opacity=0.6` |
| `LessonControlExpanded.axaml` | 科目名（强调字号）+ 时间/剩余 + 进度条；当前课程高亮；行内左 `Border Width=16 * ScheduleSpacing` |
| `LessonControlBase.cs` | 按 `CurrentTimeLayoutItem` 找 `ClassInfo` 的 `SubjectId`，未找到用 `Subject.Fallback`（“???”）；进度由 `TimeLongToPercentMultiConverter` 计算 |
| `ScheduleComponent.axaml.cs` | 维护 `IsAfterSchool`、`TomorrowClassPlan`、`LessonsListBoxSelectedIndex`（与 `LessonsService.CurrentSelectedIndex` 双向绑定） |

ExusiAI 对应：`ClassIslandIsland.RenderSchedule`
- 取 `state.Layout.Points` 中 `TimeType==0` 的课程，从当前节（或下一节）开始最多 7 节横向排列；
- 当前节：白色科目名 + “剩余 mm:ss” + 进度条；未来节：灰色科目名 + 开始时间；
- 科目缺失显示 `???`（原版 `Subject.Fallback`）；
- 无课表/已结束使用组件 Settings 的占位文字。

## 5. 时钟组件

| 原版位置 | 行为 |
| --- | --- |
| `Controls/Components/ClockComponent.axaml.cs` | `PostMainTimerTicked` 每秒刷新；显示 `HH:mm`（可含秒）、日期与周次；使用 `MainWindowEmphasizedFontSize`/大字号资源 |

ExusiAI 对应：`RenderClock`：`HH:mm` + “M月d日 ddd · 第 N 周”。

## 6. 课表选择与状态计算

| 原版位置 | 行为 |
| --- | --- |
| `Services/LessonsService.cs` `LoadCurrentClassPlan` (559-580 行) | `IsClassPlanEnabled` 关闭 → `CurrentClassPlan=null`；否则 `GetClassPlanByDate(now)` |
| 同文件 `GetClassPlanByDate` (590-620 行) | `plan.TimeRule.WeekDay == (int)time.DayOfWeek`（周日=0）；`WeekCountDiv==0` 不轮换；否则按 `MultiWeekRotationOffset/MaxCycle` 轮换；`AssociatedGroup` 必须匹配选中的课表群 |
| 同文件 426-505 行 | 每 tick 求 `CurrentSelectedIndex` 与 `CurrentTimeLayoutItem`：当前时间落在哪个时间点；结束后指向下一节 |
| 同文件 | 状态 `CurrentState`（OnClass/Breaking/...）、通知（上课/下课/准备）、`PostMainTimerTicked` |

ExusiAI 对应：`CiEngine.Compute`
- `SelectPlan`：`WeekDay == (int)DayOfWeek` + 多周轮换（`WeekCountDiv/Total`），无匹配返回 `null`（原版同样显示“今天没有课程”）；
- `Current`/`Next`/`Remaining`/`Progress` 与该时间点对应 `CiClassInfo.SubjectId` 的科目名。

## 7. 数据文件

| 文件 | 原版结构 |
| --- | --- |
| `Profiles/<SelectedProfile>` | `Name`、`TimeLayouts`、`ClassPlans`（含 `TimeRule`、`Classes[]`、`TimeLayoutId`）、`Subjects`、`ClassPlanGroups` |
| `Config/ComponentLayouts/<CurrentComponentConfig>.json` | `Lines[] → Children[]`，每个组件含 `Id`、`Settings`、字号/透明度/宽度/对齐 |
| `Settings.json` | `WindowDockingLocation`、`Opacity`、`RadiusX`、`Scale`、`BackgroundColor`、`IsCustomBackgroundColorEnabled`、`IsMainWindowVisible`、`MainWindowLineVerticalMargin`、`SingleWeekStartTime` 等 |

ExusiAI 对应：`CiStore`（路径与读写，保留原字段）、`CiModel`（`JsonObject` 包装，未知字段不丢失）。

## 8. 当前实现尚未照搬的部分

1. 多行与行内多组件嵌套：原版支持多行、每行任意组件、拖拽编辑；当前按布局文件渲染行与组件，只支持一层。
2. 课程表完整列表：原版显示当天全部课程并支持横向滚动/裁剪；当前从当前节开始最多显示 7 节。
3. 组件设置覆盖：原版每个组件的字号/宽度/对齐/透明度独立生效；当前只取了行级与少量设置。
4. 原版 40+ 内置组件（天气、倒计时、分组、文本等）与插件组件：当前只实现时间、课程表、文本。
5. 编辑模式、隐藏规则、动画、通知特效：未实现。

## 9. 完整照搬原版应用的两个硬约束（已实测）

1. 编译：`third_party/ClassIsland` 的 `vendors/EdgeTtsSharp` 使用 `LangVersion 13`，需要 .NET 9 SDK；
   本机只有 SDK 8.0.400，直接 `ProjectReference` 会报 `CS1617: /langversion 的选项“13”无效`。
2. 运行时：原版嵌入式入口 `ClassIsland.Desktop.Program.RunEmbedded` 内部执行
   `AppBuilder.Configure<App>()...StartWithClassicDesktopLifetime`，会创建第二个 Avalonia `Application`；
   ExusiAI 的 Avalonia 壳已经占用了进程级 Avalonia 运行时，二者不能在同一进程并列启动。
   要做到“原版代码原样跑”，必须把 ExusiAI 壳改为以 `ClassIsland.App` 为宿主（合并 Application），
   而不是让两个应用各自启动。
