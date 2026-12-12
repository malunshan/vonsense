# AGENTS.md — VonSense 代码审查工具开发指南

本文件面向在 `VonSense` 仓库中协作的 AI Agent 与开发者，概括项目架构、构建测试命令、核心约束与常见避坑点。

---

## 1. 项目定位与技术栈

- **项目名称**：VonSense（跨平台、非 Web 的原生桌面 Git 代码审查软件）
- **运行时与语言**：`.NET 9`（`net9.0`、`Nullable=enable`、`ImplicitUsings=enable`、`LangVersion=latest`，配置见 `Directory.Build.props`）
- **GUI 技术栈**：`Avalonia 11.3.0` + `Avalonia.Themes.Fluent` + `Avalonia.AvaloniaEdit 11.3.0` + `AvaloniaEdit.TextMate 11.3.0`
- **其他核心依赖**（由 `Directory.Packages.props` 集中管理版本）：
  - MVVM：`CommunityToolkit.Mvvm 8.4.0`
  - 文本差异：`DiffPlex 1.7.2`
  - 本地存储：`Microsoft.Data.Sqlite 9.0.4`（WAL 模式跨平台存储）
  - 多语言符号解析：`TreeSitter.DotNet 1.3.0`
  - 测试框架：`xunit 2.9.3`、`Microsoft.NET.Test.Sdk 17.13.0`、`xunit.runner.visualstudio 3.0.2`

---

## 2. 解决方案分层与依赖边界

`VonSense.sln` 包含以下 6 个项目，严格遵循单向依赖（下层不引用上层）：

| 项目 | 路径 | 职责说明 |
| :--- | :--- | :--- |
| **VonSense.Core** | `src/VonSense.Core/` | 领域模型（`ReviewTarget` 体系：`WorkingTreeTarget` / `SingleCommitTarget` / `CommitRangeTarget` / `BranchCompareTarget` / `StashTarget`；`BlameModels` / `CommitModels` / `DiffModels` / `KeybindingModels` / `NavigationModels` / `ReviewModels`）、核心接口（`IGitService` / `IAppStorage` / `IKeybindingService` / `ISymbolService`）及无 UI 依赖纯辅助类（`ColorContrastHelper` / `IdentifierExtractor` / `DiffSelectionHelper`）。 |
| **VonSense.Git** | `src/VonSense.Git/` | Git CLI 封装与流式解析：`GitProcessRunner`、`Parsers/`（`GitStatusParser` / `GitDiffParser` / `GitLogParser` / `GitBlameParser`）、`GitService`（工作区暂存/Hunk Patch/Commit、单提交与多提交区间聚合、3-dot/2-dot 分支对比与 `git switch`、含 `^3` 未跟踪树的 Stash 生命周期、Submodule 摘要、Blame `previous` 父提交追溯、`git grep` 全仓库字面量快搜）以及 300ms 防抖 `RepoFileWatcher`。 |
| **VonSense.Storage** | `src/VonSense.Storage/` | 本地跨平台持久化：`AppPaths`、`SqliteStorage`（`recent_repos`、`app_settings` 含 `diff_color_palette` 与 `lsp_settings`、`file_review_states`、`review_comments`）、`KeybindingStore` 与 `ReviewExporter`（Markdown 审查报告 & AI 修复 Prompt）。 |
| **VonSense.Intelligence** | `src/VonSense.Intelligence/` | 代码智能与符号跳转：`TreeSitterSymbolExtractor`（支持 C/C++ 含 C++20 `.cppm`/`.ixx`/`.ccm`/`.cxxm`/`.mpp` 模块、C#、Python、TypeScript/JavaScript）、`TreeSitterSymbolService`、`Lsp/LspJsonRpcClient`（基于 stdio 的严格 UTF-8 字节长 `Content-Length` 客户端）、`HybridSymbolService`（工作区模式 2.5s 超时优先本地 LSP，超时/不可用/历史视图自动无缝降级至 Tree-sitter）与 `NullSymbolService`。 |
| **VonSense.App** | `src/VonSense.App/` | Avalonia 桌面 UI：多仓库 CLI 入口 `Program.cs`、`App.axaml(.cs)`、`Views/`（`MainWindow` / `SettingsWindow` / `ReviewCommentDialog`）、`Controls/`（`DiffViewerControl` / `DiffDisplayModels` / `SourceViewerControl` / `BlameViewerControl` / `QuickOpenOverlay` / `KeyGestureRecorder`）、`ViewModels/`、`Services/`（`KeybindingRouter` / `SyntaxHighlightService`）与 `Styles/VonSenseTheme.axaml`。 |
| **VonSense.Tests** | `tests/VonSense.Tests/` | xUnit 单元测试与真实 Git / SQLite / LSP 管道集成测试。**不引用 `VonSense.App`**；任何需要单元测试覆盖的纯计算逻辑（如颜色对比度、Diff 选区裁剪、标识符提取）须沉淀在 `VonSense.Core/Helpers/` 中。 |

