# Fleck 模型语义验收

## 从 devtools 仓库运行

使用配套 Core SDK。以下示例引用本地验收使用的 SDK 和 VSIX，干净检出时换成实际路径。组件生成器按 Roslyn 5.0 构建，使用 .NET SDK 10.0.1xx。

```powershell
$sdk = (Resolve-Path out/semantic/round5/sdk).Path
$server = 'out/semantic/server/Sunfleck.Development.dll'
dotnet build tools/development/Sunfleck.Development.csproj -c Release "-p:SunfleckSdkRoot=$sdk" -o out/semantic/server
dotnet build tests/csharp/Sunfleck.Tests.csproj -c Release "-p:SunfleckSdkRoot=$sdk" -o out/semantic/tests
$env:SUNFLECK_IDENTITY_TESTS = (Resolve-Path out/semantic/tests/Sunfleck.Tests.dll).Path
node tests/development/model-namespaces.js "$sdk/bin/fleckc.exe" "$sdk/include"
Remove-Item Env:SUNFLECK_IDENTITY_TESTS
node tests/development/lsp-smoke.js $server
node tests/development/inspector-client.js $server
$env:SUNFLECK_LEGACY='1'
node tests/development/lsp-smoke.js $server
Remove-Item Env:SUNFLECK_LEGACY
$env:SUNFLECK_REQUIRE_MSBUILD='1'
$env:SUNFLECK_BROKEN_CLANG='1'
node tests/development/lsp-smoke.js $server
Remove-Item Env:SUNFLECK_BROKEN_CLANG
node tests/development/clang-symbols.js $server 'C:/Program Files/LLVM/bin/libclang.dll' ..
$env:SUNFLECK_TEST_CLANG='C:/Program Files/LLVM/bin/libclang.dll'
node tests/development/lsp-smoke.js $server
Remove-Item Env:SUNFLECK_TEST_CLANG
$env:SUNFLECK_EXPECT_CLANG='C:/Program Files/LLVM/bin/libclang.dll'
$vsix = 'out/semantic/round5/Sunfleck-VSCode-win-x64.vsix'
./tests/development/vscode-symbols.ps1 -MultiProject -Extension $vsix
./tests/development/vscode-symbols.ps1 -Installed -Workspace ../../WslcDesktop/WslcDesktop.code-workspace -Extension $vsix
./tests/development/vscode-symbols.ps1 -Installed -Nested -Extension $vsix
```

命名空间测试的第二个参数启用 MSVC 编译检查，需在开发者终端运行。省略第二个参数可在非 Windows 主机验证 fleckc 与源码映射。`model-resource.cpp` 使用 Core 内部头文件和静态库，验证二进制往返、长度边界与普通绑定名限制。`clang-symbols.js` 最后一个参数指向含 core 和 samples 的工作区，省略时只检查独立 C++ 夹具。VS Code 验收需要已有 Microsoft C/C++ 扩展，默认以开发扩展加载解包内容，`-Installed` 使用 CLI 安装到隔离目录。

使用已配置 .NET 和 VS Code 的 Linux 桌面终端运行 Ubuntu 验收。脚本解压 VSIX 并用隔离配置加载实际包内容。

```bash
bash tests/development/linux-symbols.sh out/semantic/Sunfleck-VSCode-linux-x64.vsix
```

## Visual Studio 实验宿主

