# Sunfleck Fleck

为 C、C++ 和 C# 项目提供 Fleck 补全、格式化、绑定诊断、定义跳转和运行时对象树。扩展随包提供对应平台的语言服务，需要 .NET 10 运行时。请在受信任的工作区中使用。

## 连接应用

- **Windows 桌面**　使用配套的 Core SDK 重新构建应用，在 VS Code 中按 F5，或通过 Sunfleck 开发脚本的 Run、Watch 启动。扩展自动发现调试目标。普通启动默认关闭检查器。
- **Web/Wasm**　先完成 Debug 构建，再执行 **Sunfleck: 启动 Web 调试**。扩展读取构建生成的启动描述，用 Python 3 启动本机预览并打开 Edge。端口由系统分配。Release 构建关闭检查器。
- **多个目标**　执行 **Sunfleck: 连接调试应用** 选择应用。旧版桌面应用仍可通过 `SUNFLECK_DEBUG_PIPE` 和 `sunfleck.debugPipe` 指定同名管道。

在资源管理器中展开 **Sunfleck 对象树**。悬停节点会高亮对应控件，点击节点在 **Sunfleck 元素属性** 中查看属性、实际尺寸和绑定状态。点击定位图标跳转源码。使用拾取功能可从应用反查节点，按 Esc 取消。调试器在断点暂停时，检查器保留最近的快照，继续运行后恢复更新。

## 编辑与导航

配套 SDK 支持三态时，在 `<CheckBox IsThreeState="true" IsChecked="null"/>` 的 `IsChecked` 上按 F12，可跳到实际声明该属性的基类。选中运行时对象后，属性面板显示“null（半选）”。已填写 `IsChecked` 后，编辑器会从属性补全中移除与它共用状态的 `Value`。同样的规则适用于选择控件的 `SelectedIndex` 和 TreeItem 的 `IsExpanded`。

在 `<Slider Minimum="10" Maximum="200" SmallChange="5" Value="75"/>` 的 `Value` 上悬停可查看实际声明的范围。静态边界颠倒或字面量超出范围时，编辑器会标记对应属性。

Fleck 默认在保存时格式化。要关闭此行为，在设置中将 `[fleck]` 下的 `editor.formatOnSave` 设为 `false`。使用 `sunfleck.modelFiles` 指定构建生成的 `.fleckmodel.json` 文件。

已有编译数据库且配置了可用 LLVM 时，启动索引会并行查询编辑器和 Clang。ElementName 可跳到同一模板中的 Id，RelativeSource 支持 Self 和按类型查找祖先。

按 F12 或 Ctrl+单击后，如果查找超过 800 毫秒，VS Code 会显示可取消的进度通知。取消只结束本次跳转，后台模型索引仍会继续。

在受信任的工作区中打开 Fleck 页面，在 Window 的 Model 或 Binding 路径的任意一段按 F12。命令面板中的“Sunfleck: 查看语言服务和符号索引状态”显示扩展和服务版本、实际 DLL、模型、后端、索引代次与不完整原因。

- C++ 优先使用 VS Code 的公开符号服务。建议启用 Microsoft C/C++。全局类使用 Model="Desktop"。命名空间内的类可以写成 `<Window xmlns="urn:sunfleck:v1" Model="vm:Desktop" xmlns:vm="cpp-namespace:One::Models">`。C# 对应写法是 `xmlns:vm="clr-namespace:One.Models"`。声明可以放在 Model 前后。
- C# 使用 Roslyn 分析公开实例属性。加载工程需要受信任的工作区和适用的 .NET SDK。工程加载失败时仍提供有限的源文件分析。
- 可选 LLVM 在独立进程运行。可设置用户级 sunfleck.libclangPath，或使用 LIBCLANG_PATH、LLVM_HOME、PATH、标准安装目录。Windows 默认查找 C:\Program Files\LLVM\bin\libclang.dll。扩展不下载或打包 LLVM。
- 在项目根目录的 fleck.project.json 中，可配置 `{"language":"cpp","compileCommands":"out/debug/compile_commands.json"}` 或 `{"language":"csharp","project":"App.csproj"}`。原有 sdk 字段仍可保留。C 使用 language 为 c，静态识别范围限于同一函数内的明确注册和 load_页面名_with_model 调用。
- 当前文件的运行时模型、sunfleck/setModels 和静态模型依次优先于源码。源码可导航不保证运行时已导出。动态注册、继承关系不完整或数据上下文未知时，按状态提示核对绑定。嵌套命令仅供导航，C++ 生成器仍只支持直接成员。

## 从源码打包

先在 DevTools 仓库根目录按 README 构建语言服务，确认 `out/devtools/tools/development` 包含对应平台的原生库。在 `editors/vscode` 目录使用 Node.js 24 运行以下命令。

```powershell
npm ci --ignore-scripts
npm run check
npm run prepare-server
npm run vsix -- --target win32-x64
```

`npm run vsix` 会自动执行 `npm run bundle`，将扩展入口和语言客户端生成到 `dist/`。从源码启动扩展开发宿主前，以及修改 JavaScript 源码后，请先执行 `npm run bundle`。

其他平台需替换目标平台和随包原生库。调试语言服务时，可以将 `sunfleck.serverPath` 指向本地构建的 `Sunfleck.Development.dll`。
