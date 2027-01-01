# AGENTS.md — VonSense 代码审查工具开发指南

本文件面向在 `VonSense` 仓库中协作的 AI Agent 与开发者，概括项目架构、构建测试命令、核心约束与常见避坑点。

---

## 1. 项目定位与技术栈

- **项目名称**：VonSense（跨平台、非 Web 的原生桌面 Git 代码审查软件）
- **运行时与语言**：`.NET 10`（`net10.0`、`Nullable=enable`、`ImplicitUsings=enable`、`LangVersion=latest`，配置见 `Directory.Build.props`）
- **GUI 技术栈**：`Avalonia 12.2.2` + `Avalonia.Themes.Fluent` + `Avalonia.AvaloniaEdit 12.0.0` + `AvaloniaEdit.TextMate 12.0.0`
- **其他核心依赖**（由 `Directory.Packages.props` 集中管理版本）：
  - MVVM：`CommunityToolkit.Mvvm 8.4.0`
  - 文本差异：`DiffPlex 1.7.2`
  - 本地存储：`Microsoft.Data.Sqlite 10.0.16`（WAL 模式跨平台存储）
  - 多语言符号解析：`VonSense.TreeSitter`
  - 测试框架：`xunit 2.9.3`、`Microsoft.NET.Test.Sdk 18.7.1`、`xunit.runner.visualstudio 3.0.2`

---

## 2. 解决方案分层与依赖边界

`VonSense.sln` 包含 8 个项目。`Git` 和 `Storage` 只引用 `Core` 项目，`Intelligence` 引用 `Core`、`Git` 和 `TreeSitter`。`App` 与 `Tests` 分别引用 `Core`、`Git`、`Storage` 和 `Intelligence`，彼此独立。`MemoryProbe` 引用 `App`。

| 项目 | 路径 | 职责说明 |
| :--- | :--- | :--- |
| **VonSense.Core** | `src/VonSense.Core/` | 领域模型（`ReviewTarget` 体系：`WorkingTreeTarget` / `SingleCommitTarget` / `CommitRangeTarget` / `BranchCompareTarget` / `StashTarget`）、核心接口（`IGitService` / `IAppStorage` / `IKeybindingService` / `ISymbolService`）、`Localization/AppLocalization.cs` 与 `Resources/` 双语资源，以及无 UI 依赖的 `Helpers/`（含 `WindowBoundsHelper`）。 |
| **VonSense.Git** | `src/VonSense.Git/` | Git CLI 封装与流式解析：`GitProcessRunner`、`Parsers/`（`GitStatusParser` / `GitDiffParser` / `GitLogParser` / `GitBlameParser`）、`GitService`（工作区暂存/Hunk Patch/Commit、单提交与多提交区间聚合、3-dot/2-dot 分支对比与 `git switch`、含 `^3` 未跟踪树的 Stash 生命周期、Submodule 摘要、Blame `previous` 父提交追溯、`git grep` 全仓库字面量快搜）以及 300ms 防抖 `RepoFileWatcher`。 |
| **VonSense.Storage** | `src/VonSense.Storage/` | 本地跨平台持久化：`AppPaths`、`SqliteStorage`（`recent_repos`、`app_settings`、`file_review_states`、`review_comments`）、`KeybindingStore`、`StorageJsonContext` 与 `ReviewExporter`（Markdown 审查报告与 AI 修复 Prompt）。 |
| **VonSense.TreeSitter** | `src/VonSense.TreeSitter/` | 只读 UTF-16 / UTF-8 API。运行库和 16 套语法合编到一个原生共享库。 |
| **VonSense.Intelligence** | `src/VonSense.Intelligence/` | 代码智能与符号跳转：`TreeSitterSymbolExtractor`（C、C++ 含 C++20 模块、C#、Python、JavaScript、TypeScript、TSX）、`TreeSitterSymbolService`、`Lsp/LspJsonRpcClient`、`HybridSymbolService`（工作区启用 LSP 时优先使用本地服务器，超时 2.5 秒、不可用或查看历史时回退到 Tree-sitter）与 `NullSymbolService`。 |
| **VonSense.App** | `src/VonSense.App/` | Avalonia 桌面 UI：`Program.cs`（多仓库启动、CJK 字体回退）、`App.axaml(.cs)`、`Views/`、`Controls/`（Diff、源码、注解、快搜与快捷键录制）、`ViewModels/`、`Services/`（`KeybindingRouter` / `SyntaxHighlightService` / `WindowSizingService`）、`Localization/TrExtension.cs` 与 `Styles/`。 |
| **VonSense.Tests** | `tests/VonSense.Tests/` | xUnit 单元测试与真实 Git / SQLite / LSP 管道集成测试。**不引用 `VonSense.App`**；任何需要单元测试覆盖的纯计算逻辑（如颜色对比度、Diff 选区裁剪、标识符提取）须沉淀在 `VonSense.Core/Helpers/` 中。 |
| **VonSense.MemoryProbe** | `tools/VonSense.MemoryProbe/` | Git 分配量和桌面仓库切换内存基准。修改工作区或查看器控件名称时同步检查 `Program.cs`，并运行 `dotnet run --project tools/VonSense.MemoryProbe -c Release -- --desktop` 验证运行时控件查找。 |

