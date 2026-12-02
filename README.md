# TimeDot — 克制风格的桌面工时悬浮球

Windows 常驻表情悬浮球：快速记录「项目号 + 用户」工时，承载快捷回复、待办、截图与周报。
暖纸底面板 + 单强调色，无多余装饰；免安装、不写注册表（开机自启除外，托盘可关）。

## 功能

- **悬浮球**：无边框透明置顶小窗，SVG 表情眼环 + 低频呼吸；可拖到任意位置，点击展开环形菜单
- **边缘吸附**：拖到屏幕边缘松手吸附成 10px 小条，点击唤回；空闲 60 秒自动吸附最近边缘（托盘可关）
- **工时记录**：项目号 + 用户回车即录；行首按钮多段计时（全库同一时刻仅一条在计时，开新自动停旧）；
  标签芯片、行内备注、截图附件；搜索支持 `今天/昨天/本周` 与紧凑日期 `20260819`
- **快捷回复**：文本/图片一键复制；每条可重新编辑、换图（Ctrl+V 粘图替换）
- **待办**：回车添加（Shift+Enter 多行一次入库）；时钟钮展开截止/人员/标签附加行；
  前置依赖连线（等待/解锁分组）；截止三阶色 + 右下角到期提醒（提前量三档预设 + 自定义 1 分钟~2 周）；
  **多标签**：常驻芯片点选 + 自填（用过的自动常驻、× 可删）；关闭前必选 运维/运营/开发 分类；
  隐藏/恢复三入口 + 批量多选；完成热力图（每日/每周/累计，格点击钻取当日）；
  **周报模式**：本周完成汇总 + AI 生成周报（OpenAI 兼容接口，Endpoint/模型/Key 在设置气泡自填，不内置密钥）
- **截图**：全屏框选，粘贴进记录或待办附件
- **托盘**：双击唤出悬浮球；显示 / 空闲自动收边 / 开机自启 / 退出

## 数据格式

全部数据在 `%APPDATA%\TimeDot\`：`records.jsonl`（工时）、`todos.json`（待办）、
`quickreplies.json` + `quickreply-images/`（快捷回复）、`config.json`（配置）、`screenshots/`（附件）。

`records.jsonl` 每行：

```json
{"Id":"...","Project":"P-1001","User":"张工","Tags":["bug"],"Note":"备注","Created":"2026-08-19T23:22:53.120",
 "Sessions":[{"Start":"2026-08-19T23:23:14.352","End":"2026-08-19T23:23:18.801"}]}
```

`Sessions` 内 `End` 为 `null` 表示该段进行中；时间戳毫秒精度（兼容旧的秒级格式）。

**防丢失机制**：每次落盘走 `.tmp` → `File.Replace` 原子替换，上一版保留为 `.bak`；`records.meta.json`
记录上次成功落盘行数，启动时主文件有效行数低于基准（被外部截断/损坏）自动回退 `.bak`；解析失败的行
写入 `dropped.log` 供人工恢复。关机/注销/进程退出有落盘钩子兜住防抖窗口。

## 构建与运行

需要 .NET 8 SDK。`dotnet` 可能不在 PATH（本机为用户级安装），按实际位置取完整路径：

```powershell
# 构建整个解决方案
& "$env:USERPROFILE\.dotnet\dotnet.exe" build TimeDot.sln -c Release
# 运行（框架依赖构建产物）
TimeDot\bin\Release\net8.0-windows\TimeDot.exe
# 数据层回归测试（自研 Check 断言，非 xunit）
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project TimeDot.Tests -c Release
# 发布自包含单文件（无需目标机装 .NET）
& "$env:USERPROFILE\.dotnet\dotnet.exe" publish TimeDot\TimeDot.csproj -c Release -r win-x64 `
    --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
# 待办白盒自测正规流程：数据测试 → publish → --todo-uitest 读结果（88 项断言）
powershell -File tools\todo_uitest.ps1
```

