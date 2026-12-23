param(
    [Parameter(Mandatory)][int]$ProcessId,
    [ValidateSet('SunfleckAcceptance', 'SunfleckInstallAcceptance')][string]$RootSuffix = 'SunfleckAcceptance',
    [ValidateSet('vc', 'folder')][string]$Mode = 'vc',
    [string]$Fixture,
    [switch]$ExpectUnavailable,
    [switch]$Scoped,
    [switch]$TrustFixture,
    [string]$LibclangPath,
    [string]$ReportName
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$Fixture -and $Scoped) { $Fixture = "$root/out/semantic/vs-scopes" }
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
struct Row {
    int RowValue;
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
if ($Scoped) {
    $page = $page.Replace('</StackPanel>', '<DataGrid ItemModel="vm:Row"><DataGrid.Columns><DataGridTextColumn Header="V" Binding="{Binding RowValue}"/></DataGrid.Columns></DataGrid></StackPanel>')
}
[IO.File]::WriteAllText("$Fixture/Page.fleck", $page)
$previousTrust = [Environment]::GetEnvironmentVariable('SUNFLECK_TRUSTED_PROJECTS', 'User')
$previousClang = [Environment]::GetEnvironmentVariable('SUNFLECK_LIBCLANG_PATH', 'User')
try {
    if ($TrustFixture) {
        # The server matches exact project roots. Restore the original value in finally.
        $roots = @($previousTrust, $Fixture)
        if ($Scoped -and $env:SUNFLECK_TOOLKIT) {
            $roots += Join-Path $Fixture 'toolkit'
        }
        [Environment]::SetEnvironmentVariable('SUNFLECK_TRUSTED_PROJECTS', (($roots | Where-Object { $_ }) -join ';'), 'User')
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
    $targets = @(
        @{name='Desktop';token='vm:Desktop';file='Desktop.h';line=2},
        @{name='Count';token='Count}';file='Desktop.h';line=3},
        @{name='Run';token='Run}';file='Desktop.cpp';line=2}
    )
    if ($Scoped) {
        $targets += @{name='Row';token='vm:Row';file='Desktop.h';line=6}
        $targets += @{name='RowValue';token='RowValue}';file='Desktop.h';line=7}
    }
    foreach ($target in $targets) {
        $dte.ItemOperations.OpenFile("$Fixture/Page.fleck").Activate()
        $document = $dte.ActiveDocument
        $offset = $page.IndexOf($target.token) + 1
        if ($target.token.StartsWith('vm:')) { $offset += 3 }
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
        # VS can activate an already open document before it moves the caret.
        while ($dte.ActiveDocument.FullName -eq "$Fixture\$($target.file)" -and
               $dte.ActiveDocument.Selection.ActivePoint.Line -ne $target.line -and
               [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 100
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
        $expected = 'Count'
        if ($Scoped) {
            $prefix = $page.Substring(0, $page.IndexOf('RowValue}') + 4)
            $expected = 'RowValue'
        }
        $document.Selection.SelectAll()
        $document.Selection.Insert($prefix) | Out-Null
        $document.Selection.EndOfDocument()
        $deadline = [DateTime]::UtcNow.AddSeconds(25)
        $text = $document.Object('TextDocument')
        do {
            Start-Sleep -Milliseconds 1000
            $result.completedText = $text.StartPoint.CreateEditPoint().GetText($text.EndPoint)
            if ($result.completedText -ne $prefix) { break }
            try { $dte.ExecuteCommand('Edit.CompleteWord') } catch [Runtime.InteropServices.COMException] { }
            Start-Sleep -Milliseconds 1500
            $result.completedText = $text.StartPoint.CreateEditPoint().GetText($text.EndPoint)
        } while ($result.completedText -eq $prefix -and [DateTime]::UtcNow -lt $deadline)
        if (!$result.completedText.EndsWith($expected)) { throw 'Native member completion was not applied.' }
        $result.passed += "$expected-completion"
    }
    $document.Selection.SelectAll()
    $document.Selection.Insert($page) | Out-Null
    $document.Save()
    $dte.ExecuteCommand('View.ErrorList')
    Start-Sleep -Seconds 3
    $items = $dte.ToolWindows.ErrorList.ErrorItems
    $result.diagnostics = @(for ($i=1; $i -le $items.Count; $i++) { $items.Item($i).Description })
    if ($Scoped -and !$ExpectUnavailable) {
        $managed = Join-Path $Fixture 'typed-rows'
        New-Item -ItemType Directory -Path $managed -Force | Out-Null
        foreach ($name in 'Models.cs','TypedRows.csproj','fleck.project.json','Page.fleck') {
            Copy-Item -LiteralPath "$PSScriptRoot/fixtures/typed-rows/$name" -Destination $managed
        }
        $file = Join-Path $managed 'Page.fleck'
        $lines = Get-Content -LiteralPath $file
        $models = Get-Content -LiteralPath "$managed/Models.cs"
        foreach ($member in 'Rows','RowName','Title') {
            $dte.ItemOperations.OpenFile($file).Activate()
            $markup = $dte.ActiveDocument
            $line = @($lines | Where-Object { $_.Contains("$member}") })[0]
            $markup.Selection.MoveToLineAndOffset([array]::IndexOf($lines,$line) + 1,$line.IndexOf("$member}") + 1)
            $deadline = [DateTime]::UtcNow.AddSeconds(30)
            do {
                try { $dte.ExecuteCommand('Edit.GoToDefinition') } catch [Runtime.InteropServices.COMException] { }
                Start-Sleep -Milliseconds 500
            } while ($dte.ActiveDocument.FullName -eq $file -and [DateTime]::UtcNow -lt $deadline)
            while ($dte.ActiveDocument.FullName -eq (Join-Path $managed 'Models.cs') -and
                   !$models[$dte.ActiveDocument.Selection.ActivePoint.Line - 1].Contains(" $member ") -and
                   [DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 100
            }
            $actual = $dte.ActiveDocument
            if ($actual.FullName -ne (Join-Path $managed 'Models.cs') -or !$models[$actual.Selection.ActivePoint.Line - 1].Contains(" $member ")) {
                throw "Expected the C# declaration of $member, got $($actual.FullName):$($actual.Selection.ActivePoint.Line)"
            }
            $result.passed += "managed-$member-definition"
        }
        $markup.Activate()
        $dte.ExecuteCommand('View.ErrorList')
        Start-Sleep -Seconds 3
        $list = $dte.ToolWindows.ErrorList.ErrorItems
        $result.managedDiagnostics = @(for ($i=1; $i -le $list.Count; $i++) { $list.Item($i).Description })
        if (!($result.managedDiagnostics -match 'ItemModel')) {
            # Modern LSP diagnostics can be visible in the VS table but absent from DTE.ErrorItems.
            Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
            $window = [System.Windows.Automation.AutomationElement]::FromHandle((Get-Process -Id $ProcessId).MainWindowHandle)
            $condition = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'ListViewItem')
            $entries = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition)
            $result.managedDiagnostics = @($entries | ForEach-Object { $_.Current.Name } |
                Where-Object { $_ -match 'item_model_mismatch' -and $_ -match 'Page\.fleck' })
        }
        if (!($result.managedDiagnostics -match 'ItemModel')) { throw 'Missing managed ItemModel diagnostic.' }
        $result.passed += 'managed-type-diagnostic'
        if ($env:SUNFLECK_TOOLKIT) {
            $toolkit = Join-Path $Fixture 'toolkit'
            New-Item -ItemType Directory -Path $toolkit -Force | Out-Null
            $sample = Split-Path $env:SUNFLECK_TOOLKIT
            foreach ($pattern in '*.cs','*.csproj','*.fleck','Directory.Build.targets') {
                Copy-Item -Path "$sample/$pattern" -Destination $toolkit
            }
            '{"language":"csharp","project":"Services.csproj"}' | Set-Content "$toolkit/fleck.project.json" -Encoding ascii
            $file = Join-Path $toolkit 'MainWindow.fleck'
            $source = Join-Path $toolkit 'Program.cs'
            $lines = (Get-Content $file).Replace('Action}', 'EditCommand}')
            $lines | Set-Content $file -Encoding utf8
            & dotnet build $toolkit -p:NuGetAudit=false > "$toolkit/build.log"
            if ($LASTEXITCODE) { throw 'Toolkit build failed.' }
            foreach ($member in 'Selected','EditCommand') {
                $target = if ($member -eq 'Selected') { 'Service? selected' } else { 'void Edit(' }
                $line = @($lines | Where-Object { $_.Contains("$member}") })[0]
                $deadline = [DateTime]::UtcNow.AddSeconds(40)
                do {
                    # A cold Roslyn index can deliver an earlier F12 result late.
                    # Always issue navigation from the intended markup position.
                    $window = $dte.ItemOperations.OpenFile($file)
                    do {
                        $window.Activate()
                        Start-Sleep -Milliseconds 250
                        $markup = $dte.ActiveDocument
                    } while ($markup.FullName -ne $file -and [DateTime]::UtcNow -lt $deadline)
                    if ($markup.FullName -ne $file) { throw "Expected $file before F12" }
                    $markup.Selection.MoveToLineAndOffset([array]::IndexOf($lines, $line) + 1, $line.IndexOf("$member}") + 1)
                    Start-Sleep -Milliseconds 400
                    if ($dte.ActiveDocument.FullName -eq $file) {
                        try { $dte.ExecuteCommand('Edit.GoToDefinition') } catch [Runtime.InteropServices.COMException] { }
                    }
                    $until = [DateTime]::UtcNow.AddSeconds(6)
                    do {
                        Start-Sleep -Milliseconds 500
                        $actual = $dte.ActiveDocument
                        $ok = $actual.FullName -eq $source -and (Get-Content $source)[$actual.Selection.ActivePoint.Line - 1].Contains($target)
                    } while (!$ok -and [DateTime]::UtcNow -lt $until)
                } while (!$ok -and [DateTime]::UtcNow -lt $deadline)
                if (!$ok) { throw "Expected Toolkit source of $member, got $($actual.FullName):$($actual.Selection.ActivePoint.Line)" }
                $result.passed += "toolkit-$member-definition"
            }
        }
    }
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
