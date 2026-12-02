# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## 项目概述

TimeDot — Windows 常驻工时悬浮球（WPF + WebView2）。悬浮球承载表情动画（emotion-ball），点击展开面板记录「项目号 + 用户」工时；含环形菜单、边缘吸附、快捷回复、待办、截图附件。

## 常用命令

`dotnet` 不在 PATH，必须用完整路径（本机为用户级安装；机器无管理员权限，勿尝试 winget 机器级安装）：

```powershell
# 构建整个解决方案
& "$env:USERPROFILE\.dotnet\dotnet.exe" build TimeDot.sln -c Release

# 运行（构建产物路径）
TimeDot\bin\Release\net8.0-windows\TimeDot.exe

# 数据层回归测试（自研 Check 断言，非 xunit；输出 PASS/FAIL 与失败计数）
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project TimeDot.Tests -c Release

# 待办白盒自测正规流程（数据测试 → publish 自包含单文件到 dist → --todo-uitest 读结果）
powershell -File tools\todo_uitest.ps1
```

启动坑：`bin\Release` 的 exe 是框架依赖构建，而本机 dotnet 为用户级安装（不在 apphost 默认搜索路径），
直接启动会弹「You must install .NET Desktop Runtime」模态框卡死（WPF 主循环不跑、自测委托永不执行、无任何日志）。
先设 `$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"` 再启动，或直接用 `dist` 的自包含单文件 exe。

调试用启动参数：`--expanded`（跳过动画直接展开面板）、`--auto-repro=N`（自动循环展开/收起 N 次，复现动画问题）、`--ghost-diag`（开启残影诊断：收起后的像素对账/取证/实验级联仅此开关下运行）、`--todo-show`（保持待办展开供截图）、`--todo-uitest`（待办白盒自测，走真实 handler，覆盖依赖/热力/周报/AI 设置/标签等断言，结果写 `%APPDATA%\TimeDot\uitest_result.txt`）、`--todo-vis`（播种 VIS- 示例待办并逐态截图新视觉到 `todoverify/`，截完自动清场还原）。

