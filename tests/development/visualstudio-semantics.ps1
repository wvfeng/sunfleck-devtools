param(
    [Parameter(Mandatory)][int]$ProcessId,
    [ValidateSet('SunfleckAcceptance', 'SunfleckInstallAcceptance')][string]$RootSuffix = 'SunfleckAcceptance',
    [ValidateSet('vc', 'folder')][string]$Mode = 'vc',
    [string]$Fixture,
    [switch]$ExpectUnavailable,
    [switch]$TrustFixture,
    [string]$LibclangPath,
    [string]$ReportName
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$Fixture) { $Fixture = "$root/out/semantic/vs-semantics" }
$Fixture = [IO.Path]::GetFullPath($Fixture)
if (!$Fixture.StartsWith("$root\out\semantic\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The generated fixture must be inside devtools/out/semantic.'
}
if (!$ReportName) { $ReportName = "$Mode-result.json" }
if ([IO.Path]::GetFileName($ReportName) -ne $ReportName) { throw 'ReportName must be a file name.' }
$info = Get-CimInstance Win32_Process -Filter "ProcessId=$ProcessId"
$suffixPattern = '/RootSuffix\s+' + [regex]::Escape($RootSuffix) + '(?:\s|$)'
if ($info.Name -ne 'devenv.exe' -or $info.CommandLine -notmatch $suffixPattern) {
    throw "Expected the isolated $RootSuffix host."
}
Add-Type -Path "$PSScriptRoot/IdeAutomation.cs" -ReferencedAssemblies System.Drawing
$filter = [SunfleckIdeAutomation]::RetryBusyCalls()
$dte = [SunfleckIdeAutomation]::GetDte($ProcessId)
$dte.MainWindow.Visible = $true
$result = [ordered]@{ processId=$ProcessId; editor=$dte.Version; mode=$Mode; fixture=$Fixture; trusted=[bool]$TrustFixture; libclangPath=$LibclangPath; passed=@(); errors=@() }
New-Item -ItemType Directory -Force $Fixture | Out-Null
if (!(Test-Path "$Fixture/CMakeLists.txt")) {
    @'
cmake_minimum_required(VERSION 3.24)
project(SemanticTest LANGUAGES CXX)
add_library(Models STATIC Desktop.cpp Desktop.h)
'@ | Set-Content "$Fixture/CMakeLists.txt" -Encoding ascii
    @'
namespace Example {
struct Desktop {
    int Count;
    void Run();
};
}
'@ | Set-Content "$Fixture/Desktop.h" -Encoding ascii
    @'
#include "Desktop.h"
void Example::Desktop::Run() {}
'@ | Set-Content "$Fixture/Desktop.cpp" -Encoding ascii
    '{"language":"cpp","compileCommands":"compile_commands.json"}' | Set-Content "$Fixture/fleck.project.json" -Encoding ascii
    ConvertTo-Json -InputObject @(@{directory=$Fixture;file="$Fixture/Desktop.cpp";arguments=@('clang++','-std=c++17','-c',"$Fixture/Desktop.cpp")}) -Depth 5 |
        Set-Content "$Fixture/compile_commands.json" -Encoding ascii
    $cmake = 'C:/Program Files/Microsoft Visual Studio/18/Community/Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
    & $cmake -S $Fixture -B "$Fixture/build" -G 'Visual Studio 18 2026' -A x64 > "$Fixture/cmake.log"
    if ($LASTEXITCODE) { throw 'CMake fixture generation failed.' }
}
$page = '<Window xmlns="urn:sunfleck:v1" xmlns:vm="cpp-namespace:Example" Model="vm:Desktop"><StackPanel><TextBlock Text="{Binding Count}"/><Button Command="{Binding Run}"/><TextBlock Text="{Binding Missing}"/></StackPanel></Window>'
[IO.File]::WriteAllText("$Fixture/Page.fleck", $page)
$previousTrust = [Environment]::GetEnvironmentVariable('SUNFLECK_TRUSTED_PROJECTS', 'User')
$previousClang = [Environment]::GetEnvironmentVariable('SUNFLECK_LIBCLANG_PATH', 'User')
try {
    if ($TrustFixture) {
        # Only the generated fixture is temporarily trusted. Restore the exact user value below.
        [Environment]::SetEnvironmentVariable('SUNFLECK_TRUSTED_PROJECTS', (($previousTrust, $Fixture | Where-Object { $_ }) -join ';'), 'User')
    }
    if ($PSBoundParameters.ContainsKey('LibclangPath')) {
        [Environment]::SetEnvironmentVariable('SUNFLECK_LIBCLANG_PATH', $LibclangPath, 'User')
    }
    $dte.Documents.CloseAll(2)
    if ($Mode -eq 'vc') { $dte.Solution.Open("$Fixture/build/SemanticTest.slnx") }
    else {
        $dte.ExecuteCommand('File.OpenFolder', '"' + $Fixture + '"')
    }
    Start-Sleep -Seconds 5
    $window = $dte.ItemOperations.OpenFile("$Fixture/Page.fleck")
    $window.Activate()
    $document = $dte.ActiveDocument
    $timer = [Diagnostics.Stopwatch]::StartNew()
    foreach ($target in @(
        @{name='Desktop';token='vm:Desktop';file='Desktop.h';line=2},
        @{name='Count';token='Count}';file='Desktop.h';line=3},
        @{name='Run';token='Run}';file='Desktop.cpp';line=2}
    )) {
        $dte.ItemOperations.OpenFile("$Fixture/Page.fleck").Activate()
        $document = $dte.ActiveDocument
        $offset = $page.IndexOf($target.token) + 1
        if ($target.name -eq 'Desktop') { $offset += 3 }
        $document.Selection.MoveToLineAndOffset(1,$offset)
        $deadline = [DateTime]::UtcNow.AddSeconds(35)
        do {
            try { $dte.ExecuteCommand('Edit.GoToDefinition') } catch [Runtime.InteropServices.COMException] { }
            Start-Sleep -Milliseconds 500
        } while ((!$dte.ActiveDocument -or $dte.ActiveDocument.FullName -eq $document.FullName) -and [DateTime]::UtcNow -lt $deadline -and !$ExpectUnavailable)
        if ($ExpectUnavailable) {
            Start-Sleep -Seconds 5
            if ($dte.ActiveDocument.FullName -ne $document.FullName) { throw 'Unexpected native definition without a symbol backend.' }
            $result.passed += "$($target.name)-unavailable"
            continue
        }
        $actual = $dte.ActiveDocument
        if ($actual.FullName -ne "$Fixture\$($target.file)" -or $actual.Selection.ActivePoint.Line -ne $target.line) {
            throw "$($target.name): expected $($target.file):$($target.line), got $($actual.FullName):$($actual.Selection.ActivePoint.Line)"
        }
        $result.passed += "$($target.name)-definition"
        if (!$result.Contains('coldMs')) { $result.coldMs=$timer.ElapsedMilliseconds }
    }
    $document.Activate()
    if (!$ExpectUnavailable) {
        $prefix = '<Window xmlns="urn:sunfleck:v1" xmlns:vm="cpp-namespace:Example" Model="vm:Desktop"><TextBlock Text="{Binding Cou'
        $document.Selection.SelectAll()
        $document.Selection.Insert($prefix) | Out-Null
        $document.Selection.EndOfDocument()
        Start-Sleep -Seconds 2
        try { $dte.ExecuteCommand('Edit.CompleteWord') } catch [Runtime.InteropServices.COMException] { }
        Start-Sleep -Seconds 2
        $text = $document.Object('TextDocument')
        $result.completedText = $text.StartPoint.CreateEditPoint().GetText($text.EndPoint)
        if (!$result.completedText.EndsWith('Count')) { throw 'Native member completion was not applied.' }
        $result.passed += 'Count-completion'
    }
    $document.Selection.SelectAll()
    $document.Selection.Insert($page) | Out-Null
    $document.Save()
    $dte.ExecuteCommand('View.ErrorList')
    Start-Sleep -Seconds 3
    $items = $dte.ToolWindows.ErrorList.ErrorItems
    $result.diagnostics = @(for ($i=1; $i -le $items.Count; $i++) { $items.Item($i).Description })
    $result.servers = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$ProcessId" | Where-Object CommandLine -Like '*Sunfleck.Development.dll* lsp*' | Select-Object ProcessId,CommandLine)
    if ($result.servers.Count -ne 1) { throw 'Expected one bundled language server.' }
    $serverFile = [regex]::Match($result.servers[0].CommandLine, '"([^\"]+Sunfleck.Development.dll)"').Groups[1].Value
    $result.serverSha256 = (Get-FileHash -LiteralPath $serverFile).Hash
} catch {
    $result.errors += $_.Exception.Message
    throw
} finally {
    if ($TrustFixture) { [Environment]::SetEnvironmentVariable('SUNFLECK_TRUSTED_PROJECTS', $previousTrust, 'User') }
    if ($PSBoundParameters.ContainsKey('LibclangPath')) {
        [Environment]::SetEnvironmentVariable('SUNFLECK_LIBCLANG_PATH', $previousClang, 'User')
    }
    $result | ConvertTo-Json -Depth 8 | Set-Content "$Fixture/$ReportName" -Encoding UTF8
    $filter.Dispose()
}
Get-Content "$Fixture/$ReportName"