从 devtools 根目录使用 Windows PowerShell 5.1 的 STA 模式执行 DTE 验收。`prepare-visualstudio.ps1` 仅向 `SunfleckAcceptance` 独立配置解包 VSIX。首次运行省略 `-SkipConfiguration`，后续替换前先关闭该实验宿主。将返回的 PID 代入以下命令。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests/development/prepare-visualstudio.ps1 -Package out/semantic/round5/Sunfleck-Visual-Studio-win-x64.vsix -DiscoverModels
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tests/development/visualstudio-semantics.ps1 -ProcessId <PID> -Mode vc -ReportName vc.json
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tests/development/visualstudio-semantics.ps1 -ProcessId <PID> -Mode folder -ExpectUnavailable -ReportName folder-untrusted.json
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tests/development/visualstudio-semantics.ps1 -ProcessId <PID> -Mode folder -TrustFixture -ReportName folder-clang.json
```

夹具生成在 `out/semantic/vs-semantics`，包括普通 VC 工程、CMake 工程和编译数据库。断言限定名模型、字段、命令的文件及行号，并检查实际补全文本和包内服务哈希。`-TrustFixture` 仅在测试期间将生成的夹具加入用户信任配置，`finally` 恢复原值。`-LibclangPath <绝对路径>` 同样临时设置用户级显式库路径，可用不存在的路径或内容无效的 DLL 验证降级。不要并行运行使用这些临时用户设置的测试。

现代 LSP 诊断可能不出现在 DTE 的 `ErrorItems` 集合中，报告中的空数组不代表诊断通过。需在真实窗口启用错误列表的消息筛选，核对 `model_uncertain` 和原因，并在 Fleck 成员上执行 `Edit.QuickInfo`。这部分人工或 computer-use 观察需单独记录，不能从 F12 结果推断。

Visual Studio 标准安装使用 `VSIXInstaller.exe /quiet /rootSuffix:SunfleckInstallAcceptance /instanceIds:<实例ID> <VSIX路径>`。独立配置首次初始化后启动 `devenv.exe /RootSuffix SunfleckInstallAcceptance /Log <日志路径>`，再将 PID 和 `-RootSuffix SunfleckInstallAcceptance` 传给 `visualstudio-semantics.ps1`。使用 `/Log` 时将它放在全部开关的最后。

默认 VS Code 脚本遍历 WslcDesktop 的 `src/Views`，核对原始命令名单及每个文件中的实际绑定。使用 `-CurrentPage` 可仅复测 MainWindow。

## 协议

初始化选项 symbolBridge.version 为 1。capabilities 是 type、members、definition、typeDefinition、hover 的子集。没有协商时不会收到反向请求。sunfleck/querySymbols 带 version、project、queries。每个查询含 kind、name 及可选的 owner、source。源码位置用一基行列和 UTF-16 列，LSP 位置仍为零基。返回 generation 与按原顺序排列的 results，每项含 symbols、complete、origin、reason。调用 sunfleck/status 可查看实际运行版本、库路径和索引状态。

共享服务解析模型和绑定上下文，编辑器桥接返回源码符号。服务独立处理反向响应，并丢弃过期索引代次的结果。索引完成后会刷新诊断，包含后端返回空结果或不可用的情况。定义查询才进一步查找实现。

## 验收记录

以下链接指向本地忽略目录中的报告和包，换机后可用上面的命令重新生成。

| 范围 | 已验证 |
| --- | --- |
| Core Windows x64 | 本地 `v1.0.3` ZIP 重定位后通过 8 项 C/C++ 静态与动态链接测试和 C# 托管与原生联调。25 组命名空间用例覆盖 XML、二进制资源及快照。旧 `v1.0.2` 编译器仍输出 XML 别名。[SDK 报告](../../out/semantic/round5/core-evidence/result.json) |
| Windows VS Code 标准安装 | WslcDesktop 八个页面 83/83，逐页检查补全和悬停。嵌套夹具通过逐段定义、25 组命名空间向量及保存刷新。另有无 LLVM 时的原始 81 命令基线。[WslcDesktop](../../out/semantic/host-63f35ce992f34797b03bb0805c36f5d9/results.json) · [嵌套结果](../../out/semantic/host-87d8f26900e1427cb2fdccfa02502490/results.json) · [原始命令名单](vscode-host/desktop-commands.json) |
| Windows Visual Studio 标准安装 | `1.0.4` 安装后，普通 VC 和 CMake + LLVM 均通过模型、字段、命令 F12 与补全。独立宿主另验证了库缺失和损坏时的降级原因。[安装日志](../../out/semantic/round5/vsixinstaller.log) · [VC 报告](../../out/semantic/round5/vs-semantics/vc-installed-final.json) · [CMake 报告](../../out/semantic/round5/vs-semantics/cmake-installed-final.json) · [降级界面记录](../../out/semantic/round2/ui-text-evidence.json) |
| 多工程与跨翻译单元 | VS Code 双根项目 A → B → A 共 6 次定义查询通过。LSP 回归覆盖 C++ 继承命令、同名重载及跨文件实现，以及页面保持打开时切换 C# 项目并跳转引用项目。[多根宿主报告](../../out/semantic/host-c90843722a534b32ae9ab748edaebc9d/results.json) · [LSP 回归](lsp-smoke.js) · [重载回归](clang-symbols.js) |
| Windows 发布候选 | Core 和 DevTools 工作流通过 actionlint。SDK ZIP、两个 VSIX 和实际安装的服务均有哈希记录。[SDK](../../out/semantic/round5/Sunfleck-SDK-windows-x64.zip) · [VS Code](../../out/semantic/round5/Sunfleck-VSCode-win-x64.vsix) · [Visual Studio](../../out/semantic/round5/Sunfleck-Visual-Studio-win-x64.vsix) · [SHA-256](../../out/semantic/round5/checksums.json) |
| UbuntuDesktop Linux x64 | Ubuntu 26.04.1 和 VS Code 1.151.0 通过解包启动、C# 定义跳转、补全、悬停及诊断，服务使用 Roslyn。该次编辑器包的本机库关闭了 X11 渲染集成。[Linux 报告](../../out/semantic/ubuntu-vscode-results.json) |

## 验证边界

- C++ 使用已有文档符号构造候选。缺少方法实现时，libclang 在当前编译数据库中按声明位置查找对应定义。重载分别匹配。搜索受工作进程时限限制，未找到实现时保留声明位置。宏、模板、复杂继承和动态注册可能不完整。C 注册需要静态可识别的句柄和调用关系。
- 同项目 UserControl 在使用处能确定唯一模型与路径时继承上下文。跨 Window、路径冲突及动态模板上下文仍可能显示 `model_uncertain`。保存刷新使用独立夹具验证。
- Windows 已验收标准安装。Visual Studio 的复杂多工程和组件专项、Linux 与 macOS 的标准安装，以及使用配套 Core SDK 的 GitHub Actions 平台矩阵仍待验收。
