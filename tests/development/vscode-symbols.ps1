param(
    [string] $Workspace,
    [switch] $Nested,
    [string] $RenameServer,
    [switch] $Scoped,
    [switch] $MultiProject,
    [switch] $CurrentPage,
    [switch] $Installed,
    [Parameter(Mandatory)][string] $Extension,
    [string] $CppTools = (Get-ChildItem "$HOME/.vscode/extensions/ms-vscode.cpptools-*-win32-x64" -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
)
$ErrorActionPreference = 'Stop'
$run = New-Item -ItemType Directory -Path "$PSScriptRoot/../../out/semantic/host-$([guid]::NewGuid().ToString('N'))"
$env:SUNFLECK_SYMBOL_REPORT = Join-Path $run.FullName 'results.json'
$env:SUNFLECK_CURRENT_PAGE = if ($CurrentPage) { '1' } else { '0' }
Write-Output $env:SUNFLECK_SYMBOL_REPORT
$driver = $null
if ($Installed) {
    if (!$Extension.EndsWith('.vsix')) { throw 'Installed mode requires a VSIX.' }
    $cli = "$env:LOCALAPPDATA/Programs/Microsoft VS Code/bin/code.cmd"
    & $cli "--user-data-dir=$run/profile" "--extensions-dir=$run/extensions" --install-extension (Resolve-Path $Extension).Path
    if ($LASTEXITCODE) { throw "VSIX installation failed: $LASTEXITCODE" }
    $installedExtensions = & $cli "--user-data-dir=$run/profile" "--extensions-dir=$run/extensions" --list-extensions --show-versions
    if ($LASTEXITCODE -or !($installedExtensions -match '^sunfleck\.sunfleck@')) { throw 'The installed Sunfleck extension was not listed.' }
    $installedExtensions | Set-Content "$run/installed-extensions.txt"
    $driver = New-Item -ItemType Directory "$run/test-driver"
    '{"name":"acceptance-driver","publisher":"sunfleck-tests","version":"0.0.1","engines":{"vscode":"^1.96.0"},"main":"./index.js"}' |
        Set-Content "$driver/package.json"
    'exports.activate = () => {};' | Set-Content "$driver/index.js"
    $Extension = $driver.FullName
} elseif ($Extension.EndsWith('.vsix')) {
    [System.IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path $Extension).Path, "$run/package")
    $Extension = "$run/package/extension"
}
$test = 'model-symbols.js'
if ($RenameServer) {
    $Workspace = (New-Item -ItemType Directory "$run/fixture").FullName
    $test = 'rename.js'
    New-Item -ItemType Directory "$Workspace/.vscode" | Out-Null
    @{ 'sunfleck.serverPath' = (Resolve-Path $RenameServer).Path } | ConvertTo-Json | Set-Content "$Workspace/.vscode/settings.json"
    Set-Content "$Workspace/fleck.project.json" '{"language":"cpp","compileCommands":"compile_commands.json"}'
    Set-Content "$Workspace/Page.fleck" '<Window xmlns="urn:sunfleck:v1" xmlns:m="cpp-namespace:Example" Model="m:Page"><TextBlock Text="{Binding count}"/></Window>'
    Set-Content "$Workspace/Page.h" 'namespace Example { struct Page { int count; }; }'
    Set-Content "$Workspace/Page.cpp" "#include `"Page.h`"`nint read(Example::Page p) { return p.count; }"
    ConvertTo-Json -InputObject @(@{directory=$Workspace;file="$Workspace/Page.cpp";arguments=@('clang++','-std=c++20','-c',"$Workspace/Page.cpp")}) -Depth 5 | Set-Content "$Workspace/compile_commands.json"
} elseif ($Scoped) {
    $Workspace = (New-Item -ItemType Directory "$run/fixture").FullName
    $test = 'scoped-symbols.js'
    Copy-Item -LiteralPath "$PSScriptRoot/fixtures/typed-rows" -Destination "$Workspace/typed-rows" -Recurse
    Set-Content "$Workspace/fleck.project.json" '{"language":"cpp","compileCommands":"compile_commands.json"}'
    @"
<Window xmlns="urn:sunfleck:v1" Model="vm:Desktop" xmlns:vm="cpp-namespace:Example">
  <DataGrid ItemsSource="{Binding rows}" ItemModel="vm:Row" RowDepthPath="depth">
    <DataGrid.Columns>
      <DataGridTextColumn Header="{Binding title}" Binding="{Binding name}"/>
      <DataGridTemplateColumn Header="Status">
        <DataGridTemplateColumn.CellTemplate>
          <DataTemplate><TextBox Text="{Binding status, Mode=TwoWay}"/></DataTemplate>
        </DataGridTemplateColumn.CellTemplate>
      </DataGridTemplateColumn>
    </DataGrid.Columns>
  </DataGrid>
</Window>
"@ | Set-Content "$Workspace/Page.fleck"
    @"
#include <string>
namespace sunfleck { template<class T> struct ObservableProperty { T value; }; template<class T> struct ObservableCollection {}; }
namespace Example {
struct Row {
    int depth;
    sunfleck::ObservableProperty<int> name;
    std::string status() const;
    void setStatus(std::string value);
};
struct Desktop {
    std::string title;
    sunfleck::ObservableCollection<Example::Row> rows;
};
}
"@ | Set-Content "$Workspace/Desktop.h"
    '#include "Desktop.h"' | Set-Content "$Workspace/Desktop.cpp"
    ConvertTo-Json -InputObject @(@{directory=$Workspace;file="$Workspace/Desktop.cpp";arguments=@('clang++','-std=c++20','-c',"$Workspace/Desktop.cpp")}) -Depth 5 | Set-Content "$Workspace/compile_commands.json"
} elseif ($Nested) {
    $Workspace = (New-Item -ItemType Directory "$run/fixture").FullName
    $test = 'nested-symbols.js'
    Set-Content "$Workspace/.sunfleck-test-fixture" 'Nested'
    Set-Content "$Workspace/fleck.project.json" '{"language":"cpp","compileCommands":"compile_commands.json"}'
    Set-Content "$Workspace/Page.fleck" '<Window xmlns="urn:sunfleck:v1" Model="vm:Desktop" xmlns:vm="cpp-namespace:Example"><StackPanel><TextBlock Text="{Binding cli.log.title}"/><TextBlock Text="{Binding cli.log.append}"/></StackPanel></Window>'
    @"
namespace Other { struct Desktop {}; }
namespace Example {
struct RuntimeLog {
    int title;
    int append() const;
};
struct ProcessRunner {
    RuntimeLog log;
};
struct Desktop {
    ProcessRunner cli;
};
}
"@ | Set-Content "$Workspace/Desktop.h"
    @"
#include "Desktop.h"
int Example::RuntimeLog::append() const { return 0; }
"@ | Set-Content "$Workspace/Desktop.cpp"
    ConvertTo-Json -InputObject @(@{directory=$Workspace;file="$Workspace/Desktop.cpp";arguments=@('clang++','-std=c++17','-c',"$Workspace/Desktop.cpp")}) -Depth 5 | Set-Content "$Workspace/compile_commands.json"
} elseif ($MultiProject) {
    $test = 'multi-project-symbols.js'
    $folders = foreach ($name in 'native-a', 'native-b') {
        $folder = (New-Item -ItemType Directory "$run/$name").FullName
        Set-Content "$folder/fleck.project.json" '{"language":"cpp","compileCommands":"compile_commands.json"}'
        Set-Content "$folder/Page.fleck" '<Window xmlns="urn:sunfleck:v1" xmlns:m="cpp-namespace:Example" Model="m:SplitModel"><Button Command="{Binding Run}"/></Window>'
        Set-Content "$folder/Model.h" 'namespace Example { struct SplitModel { void Run(); }; }'
        Set-Content "$folder/SplitModel.cpp" '#include "Model.h"'
        @'
#include "Model.h"
void Example::SplitModel::Run() {}
'@ | Set-Content "$folder/Commands.cpp"
        $commands = foreach ($file in 'SplitModel.cpp', 'Commands.cpp') {
            @{directory=$folder;file="$folder/$file";arguments=@('clang++','-std=c++17','-c',"$folder/$file")}
        }
        ConvertTo-Json -InputObject @($commands) -Depth 5 | Set-Content "$folder/compile_commands.json"
        @{path=$name}
    }
    $Workspace = "$run/Symbols.code-workspace"
    @{folders=@($folders)} | ConvertTo-Json -Depth 5 | Set-Content $Workspace
} elseif (!$Workspace) { throw 'Specify Workspace, Nested or MultiProject.' }
$code = "$env:LOCALAPPDATA/Programs/Microsoft VS Code/Code.exe"
& $code --new-window --disable-workspace-trust --skip-welcome --skip-release-notes --disable-updates --disable-telemetry `
    "--user-data-dir=$run/profile" "--extensions-dir=$run/extensions" "--extensionDevelopmentPath=$((Resolve-Path $Extension).Path)" `
    "--extensionDevelopmentPath=$CppTools" "--extensionTestsPath=$PSScriptRoot/vscode-host/$test" (Resolve-Path $Workspace).Path 2>&1 | Out-File -FilePath "$run/host.log"
if (!(Test-Path $env:SUNFLECK_SYMBOL_REPORT) -or !(Get-Content -Raw $env:SUNFLECK_SYMBOL_REPORT | ConvertFrom-Json).done) {
    throw "验收失败，请检查 $env:SUNFLECK_SYMBOL_REPORT"
}
if ($Installed) {
    $report = Get-Content -Raw $env:SUNFLECK_SYMBOL_REPORT | ConvertFrom-Json
    $dll = if ($report.status.dll) { $report.status.dll } else { $report.dll }
    if (!$dll -or !$dll.StartsWith("$($run.FullName)\extensions\", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The VS Code host did not load Sunfleck from its installation directory.'
    }
}
