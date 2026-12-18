# Fleck 模型语义验收

## 从 devtools 仓库运行

使用配套 Core SDK。以下示例中的 out/semantic/sdk 是本次隔离构建的本地目录。干净检出时换成配套 SDK 的绝对路径。组件生成器按 Roslyn 5.0 构建，使用 .NET SDK 10.0.1xx。

```powershell
$sdk = (Resolve-Path out/semantic/sdk).Path
$server = 'out/semantic/server/Sunfleck.Development.dll'
dotnet build tools/development/Sunfleck.Development.csproj -c Release "-p:SunfleckSdkRoot=$sdk" -o out/semantic/server
dotnet build tests/csharp/Sunfleck.Tests.csproj -c Release "-p:SunfleckSdkRoot=$sdk" -o out/semantic/round1/tests
$env:SUNFLECK_IDENTITY_TESTS = (Resolve-Path out/semantic/round1/tests/Sunfleck.Tests.dll).Path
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
$env:SUNFLECK_EXPECT_CLANG='C:/Program Files/LLVM/bin/libclang.dll'
./tests/development/vscode-symbols.ps1 -Workspace ../../WslcDesktop/WslcDesktop.code-workspace -Extension out/semantic/round1/Sunfleck-VSCode-win-x64.vsix
./tests/development/vscode-symbols.ps1 -Nested -Extension out/semantic/round1/Sunfleck-VSCode-win-x64.vsix
```

命名空间测试的第二个参数启用 MSVC 编译检查，需在开发者终端运行。省略第二个参数可在非 Windows 主机验证 fleckc 与源码映射。model-resource.cpp 使用 Core 内部头文件和静态库，验证二进制往返、长度边界与普通绑定名限制。clang-symbols.js 最后一个参数指向含 core 和 samples 的工作区，省略时只检查独立 C++ 夹具。实际编辑器脚本会将 VSIX 解包至独立目录并以开发扩展加载，要求已有 Microsoft C/C++ 扩展，不向用户配置安装 VSIX。

使用已配置 .NET 和 VS Code 的 Linux 桌面终端运行 Ubuntu 验收。脚本解压 VSIX 并用隔离配置加载实际包内容。

```bash
bash tests/development/linux-symbols.sh out/semantic/Sunfleck-VSCode-linux-x64.vsix
```

## 协议

初始化选项 symbolBridge.version 为 1。capabilities 是 type、members、definition、typeDefinition、hover 的子集。没有协商时不会收到反向请求。sunfleck/querySymbols 带 version、project、queries。每个查询含 kind、name 及可选的 owner、source。源码位置用一基行列和 UTF-16 列，LSP 位置仍为零基。返回 generation 与按原顺序排列的 results，每项含 symbols、complete、origin、reason。调用 sunfleck/status 可查看实际运行版本、库路径和索引状态。

## 2026-12-17 Windows 结果

| 验证 | 结果 |
| --- | --- |
| 还未安装 LLVM 时的 VS Code 1.151.0 和 Microsoft C/C++ 1.35.6 | 当时页面 81/81，模型与命令均定位到真实头文件。基线名称保存在 vscode-host/desktop-commands.json |
| LLVM 23.1.4 与最终 Windows VSIX 解包内容 | 新页面 83/83，含原来全部命令。首次打开至 Model 定位 10976 ms，再次查询 2 ms，从开始到全部定义查询结束 11774 ms。补全覆盖所有命令，悬停及 CornerMode 通过 |
| 原生资源和代码生成 | 25 组命名空间向量、9 组 XML/资源快照、16 组非法输入、正确与错误 C++ 类型、资源往返和边界通过 |
| 语言服务 | 双向请求、取消和迟到响应、旧客户端、运行时覆盖与断开、损坏的动态库、C# 继承与 partial、局部路径、只读诊断、重新索引通过。第一轮 Windows 包内 DLL 的 C# 模拟保存刷新耗时 1389–1413 ms |
| Clang 工作进程 | C++ 多继承、覆盖、访问性和命令模式，counter 的 C 注册、C++ 属性与异步命令通过 |
| 真实 C# counter 工程 | 通过模型和 5 个属性、命令的定义跳转，工程状态为 Roslyn ready |
| VS Code 嵌套 C++ 路径 | 限定类型与 cli.log.append 逐段跳转通过，append 定位到 Desktop.cpp。补全、悬停以及保存重命名后的刷新通过，夹具实测刷新 522 ms，25 组命名空间编辑及等价别名跳转通过 |
| Visual Studio | 独立 DTE 18.0 通过 VCCodeModel 查找 Desktop、枚举 Count 和 Run，并分别定位 Desktop.h 声明与 Desktop.cpp:2 实现。切换至 CMake Open Folder 后没有项目 CodeModel。VSIX 已构建并通过包内容检查，包内扩展仍需在 Visual Studio 实验宿主中验收 |
| 最终 Windows VS Code VSIX | 实际运行 vscode+libclang，83/83。首次定位 13531 ms，缓存查询 9 ms，全部定义结束 14464 ms |
| UbuntuDesktop Linux x64 | Ubuntu 26.04.1、VS Code 1.151.0。12 组 fleckc 用例、现代及旧客户端 LSP 回归、解包宿主的 C# Model 与属性 F12、补全、悬停和诊断全部通过。原生库独立构建用于编辑器服务，关闭了 X11 渲染集成 |

## 验证边界

- C++ 使用已有文档符号构造候选。宏、模板、复杂继承、动态注册和分散于其他翻译单元的实现可能不完整。Clang 在找到目标类型后停止继续搜索翻译单元。没有编辑器时可能只得到声明。C 注册需要静态可识别的句柄和调用关系。
- WslcDesktop 保留一条说明动态注册不确定性的 model_uncertain。复杂模板上下文与跨翻译单元查找仍有降级路径。Windows 真实项目的业务文件保持原样，保存后刷新以独立夹具验证。
- UbuntuDesktop 已验证编辑器服务的 Linux x64 包。发布版使用 release-editors.yml 的 ubuntu-24.04 矩阵和配套 Core SDK。macOS ARM64 按本次范围跳过本机验证，保留 macos-15 交付矩阵。Visual Studio 包内扩展，以及各平台标准安装路径的验收仍待进行。
