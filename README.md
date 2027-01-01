# Sunfleck DevTools

Fleck 语言服务、VS Code 和 Visual Studio 扩展。使用同平台的桌面 SDK 构建，.NET 版本为 10。

以下命令使用同一工作区的 SDK 和文档字体。单独检出 DevTools 时，请将 `$sdk` 和 `$font` 设为本机的 SDK 目录和可读的 TrueType 字体路径。

```powershell
$sdk = (Resolve-Path ../sdk/local/windows-x64).Path
dotnet build tools/development/Sunfleck.Development.csproj -c Release "-p:SunfleckSdkRoot=$sdk" -o out/devtools/tools/development
dotnet build Sunfleck.DevTools.slnx "-p:SunfleckSdkRoot=$sdk"
$font = (Resolve-Path ../docs/site/assets/fonts/NotoSansMono.ttf).Path
dotnet build tests/csharp/Sunfleck.Tests.csproj "-p:SunfleckSdkRoot=$sdk" "-p:SunfleckTestFont=$font" -o out/tests
dotnet out/tests/Sunfleck.Tests.dll --components
```

Visual Studio 通过解决方案打开，VS Code 的打包说明见 [扩展 README](editors/vscode/README.md)。[开发工具回归入口](tests/development/README.md) 中涉及源码和运行时的历史脚本可能还会用到原聚合仓库路径。

只有推送匹配的标签才会自动触发发布工作流。推送 `v*` 标签会构建 VS Code 的 Windows x64、Linux x64 和 macOS arm64 扩展，以及 Visual Studio 的 Windows x64 扩展。构建通过后，工作流会把四个 VSIX 上传到同一个 GitHub Release。`vscode-v*` 和 `visualstudio-v*` 标签分别发布对应的扩展。

补发已有标签时，在 GitHub Actions 从默认分支运行 **Publish editor extensions**，将 `release_tag` 填为已有标签，并将 `editor` 保持为 `auto`。工作流会从该标签的提交构建并上传资产。留空 `release_tag` 时可手动验证构建，生成的 VSIX 可在 Actions 中下载。

补发旧版时可在 `sdk_tag` 中指定对应的 Core 标签。macOS 运行器不可用时，可在手动运行时勾选 `cross_macos`，使用同版本的 Linux x64 和 macOS ARM64 SDK 在 Linux 上验证并打包 macOS 扩展。

DevTools 1.3.5 配套 Core SDK `v1.3.5`。标签发布默认使用这个版本，手动补发可用 `sdk_tag` 明确指定配套的 SDK。只有手动试构建且未指定 `sdk_tag` 时才读取仓库变量 `SUNFLECK_SDK_TAG`。解包后会运行 Model 命名空间测试，VS Code 打包前还会用随包语言服务验证项容器、编辑属性和反向绑定补全。私有 Core 仓库可配置只读的 `SUNFLECK_CORE_READ_TOKEN`。

发布编辑器前，先确认配套 Core Release 已提供 Windows x64、Linux x64 和 macOS ARM64 的 SDK，再以留空 `release_tag` 的方式运行编辑器构建矩阵，检查产物和加载的语言服务版本。Windows 的复验步骤见 [模型语义验收](tests/development/SEMANTICS.md)。

组件生成器与服务需配套使用 Roslyn 5.0。构建 Core 组件生成器时使用 .NET SDK 10.0.1xx。若旧 SDK 的生成器是用 .NET 11 编译的，需要先重建配套生成器。

## 检查控件属性

语言服务从配套 SDK 读取可用的属性、绑定方向、别名和字面量。悬停控件可以看到直接基类，悬停属性可以看到声明类型。按 F12 会打开当前 C、C++ 或 C# 工程选用的 SDK 中的实际声明。

在支持三态和范围属性的 SDK 上，可将以下示例保存为 Fleck 页面。

```xml
<Window xmlns="urn:sunfleck:v1" Title="控件属性">
  <StackPanel Spacing="8">
    <CheckBox Text="同步文件夹" IsThreeState="true" IsChecked="null" Height="72"/>
    <RadioButton Text="本地" IsChecked="true"/>
    <RadioButton Text="云端" IsChecked="false"/>
    <Switch Text="自动同步" IsChecked="true"/>
    <Slider Minimum="10" Maximum="200" SmallChange="5" Value="75"/>
    <ComboBox SelectedIndex="1">
      <ListItem Text="节省流量"/>
      <ListItem Text="标准"/>
    </ComboBox>
  </StackPanel>
</Window>
```