---

## 3. 常用构建、运行与测试命令

> Windows/受限环境提示：构建时建议附加 `--disable-build-servers -m:1` 避免 MSBuild 服务器命名管道或并发锁冲突。

- **编译全解决方案**：
  ```powershell
  dotnet build VonSense.sln --no-restore --disable-build-servers -m:1
  ```
  *(首次克隆或修改 `Directory.Packages.props` / `.csproj` 依赖后去掉 `--no-restore`。若用户正打开 `VonSense.App.exe`，最终复制 `apphost.exe` 时会因文件占用失败，需先关闭应用窗口再重编译。)*

- **运行桌面应用**：
  ```powershell
  dotnet run --project src/VonSense.App
  # 或启动时直接打开一个或多个本地 Git 仓库标签页：
  dotnet run --project src/VonSense.App -- <仓库路径1> <仓库路径2>
  ```

- **执行全部自动化测试**：
  ```powershell
  dotnet test VonSense.sln --no-build --disable-build-servers -m:1 --verbosity normal
  ```
  *(若运行中的 `VonSense.App.exe` 占用输出目录导致 `VonSense.sln` 编译受阻，可单独验证后端与核心测试项目：)*
  ```powershell
  dotnet test tests/VonSense.Tests/VonSense.Tests.csproj --disable-build-servers -m:1 --verbosity normal
  ```

---

## 4. 关键开发规范与已知避坑点

1. **Avalonia 编译绑定与主题继承**：
   - `VonSense.App.csproj` 开启了 `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`；所有 Window/UserControl 与 `DataTemplate` 必须显式声明 `x:DataType`。
   - 自定义控件若继承内置可主题化控件（如 `SyntaxCodeBlock : SelectableTextBlock`），**必须重写 `StyleKeyOverride`**（例如 `protected override Type StyleKeyOverride => typeof(SelectableTextBlock);`），否则 `FluentTheme` 无法匹配基础 `ControlTheme`（会导致 `SelectionBrush` 为 `null` 等问题）；重写 `StyleKeyOverride` 后，样式选择器须匹配 `StyleKey`（例如 `SelectableTextBlock.diff-code`），而不能用子类类型选择器。
2. **Diff 视图选区与交互约定**：
   - Diff 页的文本选择由 `DiffViewerControl` + `DiffSelectionHelper` 统一托管，支持单行拖选、跨多行拖拽、`Split` 分栏锁定、双击选词、三击选整行、`ContainerPrepared` 虚拟化行复用同步、`Ctrl+C` 与右键保留选区，并在 `SyntaxCodeBlock.RenderTextLayout` 中于 `base.RenderTextLayout` 之前绘制已排除选区区间的 `WordSpans` 背景，避免词级差异高亮遮挡蓝色选区。
   - **不要**在 `DiffList` 上开启双击跳源码（双击代码区固定用于选词，跳转源码通过右键菜单「跳转到完整源码（对应行）」/「跳到左侧（旧版）源码行」或快捷键完成）。
   - 修改词级或行级配色时须经过 `ColorContrastHelper` 检查对比度，保证亮/暗主题文本可读。
3. **Git 命令调用与解析规范**：
   - 凡涉及文件路径与提交统计的 Git 输出，优先使用 `-z`（NUL 分隔）与 `ArgumentList`，禁止字符串拼接命令行，避免空格、中文路径、引号与 `->`/`()` 字符截断或注入。
   - 根提交与空基准对比统一使用 `GitService.EmptyTreeHash`；解析 `StashTarget` 时须额外检测 `<stashRef>^3`（`git stash push -u` 产生的未跟踪文件提交树）；解析 Blame 时从 `--porcelain` 提取 `previous <sha> <path>` 以支持跨重命名 Re-blame Parent。
4. **LSP Stdio 通信规范**：
   - `LspJsonRpcClient` 读取服务器 `stdout` **严禁**使用按字符缓冲的 `StreamReader`（多字节 UTF-8 字符如中文注释会导致字节计数错位）；必须逐字节读取 ASCII 头部至 `\r\n\r\n`，按 `Content-Length` 使用 `ReadExactlyAsync` 精确读取字节数组后再以 UTF-8 解码，并同时兼容 `Location` 与 `LocationLink`。
5. **SQLite 与代码修改约定**：
   - `SqliteStorage` 使用 WAL 模式与幂等迁移，新增配置项（如 `diff_color_palette`、`lsp_settings`）须兼容旧库缺省读取。
   - 尽量将新增逻辑代码置于既有逻辑后方，并在每次修改后完成编译（目标 0 警告、0 错误）与自动化测试验证。