---

## 3. 构建、运行、测试与发布

> Windows/受限环境提示：构建时建议附加 `--disable-build-servers -m:1` 避免 MSBuild 服务器命名管道或并发锁冲突。

- 首次克隆后执行 `git submodule update --init --recursive`。Windows 需 PowerShell 7.2+、VS 2022 C++ 工具和 Windows SDK，Linux / macOS 需 Bash、Clang 和平台开发工具。仅在目标架构上构建。
- **编译全解决方案**：
  ```powershell
  dotnet build VonSense.sln --no-restore --disable-build-servers -m:1
  ```
  *(首次克隆或修改 `Directory.Packages.props` / `.csproj` 依赖后去掉 `--no-restore`。若用户正打开 `VonSense.exe`，最终复制 `apphost.exe` 时会因文件占用失败，需先关闭应用窗口再重编译。)*

- **运行桌面应用**：
  ```powershell
  dotnet run --project src/VonSense.App
  # 打开当前仓库。要同时打开多个仓库，在后面追加用引号包裹的仓库路径。
  dotnet run --project src/VonSense.App -- "$PWD"
  ```

- **执行全部自动化测试**：
  ```powershell
  dotnet test VonSense.sln --no-build --disable-build-servers -m:1 --verbosity normal
  ```
  *(若运行中的 `VonSense.exe` 占用输出目录导致 `VonSense.sln` 编译受阻，可单独验证后端与核心测试项目：)*
  ```powershell
  dotnet test tests/VonSense.Tests/VonSense.Tests.csproj --disable-build-servers -m:1 --verbosity normal
  ```
  若 VSTest 在发现用例前报告无法连接 `testhost`，先检查运行环境是否允许本机进程通信。可在获准的环境中重跑同一命令。连接超时表示测试未能启动。

### Native AOT 发布

日常开发使用上面的构建和运行命令。发布时，在目标系统选用 `src/VonSense.App/Properties/PublishProfiles/` 中对应的配置。以下示例从仓库根目录发布并验证 Windows x64 版本。

```powershell
dotnet publish src/VonSense.App -c Release -p:PublishProfile=WinX64 --disable-build-servers -m:1
if ($LASTEXITCODE -ne 0) { throw "Native AOT 发布失败" }
$process = Start-Process -FilePath .\bin\publish\win-x64\VonSense.exe -ArgumentList '--verify-native' -WindowStyle Hidden -Wait -PassThru
if ($process.ExitCode -ne 0) { throw "原生依赖检查失败，退出码 $($process.ExitCode)" }
```