诊断日志：`%APPDATA%\TimeDot\error.log`（全局异常）、exe 同目录 `web.log`（WebView2 导航与 JS 消息）。数据目录 `%APPDATA%\TimeDot\`（records.jsonl / config.json / quickreplies.json / todos.json / screenshots/）。

## 架构

### 三个项目

| 项目 | 目标框架 | 职责 |
|---|---|---|
| `TimeDot.Core` | net8.0 纯库 | 数据模型 + 三个存储（无 UI 依赖，测试只测这层） |
| `TimeDot` | net8.0-windows | WPF 宿主窗口 + WebView2 球体 + WinForms 托盘 |
| `TimeDot.Tests` | net8.0 | 控制台回归测试（Program.cs 自研断言） |

### 数据层（TimeDot.Core）

三个互相独立的 Store，各自持久化，全内存态 + 锁保护：

- **`RecordStore`**（核心，records.jsonl）：一行一条 WorkRecord 的 JSONL。
  - **防抖原子写**：变更后 400ms 防抖落盘；`.tmp` → `File.Replace` 原子替换，旧版留 `.bak`；`records.meta.json` 记录上次成功落盘行数，启动时主文件有效行数低于基准则回退 `.bak`（判据是 meta 而非 bak 行数，避免删除记录后误回滚）。损坏行写入 `dropped.log` 跳过，不中断加载。
  - **单一计时不变量**：全库同一时刻只有一条记录的 Session 进行中（`End == null`）；在别条开始计时会自动停掉当前条；不足 1 秒的段视为误触直接丢弃。修改计时逻辑时必须维持这些语义。
  - `TryParseDuration`/`AdjustTotal`：手动改总时长（挪最后一段的 End；无段时补一段"刚刚结束"）。
  - 搜索：多 token AND；支持关键词 `今天/昨天/本周/today/yesterday/week` 与紧凑日期 `20260819`；8 位纯数字同时保留子串匹配（可能是项目号）。
- **`QuickReplyStore`**（quickreplies.json）：文本/图片快捷回复，图片按内容 SHA1 去重，存 `quickreply-images/`。重新编辑：`UpdateText`（空/与另一条同文拒）与 `ReplaceImage`（标题不变、仅拒与另一条同图、新文件写盘后才删旧文件）。
- **`TodoStore`**（todos.json）：待办（前置依赖 + 截止色阶 + 相关人员 + 关闭分类 + 隐藏 + 完成热力）。整文件同步读写，无防抖。新字段 `Due/People/Tags/CloseTag/Hidden/RemindedAt`（`Tags` 短语标签可多选/自填，去空白去重，老数据加载为空列表；`Update` 的 `tags=null` 不动标签、传空列表整体清空）；`Items` 排除已隐藏、`HiddenItems` 供批量模式/「已隐藏」筛选/当日钻取展示；`Close` 必须三选一（运维/运营/开发）；`TryParseDue` 支持 今天/明天/后天 H:mm、M-d H:mm、yyyy-M-d H:mm、仅日期→23:59；`DueLevel` 三阶色（宽裕/临近≤24h/逾期）；`DueReminders`+`MarkReminded` 驱动右下角弹窗，提前量在 `AppConfig.TodoRemindMinutes`（0=关；预设 1 小时/1 天/1 周三档 + 自定义 1 分钟~2 周，`TryParseRemindLead` 校验），改截止重置提醒；`DoneHistoryByDay` 按日聚合完成历史（含已隐藏，老数据无 DoneAt 回退 Created）+ `HeatStats` 算累计/峰值/活跃/连续，供热力图；`WeekStart`（周一为周始、周日归前一周）+ `CompletedInRange(start,end)`（左闭右开、含已隐藏、按完成时刻升序）供周报汇总。待办标签常驻历史存 `AppConfig.TodoTagHistory`（配置归 RecordStore 管，TodoStore 不碰 config.json）：`RecordStore.RememberTodoTags`（用过的自动常驻，同批保序插队去重、最近在前、上限 12）/`ForgetTodoTag`（× 移出常驻，不动待办已带标签，未来再用重新收集，与速记 TagHistory 同口径）。

`App.xaml.cs` 在关机/注销/进程退出时 `SaveNow()` 兜住防抖窗口。

### UI 层（TimeDot）

`MainWindow` 拆成两个 partial 文件，按此分工新增代码：

- **`MainWindow.xaml.cs`** — 窗口本体：几何常量（DIP）、`Mode` 状态机（`Free / Expanded / Docked / Quick / Todo / Radial` 六态互斥，窗口矩形随模式整体变化）、拖拽/边缘吸附（DockSnapDist 内松手吸附成 10px 小条）、动画（DispatcherTimer + 手写插值）、Win32 互操作。两处非显然的 Win32 治理：
  - **球外空气墙**（`UpdateWebPass`，40ms 轮询）：WebView2 是方形 hwnd，球是圆的；光标在方形内圆外时给 WebView2 加 `WS_EX_TRANSPARENT` 让点击穿透到下方应用。吸附态全程穿透。
  - **LayoutTodo 测量不变量**：分组视图 Refresh 走 Reset，容器重建要到 arrange 阶段才完成，单发 `Measure(460,∞)` 量到旧容器（换筛选窗高不跟内容：进已隐藏不收缩/回全部不恢复）。必须 `TodoList.InvalidateMeasure→Measure→UpdateLayout→InvalidateMeasure→复量`；离散换筛选/钻取/清钻取另加 `TodoScroll.ScrollToHome()` 归顶。
  - **LayoutRadial 夹边不变量**：环窗口以球心为中心、边长 RadialSz=252；吸边唤出后球离边仅 10px，不夹紧则靠边扇区出屏。环心必须 Clamp 到工作区内缩 RadialSz/2+2（球随环心内滑，收起时 LayoutBallOnly 归位）。
  - **残影清理**（`DispelDwmGhost`/`PostCollapseGuard`）：用 `UpdateLayeredWindow` 强制 DWM 重合成。根目录大量 `ghost_*.ps1`、`ui_*.ps1` 是当时调查这些残影/动画问题的一次性调试脚本，非产品代码，勿在其上续写功能。
  - **附属窗失焦守卫**（`Deactivated`）：`RemindPopup`（提醒设置气泡）与 `TodoToast` 是同进程独立 HWND，焦点进入它们不算失焦（`RemindPopup.IsOpen || AiSetPopup.IsOpen || _toasts.Any(IsActive)` 时跳过收起），否则一点铃铛面板就消失。
- **`TodoToast.cs`** — 右下角到期提醒弹窗（独立 Window，无 WebView 故可用 `AllowsTransparency`）；最多 4 条向上堆叠、12s 自动淡出，“查看待办”唤球展开面板。
- **试用打包**：`release\TimeDot-trial-lite-win-x64.zip`（58MB，首选分发）= 自包含单文件 exe + 试用说明，回落系统 Evergreen WebView2（已在 157/158 实测：指针链/环展开夹边/环带像素/18 张 vis 全过）；`release\TimeDot-trial-win-x64.zip`（352MB）另附 `WebView2Fixed\151.0.4129.93`（解压自 tools/wv2rt cab），供无 WebView2 的机器；体积大头是 msedge.dll 326MB+Locales 124MB，压缩算法救不了。暂存目录 `release\TimeDot-lite\`/`release\TimeDot\` 为未压缩副本。验收口径：解压独立目录启动，web.log `init ok:true`；完整包另核 msedgewebview2 子进程 Path 落在包内 WebView2Fixed；真实交互用 `tools/real_click_verify.ps1`（自由态窗恒 252，球/环只能靠环带暖色像素区分；旧 e2e_test.ps1 的矩形/窗外空白假设已失效）。
- **`MainWindow.vm.cs`** — 面板内容：`RecordViewModel`（INotifyPropertyChanged，行内备注/标签/时长/截图的 UI 状态）与全部面板事件处理（记录增删、计时按钮、标签弹层、时长编辑、快捷回复、待办）。待办隐藏/恢复三入口：已完成行尾「隐」/已隐藏行尾「显」、筛选芯片「已隐藏」、批量多选；热力图视图（`BuildHeat`）每日=近 365 天 7×N 格/每周=周柱/累计=面积曲线，色阶按非零计数分位阈值，格点击钻取当日完成列表（`_todoDayFilter` + 横幅返回/清除）；已完成行副文本记完成时刻；创建入口时钟钮展开截止/人员/标签附加行（`TodoAddOpts`，随添加生效、多行共享、非法截止拒添、收起/收起面板清空）；标签区 = 常驻芯片流（`BuildTagChips` 代码构建，点芯片体选中/取消、hover ×：已选中=取消选择/未选中=删常驻）+ 自填框（回车收为选中芯片，逗号/顿号拆多个；添加时残留文本也并集不丢输入），添加/编辑保存后 `RememberTodoTags` 进常驻区；编辑卡同构标签行（打开回填、保存整体替换）；待办行内只读标签芯片（`tagsIc`），搜索 Match 并列命中内容/人员/分类/标签；周报 prompt 每条附标签；离散换筛选/钻取/清钻取滚动归顶。快捷回复行尾铅笔唤出编辑卡（`QuickEditCard` 与新增区同位互斥，Ctrl+Enter 保存/Esc 取消，图片条目换图钮或 Ctrl+V 粘图替换内容；收起面板/删除编辑中条目联动复位）。周报模式（`_todoReport`，与热力/批量互斥）：头部「周报」芯片替位出 `ReportHost`（本周完成四格统计 + 运维/运营/开发分组清单），齿轮唤出 `AiSetPopup`（Endpoint/模型预填默认、API Key 密文自填、**不内置任何密钥**，未配 Key 点生成引导到气泡）；`TimeDot.Core/AiReport.cs` 走 OpenAI 兼容 chat/completions（Bearer、60s 超时、error.message 抽取），结果按周起点内存缓存、可复制/重新生成、失败红字；配置落 `AppConfig.AiEndpoint/AiModel/AiApiKey`。

球体交互不经过 WPF 命中测试：JS 侧捕获 pointer 事件后 `postMessage` 给 C#（`dragstart/dragmove/dragend/enter/leave/move/dblclick`），C# 用 `GetCursorPos` 绝对坐标驱动窗口移动；点击 vs 拖拽由 JS 位移阈值判定。

### 球体前端（TimeDot/Web，WebView2）

单页 `ball.html` + 四个分层 JS（自底向上）：`rings.js`（纯几何数据：25 组表情眼环 + 身体形状）、`emotions.js`（表情配置数据）、`ball.js`（SVG 渲染）、`engine.js`（rAF 状态机 + 对外 SDK `EmotionBall.create()`）。宿主页面只依赖 engine 的 SDK；表情用两位字符串 ID（'02' 待机、'00' 睡眠、'22' 计时中）。

C# ↔ JS 桥接（`InitBallWeb`）：

- 导航到虚拟域 `https://app.local/ball.html`，`WebResourceRequested` 拦截后走 `OpenWebAsset`：**磁盘 Web 目录优先（开发态改完刷新即生效），内嵌资源兜底**——csproj 里 `Web\**\*` 同时是 `EmbeddedResource` 和 `CopyToOutputDirectory`，单文件发布后 exe 独立可运行。改 Web 文件无需重编译（磁盘存在时）。
- C# → JS：`SendEmotion`/`SendAction`（`PostWebMessageAsJson`）；页面未就绪时表情缓存到 `_pendingEmotion`，`NavigationCompleted` 后补发。
- JS → C#：`WebMessageReceived`，`Dispatcher.BeginInvoke` 回 UI 线程。

### 其他

- 单实例：`Mutex("TimeDot.Singleton")`。托盘用 WinForms `NotifyIcon`（csproj 已 `Using Remove` WinForms/Drawing 全局 using，避免与 WPF 类型冲突——新增 WinForms 引用需写全限定名）。开机自启写 HKCU Run。
- 资源占用是设计目标：吸附态动画全停、每秒刷新仅面板展开时进行、空闲裁剪工作集。改动动画/刷新逻辑时不要引入常驻高频定时器。

## 约定

- 代码注释与文档一律中文，风格与现有文件一致（密集的「为什么」注释是本库特色，改动处请延续）。
- README.md 与本文档的构建命令均以本仓库根目录为准（dotnet 取本机实际安装路径）。
- 本地有 .git（master/debug 分支，HEAD 曾在 debug/ghost-corner）；本机 git 不在 PATH 且 HTTPS 通道不可用，推送走 `tools/api_push.ps1`（GitHub REST API）或拷源码包去 Linux 发起；远端 main 含 API 推送提交，禁止强推。`bin/`、`dist/`、`release/`、`TimeDot/bin/` 等为构建/发布产物，`obj/` 勿改。
