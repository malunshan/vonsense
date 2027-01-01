# VonSense

**简体中文** | [English](README.en.md)

> **跨平台、无 Web 容器的原生桌面 Git 代码审查（Code Review）工具**

基于 **.NET 10** 与 **Avalonia UI 12.2.2** 构建，兼顾原生桌面响应速度与轻量体验，适用于 Windows、macOS 与 Linux。

---

## 核心特性

### 1. 完整 Git 审查工作流
- **工作区实时审查**：区分已暂存（Staged）与未暂存/未跟踪（Unstaged/Untracked）文件，支持单文件或 Hunk 级暂存、取消暂存、丢弃更改，以及内置 Commit / Amend 提交抽屉与 300ms 防抖文件监听。
- **提交历史 Log（单提交 & 多提交区间聚合）**：支持按提交信息搜索历史，点击单条提交即可审查；按住 `Ctrl` / `Shift` 多选连续提交，自动生成覆盖区间内全部提交的聚合 Diff。
- **分支对比 & 一键切分支**：顶栏提供本地分支快速切换菜单（基于 `git switch`）；侧栏支持选择任意本地/远程分支进行 **Merge-Base 三点对比（`...`）** 与 **两点直接对比（`..`）**。
- **Stash 生命周期与未跟踪文件预览**：支持保存工作区至 Stash（可选 `-u` 包含未跟踪文件）、查看 Stash 差异（含 `^3` 未跟踪提交树中的新增文件）、Apply / Pop / Drop 管理。
- **Submodule 子模块摘要与独立打开**：检测子模块提交指针变更与 `-dirty` 状态，在 Diff 顶部展示内部提交摘要横幅，并支持「在新标签页打开子模块」。
- **多仓库标签页**：支持在单个窗口中同时打开多个 Git 仓库标签页，各自独立保留侧栏模式、打开的文件标签页与导航历史；支持命令行传入多个仓库路径直接启动。

### 2. 三视图无缝切换与 Blame 深度追溯
- **仅看源码 / 源码对比（Split & Unified）/ Blame** 一键切换并自动同步当前锚点行。
- **Blame 热度条与 Re-blame Parent**：支持单击行内 Blame 信息打开对应提交 Diff；右键选择「追溯此提交之前 (Re-blame Parent)」可沿父提交链路（支持文件跨重命名追溯）层层回溯代码演变，并通过顶部面包屑随时单步返回或重置。

### 3. Diff 交互增强与护眼可定制配色
- **单行与跨多行文本选区**：支持鼠标单行拖选、跨多行拖拽与边缘滚动、`Shift+Click` 扩展选区、双击选词、三击选整行、`Split` 模式下严格锁定左栏或右栏、以及 `Ctrl+C`（macOS 为 `Cmd+C`）和右键菜单联动。
- **可定制 Diff 配色与对比度保护**：内置 **柔和护眼（默认）**、**色盲友好（蓝 / 橙）**、**高对比清晰** 预设，支持分别自定义 Dark/Light 主题的背景与词级差异 Hex 颜色并实时预览；搭配 WCAG 2.1 对比度检查与半透明选区叠层，保证词级高亮与选区下的代码清晰可读。

### 4. 代码智能跳转与全仓库快搜
- **Tree-sitter + 可选本地 LSP 混合引擎**：
  - 内置 `VonSense.TreeSitter` 跨平台解析器，原生支持 **C / C++（含 C++20 `.cppm`/`.ixx`/`.ccm`/`.cxxm`/`.mpp` 模块）**、**C#**、**Python**、**TypeScript / JavaScript**。
  - 默认在首次搜索符号或需要 Tree-sitter 跳转时建立索引。可在「代码智能 (LSP)」中启用「打开仓库时在后台建立符号索引」。索引缓存按最近使用顺序淘汰，最多保留 4 个历史版本，所有仓库共享约 64 MiB 的估算缓存预算。
  - 可在设置窗口的「代码智能 (LSP)」中按需配置本地语言服务器（如 `clangd`、`csharp-ls`、`pyright-langserver`、`typescript-language-server`）；工作区下 `F12` / `Ctrl+Click` 优先走 2.5s 超时 LSP，不可用或处于历史/对比视图时无缝降级至内置 Tree-sitter。