- 仅发布配置定义 `VONSENSE_NATIVE_AOT`。`--verify-native` 必须作为发布程序的唯一参数传入，才会在无窗口模式下检查 SQLite、Skia、HarfBuzz、TextMate 和 16 种 Tree-sitter 语法。普通 `dotnet run` 会把它当作仓库路径。
- 各平台工具链、配置名与输出路径见 [README 发布说明](README.md#发布-native-aot)。手动触发 [Native AOT 工作流](.github/workflows/native-aot.yml) 时填写已有标签，Windows、Linux 和 macOS 的 x64 与 ARM64 全部构建、验证和打包成功后自动发布 GitHub Release。仅发布作业拥有写权限。
- 推送到 `main`（仅修改 `*.md` 或根目录 `LICENSE` 时除外）或手动触发 [Build Check](.github/workflows/build-check.yml) 时，工作流调用[共享矩阵](.github/workflows/native-aot-matrix.yml)，在六个平台编译 Release 解决方案和 Native AOT 应用并校验原生依赖，不打包、不上传产物、不发版。

---

## 4. 关键开发规范与已知避坑点

1. **Avalonia 编译绑定与主题继承**：
   - `VonSense.App.csproj` 默认启用编译绑定（`AvaloniaUseCompiledBindingsByDefault=true`）。按项目约定，所有 `Window`、`UserControl` 与 `DataTemplate` 必须显式声明 `x:DataType`。
   - 部分现有视图尚未声明 `x:DataType`。`DiffViewerControl.axaml` 中的行模板使用 `DataTemplate.DataType` 匹配不同的行模型，补充 `x:DataType` 时须保留这些匹配条件。
   - 自定义控件若继承内置可主题化控件（如 `SyntaxCodeBlock : SelectableTextBlock`），**必须重写 `StyleKeyOverride`**（例如 `protected override Type StyleKeyOverride => typeof(SelectableTextBlock);`），否则 `FluentTheme` 无法匹配基础 `ControlTheme`（会导致 `SelectionBrush` 为 `null` 等问题）；重写 `StyleKeyOverride` 后，样式选择器须匹配 `StyleKey`（例如 `SelectableTextBlock.diff-code`），而不能用子类类型选择器。
   - `Styles/VonSenseTheme.axaml` 定义亮暗主题资源，`Styles/VonSenseControls.axaml` 定义通用控件样式。新增界面优先复用现有样式类，使用 `DynamicResource` 引用随主题切换的颜色。
2. **Diff 视图选区与交互约定**：
   - `DiffViewerControl` 与 `DiffSelectionHelper` 统一管理单行和跨行拖选、`Split` 分栏锁定、双击选词、三击选整行、`ContainerPrepared` 虚拟化行复用同步、复制（`Ctrl+C`，macOS 为 `Cmd+C`）与右键保留选区。
   - `SyntaxCodeBlock.RenderTextLayout` 先用 `DiffSelectionHelper.ExcludeSelectionFromWordSpans` 排除选区，再绘制剩余词级差异背景，最后调用 `base.RenderTextLayout`。选区背景由主题资源 `DiffSelectionBg` 控制。
   - **不要**在 `DiffList` 上开启双击跳源码（双击代码区固定用于选词，跳转源码通过右键菜单「跳转到完整源码（对应行）」/「跳到左侧（旧版）源码行」或快捷键完成）。
   - 修改词级或行级配色时须经过 `ColorContrastHelper` 检查对比度，保证亮/暗主题文本可读。
3. **Git 命令调用与解析规范**：
   - 凡涉及文件路径与提交统计的 Git 输出，优先使用 `-z`（NUL 分隔）与 `ArgumentList`，禁止字符串拼接命令行，避免空格、中文路径、引号与 `->`/`()` 字符截断或注入。
   - 根提交与空基准对比统一使用 `GitService.EmptyTreeHash`；解析 `StashTarget` 时须额外检测 `<stashRef>^3`（`git stash push -u` 产生的未跟踪文件提交树）；解析 Blame 时从 `--porcelain` 提取 `previous <sha> <path>` 以支持跨重命名 Re-blame Parent。
4. **LSP Stdio 通信规范**：
   - `LspJsonRpcClient` 读取服务器 `stdout` **严禁**使用按字符缓冲的 `StreamReader`（多字节 UTF-8 字符如中文注释会导致字节计数错位）；必须逐字节读取 ASCII 头部至 `\r\n\r\n`，按 `Content-Length` 使用 `ReadExactlyAsync` 精确读取字节数组后再以 UTF-8 解码，并同时兼容 `Location` 与 `LocationLink`。
   - 应用发送请求和通知时使用 `JsonNode` 重载（如 `JsonObject` 参数），由 `Utf8JsonWriter` 写入消息体。`object` 重载依赖反射，不适用于 Native AOT。
5. **SQLite 与代码修改约定**：
   - `SqliteStorage` 使用 WAL 模式与幂等迁移。`app_settings` 保存 `diff_color_palette`、`lsp_settings`、`language` 和 `window_bounds` 等配置。新增配置须兼容缺键的旧库。新增 JSON 持久化类型时，在 `StorageJsonContext` 注册并使用源生成的类型信息。
   - 尽量将新增逻辑代码置于既有逻辑后方，并在每次修改后完成编译（目标 0 警告、0 错误）与自动化测试验证。
6. **中英文热切换**：
   - 同步更新 `src/VonSense.Core/Resources/Strings.resx`（默认英文）与 `Strings.zh-CN.resx`，保持键名和格式占位符编号一致，译文非空。`LocalizationTests` 会校验这些约束和常用术语（如 Stash「储藏」、Blame「注解」、Amend「修正」）。
   - XAML 使用 `{loc:Tr 资源键}`，C# 使用 `AppLocalization.GetString` 或 `Format`。手动订阅 `LanguageChanged` 的控件和视图模型要在脱离视图或释放时退订。仅翻译显示文本，保持 `ReviewTarget.TargetKey`、命令 ID 和存储键稳定。
   - 默认跟随系统，中文环境映射到 `zh-CN`，其他环境回退到 `en-US`。通过 `AppLocalization.SetLanguage` 切换语言，保持进程的 `CurrentUICulture` 和 `DefaultThreadCurrentUICulture` 不变。
7. **高 DPI 与多屏布局**：
   - `WindowSizingService` 读取屏幕工作区并应用弹窗布局，`WindowBoundsHelper` 负责窗口定位、侧栏限宽与批注抽屉布局。保存和恢复 `WindowBoundsState` 时，位置使用物理像素，宽高使用逻辑单位。修改相关计算时同步检查 `WindowBoundsHelperTests`。
   - 修改一体化标题栏时，保留 `MainWindow.SyncWindowChromeInsets` 为系统按钮预留的空间。拖动和双击最大化逻辑要避开按钮、输入框与下拉框。
8. **原生依赖与语法扩展**：
   - `NativeAot.targets` 按目标 RID 筛选原生库并校验它们与主程序同目录。Windows 和 Linux 分发完整发布目录（压缩包顶层为 `VonSense/`），macOS 分发完整的 `VonSense.app`，库位于 `Contents/MacOS/`。新版不再释放缓存，退出所有旧版实例后可按需手动删除本地应用数据目录下的旧 `VonSense/native`。
   - `native/tree-sitter/Native.targets` 按配置和 RID 缓存 `libtree-sitter-bundle`，通过单个 None 项平铺到输出目录。更新语法时同步维护 gitlink、`THIRD_PARTY_NOTICES.md`、`sources.txt`、三份导出表、托管导入、枚举、测试和 `NativeDependencies.Verify()`。业务符号和信号分析仍只开放原 7 种语言。`native-aot.yml` 调用 `native-aot-matrix.yml` 在 6 个平台先执行 `VonSenseTreeSitterTests` 绑定单测，再编译 Native AOT 应用、用 `--verify-native` 检查发布产物并打包上传，最后由 `release` 作业发布。
