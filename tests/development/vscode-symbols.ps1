param(
    [string] $Workspace,
    [switch] $Nested,
    [Parameter(Mandatory)][string] $Extension,
    [string] $CppTools = (Get-ChildItem "$HOME/.vscode/extensions/ms-vscode.cpptools-*-win32-x64" -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
)
$ErrorActionPreference = 'Stop'
$run = New-Item -ItemType Directory -Path "$PSScriptRoot/../../out/semantic/host-$([guid]::NewGuid().ToString('N'))"
$env:SUNFLECK_SYMBOL_REPORT = Join-Path $run.FullName 'results.json'
Write-Output $env:SUNFLECK_SYMBOL_REPORT
if ($Extension.EndsWith('.vsix')) {
    [System.IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path $Extension).Path, "$run/package")
    $Extension = "$run/package/extension"
}
$test = 'model-symbols.js'
if ($Nested) {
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
} elseif (!$Workspace) { throw 'Specify Workspace or Nested.' }
$code = "$env:LOCALAPPDATA/Programs/Microsoft VS Code/Code.exe"
& $code --new-window --disable-workspace-trust --skip-welcome --skip-release-notes --disable-updates --disable-telemetry `
    "--user-data-dir=$run/profile" "--extensions-dir=$run/extensions" "--extensionDevelopmentPath=$((Resolve-Path $Extension).Path)" `
    "--extensionDevelopmentPath=$CppTools" "--extensionTestsPath=$PSScriptRoot/vscode-host/$test" (Resolve-Path $Workspace).Path 2>&1 | Out-File -FilePath "$run/host.log"
if (!(Test-Path $env:SUNFLECK_SYMBOL_REPORT) -or !(Get-Content -Raw $env:SUNFLECK_SYMBOL_REPORT | ConvertFrom-Json).done) {
    throw "验收失败，请检查 $env:SUNFLECK_SYMBOL_REPORT"
}