- **全局快搜（`Ctrl+P` / 右键全局快搜）**：支持搜文件名、`@符号名` 跳符号定义、`#关键字` 执行全仓库字面量快搜（覆盖工作区未跟踪文件与历史快照）；支持在 Diff / 源码 / Blame 三视图中选中文本右键一键全局快搜，配合 `Alt+←` / `Alt+→` 导航历史自由穿梭。

### 5. 本地离线 Review 批注与报告导出
- 使用跨平台 **SQLite（WAL 模式）** 持久化最近仓库、主题/字体/Diff配色/LSP 设置、各审查范围的文件已审查进度与行内/范围 Review 批注。
- 在 Diff 中选中文本后，可右键（含系统映射为右键的触控板二指轻点）、按 `Primary+Shift+C` 或在批注面板点击「添加批注」。弹窗会预览选中的代码。未选中文本或手动更改起止行时，批注按整行保存。
- 点击行内批注或面板中的批注可定位并高亮原选区。若代码已变化且原文不再匹配，则只定位到原行。**Markdown 审查报告** 和 **AI 修复 Prompt** 均保留批注时选中的原文。

### 6. 项目地图与审查线索
- **多语言依赖可视化**：按项目 / 模块、目录或文件等节点类型浏览依赖结构，查看循环依赖详情，从入口追踪下游链路。地图支持 C++20 Modules 分区绑定。可从地图在主窗口打开多个文件标签页，返回地图时恢复原来的缩放比例和位置。
- **审查线索与紧凑徽章**：针对 C / C++、C#、Python、JavaScript / TypeScript / TSX 分析核心依赖、入口与关键链路、决策复杂度和综合风险。项目地图、变更列表和代码标签页以紧凑徽章展示线索。可查看 Git 冲突提示，定位解析不完整的文件。手动标记的业务入口和关键节点保存在本地 SQLite 中。
- **右侧抽屉**：在「目录」中浏览项目文件，切换到「关系」查看一跳依赖，或打开「证据」查看声明。拖动左缘调整宽度，设置自动保存到本地 SQLite。「证据」面板通过紧凑的下拉菜单按并发、资源或事务风险筛选，每条线索标明所属维度。点击代码声明即可跳转到源码。

---

## 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/)（`net10.0`）
- `Git`（建议 2.23 及以上版本，以支持 `git switch`）
- 源码编译需在目标架构上进行。Windows 需 PowerShell 7.2+、Visual Studio 2022 C++ 工具和 Windows SDK，Linux 需 Clang 和 binutils，macOS 需 Xcode 命令行工具。使用发布包无需安装编译工具。

---

## 快速开始

### 编译解决方案

```powershell
git submodule update --init --recursive
dotnet build VonSense.sln --disable-build-servers -m:1
```

构建时将 Tree-sitter 和 16 套语法合编为 `libtree-sitter-bundle`，原生输入未变化时复用缓存。符号导航与信号分析支持 C、C++、C#、Python、JavaScript、TypeScript 和 TSX。解析 API 还支持 Go、Rust、Java、JSON、YAML、HTML、CSS、Bash 和 Kotlin。详见[版本和许可证](native/tree-sitter/THIRD_PARTY_NOTICES.md)。

*(若已完成首次还原，可追加 `--no-restore` 加快增量构建；Windows 下若当前已运行 `VonSense.exe`，重新编译前请先关闭应用窗口以免输出文件被占用。)*

### 运行应用

```powershell
# 启动应用（可在欢迎页选择仓库或从最近列表打开）
dotnet run --project src/VonSense.App

# 启动时直接打开一个或多个本地 Git 仓库标签页
dotnet run --project src/VonSense.App -- <仓库路径1> <仓库路径2>
```

### 发布 Native AOT