在 `IsChecked` 的引号内请求补全，可查看该控件支持的所有状态。CheckBox 的 `null` 在 VS Code 和 Visual Studio 的只读属性面板中显示为“null（半选）”。同一控件已设置 `IsChecked`、`SelectedIndex` 或 TreeItem 的 `IsExpanded` 时，补全会排除对应的 `Value`。在对象树中仍可核对实际值。

范围控件会根据静态的 `Minimum`、`Maximum` 检查 `Value`。边界来自绑定或动态资源时，由运行时确定有效范围。绑定命令参数时可补全字符串、布尔、整数、浮点数和模型。选择控件的 `SelectedItem` 可绑定到模型对象，`SelectedIndex` 从零开始。

## 自动连接

Windows 桌面应用使用配套的 Core SDK 重新构建后，通过 IDE 调试或开发脚本的 Run、Watch 启动即可自动连接。在 VS Code 中展开「Sunfleck 对象树」，在 Visual Studio 中打开 Fleck 文档查看右侧检查器。普通启动默认关闭检查器。

Web 项目先构建 Debug 版本，再在 IDE 中选择「启动 Web 调试」。需要 Python 3 和 SDK 生成的预览启动描述。IDE 会启动本机预览，系统自动分配端口。

## 模型导航

在受信任的工作区中打开 Fleck 页面，在 Window 的 Model 或 Binding 路径的任意一段按 F12。命令面板中的“Sunfleck: 查看语言服务和符号索引状态”显示扩展和服务版本、实际 DLL、模型、后端、索引代次与不完整原因。

- C++ 优先使用 VS Code 的公开符号服务。建议启用 Microsoft C/C++。全局类使用 Model="Desktop"。命名空间内的类可以写成 `<Window xmlns="urn:sunfleck:v1" Model="vm:Desktop" xmlns:vm="cpp-namespace:One::Models">`。C# 对应写法是 `xmlns:vm="clr-namespace:One.Models"`。声明可以放在 Model 前后。
- C# 使用 Roslyn 分析公开实例属性。加载工程需要受信任的工作区和适用的 .NET SDK。工程加载失败时仍提供有限的源文件分析。
- 可选 LLVM 在独立进程运行。可设置用户级 sunfleck.libclangPath，或使用 LIBCLANG_PATH、LLVM_HOME、PATH、标准安装目录。Windows 默认查找 C:\Program Files\LLVM\bin\libclang.dll。扩展不下载或打包 LLVM。
- 在项目根目录的 fleck.project.json 中，可配置 `{"language":"cpp","compileCommands":"out/debug/compile_commands.json"}` 或 `{"language":"csharp","project":"App.csproj"}`。原有 sdk 字段仍可保留。C 使用 language 为 c，静态识别范围限于同一函数内的明确注册和 load_页面名_with_model 调用。
- 当前文件的运行时模型、sunfleck/setModels 和静态模型依次优先于源码。源码可导航不保证运行时已导出。动态注册、继承关系不完整或数据上下文未知时，按状态提示核对绑定。C++ 生成器支持沿属性路径绑定嵌套命令。替换中间对象时，需通知对应属性已更改。

Visual Studio 扩展通过 VCCodeModel 查询可用的 vcxproj，Open Folder 或 CMake 缺少相应接口时返回不可用。Visual Studio 默认只进行源文件分析。需要使用 MSBuild 或 LLVM 时，在用户环境变量 SUNFLECK_TRUSTED_PROJECTS 中填写信任的工程根目录绝对路径，多个目录用分号分隔，重启语言客户端后生效。只匹配指定目录。协议和测试步骤见 [语义测试](tests/development/SEMANTICS.md)。

Visual Studio 可通过用户环境变量 `SUNFLECK_LIBCLANG_PATH` 显式指定 libclang 文件或安装目录，优先于自动发现；修改后重新打开解决方案或文件夹。留空时沿用 `LIBCLANG_PATH`、`LLVM_HOME`、PATH 和标准安装目录。显式路径不可用时保留原生桥接能力并报告降级，不从工程文件加载动态库。