启动坑：`bin\Release` 的 exe 是框架依赖构建，若本机 dotnet 为用户级安装（不在 apphost 默认搜索路径），
直接启动会弹「You must install .NET Desktop Runtime」模态框卡死。先设
`$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"` 再启动，或直接用 `dist` 的自包含单文件 exe。

球体前端在 `TimeDot/Web/`（磁盘优先、内嵌资源兜底）：改 Web 文件无需重编译，刷新即生效。

## 项目结构

| 路径 | 说明 |
|---|---|
| `TimeDot.Core/Models.cs` | WorkRecord / Session / AppConfig / 快捷回复模型 |
| `TimeDot.Core/RecordStore.cs` | JSONL 存储：防抖原子写、备份、损坏行容错、计时切换、搜索、标签历史 |
| `TimeDot.Core/TodoStore.cs` | 待办存储：依赖/截止色阶/人员/标签/分类/隐藏/热力/周范围 |
| `TimeDot.Core/QuickReplyStore.cs` | 快捷回复：图片 SHA1 去重、重新编辑/换图 |
| `TimeDot.Core/AiReport.cs` | 周报 prompt 组装 + OpenAI 兼容 chat/completions 调用 |
| `TimeDot/MainWindow.xaml.cs` | 窗口几何 / 拖拽 / 吸附 / 六态模式机 / 动画 / 布局不变量 / Win32 治理 |
| `TimeDot/MainWindow.vm.cs` | 行视图模型 + 全部面板事件处理 + 待办白盒自测 |
| `TimeDot/App.xaml.cs` | 单实例 Mutex、托盘、开机自启（HKCU Run）、全局异常兜底 |
| `TimeDot/TodoToast.cs` / `SnipWindow.cs` / `ShotViewer.cs` | 到期提醒弹窗 / 全屏框选截图 / 附件查看 |
| `TimeDot/Web/` | 球体前端：rings / emotions / ball / engine 四层 JS |
| `TimeDot.Tests/Program.cs` | 数据层回归测试 |
| `tools/` | 验证脚本（todo_uitest / 真实点击 / 抓图像素取证等） |

## 设计语言

表情球为 SVG 眼环 + 身体形状（25 组表情），rAF 状态机限定 30fps；宿主页面只依赖 engine SDK。
面板暖纸底（`#F7F5EF`）+ 单强调色（`#C04522`），卡片行统一浅底 + 发丝边框；克制动效，无多余装饰。

## 资源占用

吸附态实测 CPU ≈ 0.1% 单核（动画全停）；自由态全动画 ≈ 1.5%；列表每秒刷新仅在面板展开时进行；
记录列表 UI 虚拟化（VSP + Recycling），长期积累不卡；空闲周期性裁剪工作集；展开面板期间暂停球体动画。

## 设计取舍

- **点击穿透**：收起面板后窗口矩形不缩（透明区域天然穿透），球原地不动零跳动；球外空气墙用
  `WS_EX_TRANSPARENT` 轮询治理方形 hwnd 与圆球的命中差
- **误触保护**：不足 1 秒的计时段视为误触直接丢弃
- **单计时**：同一时刻只允许一条记录计时，语义干净
- **删错保护**：待办删除可 Ctrl+Z 撤销（整批亦可）
- **单实例**：`Mutex("TimeDot.Singleton")`，后启动实例静默退出
- **UI 验证走白盒自测**（`--todo-uitest` 直调真实 handler），不做注入式自动化

## 版本控制

`bin/ obj/ dist/ release/ tmp_* *.png *.log`、`tools/wv2rt/`（307MB 运行时 cab，超 GitHub 单文件上限）、
`tools/.gh_token`（推送凭证）均在 `.gitignore` 内，不入仓库。分发产物见 `release/` 下两个试用 zip
（精简包回落系统 WebView2；完整包自带 WebView2Fixed 运行时）。