在目标系统安装 .NET 10 SDK 和对应的编译工具。建议直接在目标 CPU 架构上编译，同一系统需要跨架构编译时请参阅 [Native AOT 交叉编译说明](https://learn.microsoft.com/zh-cn/dotnet/core/deploying/native-aot/cross-compile)。

- **Windows** 需要 Visual Studio 2022 或更高版本的「使用 C++ 的桌面开发」工作负载、目标架构的 MSVC 工具和 Windows SDK。
- **Linux** 使用 glibc 版本。在 Ubuntu 上可执行 `sudo apt-get install clang binutils zlib1g-dev libfontconfig1`。运行桌面界面需要 X11 或 XWayland。
- **macOS** 需要 Xcode 命令行工具，可执行 `xcode-select --install`。发布时自动创建应用包并做本机临时签名，未使用 Developer ID 签名或公证。

在仓库根目录执行以下命令。示例为 Linux x64，其他平台按表替换 `PublishProfile` 的值。

```sh
dotnet publish src/VonSense.App -c Release -p:PublishProfile=LinuxX64 --disable-build-servers -m:1
```

| 目标平台 | PublishProfile | 发布目录或应用包 | 压缩包顶层 |
| --- | --- | --- | --- |
| Windows x64 | `WinX64` | `bin/publish/win-x64/` | `VonSense/` |
| Windows ARM64 | `WinArm64` | `bin/publish/win-arm64/` | `VonSense/` |
| Linux x64 | `LinuxX64` | `bin/publish/linux-x64/` | `VonSense/` |
| Linux ARM64 | `LinuxArm64` | `bin/publish/linux-arm64/` | `VonSense/` |
| macOS Intel | `OsxX64` | `bin/publish/osx-x64/VonSense.app` | `VonSense.app` |
| macOS Apple Silicon | `OsxArm64` | `bin/publish/osx-arm64/VonSense.app` | `VonSense.app` |

目标电脑无需安装 .NET，审查仓库仍需 Git。Windows 和 Linux 请分发完整的发布目录，解压后从 `VonSense/` 中启动程序，保留可执行文件旁的所有原生库。macOS 请保留完整的 `VonSense.app`，原生库与主程序同在 `Contents/MacOS/` 下，发布时请勿用 `-o` 覆盖输出目录。

新版不再向用户本地数据目录释放原生库。退出所有旧版实例后，可按需手动删除旧版遗留的 `VonSense/native` 缓存目录。日常 `dotnet build` 和 `dotnet run` 保留常规开发输出。

如需在目标机检查依赖，可给可执行文件传入 `--verify-native`。例如在 macOS Apple Silicon 上运行 `./bin/publish/osx-arm64/VonSense.app/Contents/MacOS/VonSense --verify-native`。该模式不打开窗口，会测试 SQLite 内存数据库、Skia 位图、HarfBuzz 文本缓冲区、语法高亮和 16 种 Tree-sitter 语法，成功时退出码为 0。

#### 通过 GitHub Actions 发布版本

1. 将版本标签推送到 GitHub。在 **Actions → Native AOT → Run workflow** 中选择使用 `main` 上的[工作流](.github/workflows/native-aot.yml)。
2. 在 `tag` 字段填写已有标签名（如 `v0.0.1`），点击 **Run workflow**。工作流会检查标签格式，去掉可选的前缀 `v` 后，版本号必须与标签所指提交中 `Directory.Build.props` 的 `<Version>` 完全一致。
3. 六个平台全部通过原生依赖自检并打包后，工作流会自动生成发布说明、创建对应标签的 GitHub Release 并上传 Windows 和 macOS 的 ZIP、Linux 的 tar.gz，共六个附件。带有 `alpha`、`beta` 或 `rc` 后缀的版本（如 `v1.0.0-rc.1`）会自动标记为预发布。

构建期间标签被移动或删除、任一平台失败或缺少产物时，工作流会停止发布。重复运行不会覆盖已发布的同版本 Release。若上传中断，请先检查 **Releases** 中是否有未完成的草稿。

#### GitHub Actions 编译检查

推送到 `main` 时，[Build Check](.github/workflows/build-check.yml) 会在 Windows、Linux 和 macOS 的 x64 与 ARM64 上编译 Release 解决方案和 Native AOT 应用，并校验原生依赖。仅修改 Markdown 文件或根目录 `LICENSE` 时跳过自动检查。也可在 Actions 页面手动运行。

Build Check 与 Native AOT 共用[六平台矩阵](.github/workflows/native-aot-matrix.yml)。Build Check 不打包、不上传产物，也不发布版本。

### 运行自动化测试

```powershell
dotnet test VonSense.sln --no-build --disable-build-servers -m:1 --verbosity normal
```

### 内存基准

在仓库根目录运行以下命令。工具使用临时 Git 仓库和独立设置目录，退出后自动清理。

```powershell
dotnet run --project tools/VonSense.MemoryProbe -c Release
dotnet run --project tools/VonSense.MemoryProbe -c Release -- --desktop
```

第一条命令预热后重复三次，测量 4 MiB 文本 Diff、32 MiB 未跟踪二进制文件和 10000 条匹配中取前 100 条的累计托管分配量。另用同一份 4 MiB 文件只改一行，对比双侧快照（`Snapshots`）和按需展开（`Deferred`）的初次预览。数值不代表峰值或常驻内存，也不包括 Git 子进程。

第二条命令需要图形桌面。它创建透明的 Avalonia 主窗口，连续五轮打开仓库、快速切换及逐一查看 12 个文件、查看源码和注解，再关闭仓库。基准检查编辑器是否按需加载、关闭后语法着色器和工作区能否释放，并记录启动及各阶段的托管堆、私有内存和工作集。每次采样前等待 800 毫秒，不额外强制 GC。请在相同系统、渲染后端和构建配置下比较。

---

## 设置与保存

通过右上角的设置按钮或 `Primary+,` 打开设置。同一主窗口会记住上次打开的分区。

- **常规** 可切换界面语言、主题和默认差异布局，也可浏览或检查 Git 路径。切换主题会保留当前文件的分栏或单栏布局。
- **Windows 渲染** 在「常规」中选择渲染偏好，保存并重启后生效。默认使用「系统默认」，也可选择 CPU 软件渲染。原生 Windows x64 另提供高性能 GPU 优先（通常为独显）和节能 GPU 优先（通常为核显）。按 Windows 排序选择可用设备，未检测到独显时可选核显。硬件初始化失败时可能直接回退到 CPU。
  - 环境变量 `VONSENSE_RENDERING_MODE` 可临时覆盖偏好。`software` / `sw` / `cpu` 强制软件渲染，`hardware` / `hw` / `gpu` / `angle` 使用默认硬件路径，`auto` 按主适配器类型决定是否使用软件渲染。`high-performance` / `high_performance` 和 `power-saving` / `power_saving` 分别优先高性能和节能 GPU，在非原生 x64 上使用系统默认。
- **编辑器与差异** 默认内置开源 **JetBrains Mono** 字体（SIL OFL 1.1，见 `src/VonSense.App/Assets/Fonts/OFL.txt`），不依赖系统预装字体；其余快捷字体预设会自动检测本机已安装的等宽字体，切换或手动输入其他系统字体时也会自动回退到内置等宽字体。可预览代码字体、字号和亮暗配色；自定义色值无效时，保存操作会定位到错误字段并保留输入。
- **快捷键** 支持按命令名、分类、命令 ID 或实际按键（如 `Ctrl+P`）搜索。可以只看已修改的绑定，重置全部后可在下次修改前撤销。
- **代码智能** 可配置各语言的 LSP 命令和参数。路径检查只查找可执行文件，不会启动 Git 或语言服务器。

语言和快捷键会立即保存。其他选项统一使用底栏的「保存全部更改」。有未保存的修改时，关闭窗口可选择「保存并关闭」「放弃更改」或「继续编辑」。

## 默认快捷键一览

所有快捷键均可在右上角 **⚙ 设置 / 快捷键** 中搜索、实时按键录制并即时生效（注：`Primary` 在 Windows/Linux 为 `Ctrl`，在 macOS 为 `Cmd`）：

| 快捷键 | 功能说明 | 所属分类 |
| :--- | :--- | :--- |
| `Primary+1` / `2` / `3` | 切换「仅看源码」 / 「源码对比」 / 「Blame」视图 | 视图切换 |
| `Primary+Shift+D` | 切换 Split 左右分栏 / Unified 单栏内联对比 | Diff 对比 |
| `Primary+Shift+W` | 切换忽略空白字符 (`-w`) | Diff 对比 |
| `Alt+↑` / `Alt+↓` | 跳转到上 / 下一个 Diff 变更块 (Hunk) | Diff 对比 |
| `Primary+G` | 从当前 Diff 行跳转到完整源码对应行 | Diff 对比 |
| `Alt+←` / `Alt+→` | 导航历史后退 / 前进 | 导航 |
| `Primary+P` | 打开全局快速搜索（文件 / `@符号` / `#全文`） | 导航 |
| `Primary+F` | 源码视图页内查找 | 代码查看 |
| `F12` 或 `Primary+Click` | 跳转到符号定义 | 代码查看 |
| `Primary+Shift+C` | 为当前行或选中范围添加 Review 批注 | 代码查看 |
| `Primary+B` | 折叠 / 展开左侧边栏 | 窗口与 Git |
| `F5` | 刷新当前仓库状态 | 窗口与 Git |
| `Primary+,` | 打开设置与快捷键窗口 | 窗口与 Git |
| `Primary+W` | 关闭当前代码标签页 | 窗口与 Git |
| `Primary+Alt+W` | 关闭其他代码标签页 | 窗口与 Git |
| `Primary+Alt+Shift+W` | 关闭全部代码标签页 | 窗口与 Git |
| `Ctrl+Tab` | 按最近使用顺序切换标签页 | 导航 |
| `Ctrl+Shift+Tab` | 反向按最近使用顺序切换标签页 | 导航 |
| `Primary+PageUp` | 上一个标签页 | 导航 |
| `Primary+PageDown` | 下一个标签页 | 导航 |
| `Primary+Shift+Enter` | 固定预览标签页 | 导航 |
| `Alt+N` | 下一个未审文件 | 导航 |
| `Primary+M` | 打开或返回项目地图 | 导航 |
| `Primary+Shift+E` | 在项目目录中定位当前文件 | 导航 |
| `Primary+Shift+R` | 切换一跳关系抽屉 | 导航 |

---

## 项目结构概览

| 项目 | 路径 | 说明 |
| :--- | :--- | :--- |
| **VonSense.Core** | `src/VonSense.Core/` | 领域模型（`ReviewTarget`、`DiffModels` 等）、服务接口与纯逻辑辅助类 |
| **VonSense.Git** | `src/VonSense.Git/` | Git CLI 进程调度、`-z` 流式解析器与防抖工作区文件监听器 |
| **VonSense.Storage** | `src/VonSense.Storage/` | SQLite WAL 持久化、快捷键配置存储与 Markdown / AI Prompt 导出器 |
| **VonSense.TreeSitter** | `src/VonSense.TreeSitter/` | 只读 UTF-16 / UTF-8 API。运行库和 16 套语法合编到一个原生共享库。 |
| **VonSense.Intelligence** | `src/VonSense.Intelligence/` | Tree-sitter 多语言符号索引、stdio LSP JSON-RPC 客户端与混合符号服务 |
| **VonSense.App** | `src/VonSense.App/` | Avalonia 12.2.2 原生桌面 UI、自定义源码/Diff/Blame 视图控件与主题样式 |
| **VonSense.Tests** | `tests/VonSense.Tests/` | xUnit 单元测试与真实 Git / SQLite / LSP 管道集成测试 |
| **VonSense.MemoryProbe** | `tools/VonSense.MemoryProbe/` | 测量 Git 操作的内存分配量和桌面端切换仓库时的内存占用 |

> 面向开发者与 AI Agent 的架构约束、构建注意事项及开发约定，请参阅 [AGENTS.md](AGENTS.md)。
