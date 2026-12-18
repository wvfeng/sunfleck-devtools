param([string]$ProgId = 'VisualStudio.DTE.18.0')
$ErrorActionPreference = 'Stop'
$dir = (New-Item -ItemType Directory -Path "$PSScriptRoot/../../out/semantic/dte-$([guid]::NewGuid().ToString('N'))").FullName
$result = [ordered]@{ folder=$dir }
$cmake = (Get-Item 'C:/Program Files/Microsoft Visual Studio/18/Community/Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe').FullName
@'
cmake_minimum_required(VERSION 3.24)
project(SymbolTest LANGUAGES CXX)
add_library(Models STATIC Desktop.cpp Desktop.h)
'@ | Set-Content "$dir/CMakeLists.txt" -Encoding ascii
'struct Desktop { int Count; void Run(); };' | Set-Content "$dir/Desktop.h" -Encoding ascii
@'
#include "Desktop.h"
void Desktop::Run() {}
'@ | Set-Content "$dir/Desktop.cpp" -Encoding ascii
& $cmake -S $dir -B "$dir/build" -G 'Visual Studio 18 2026' -A x64 > "$dir/cmake.log"
if ($LASTEXITCODE) { throw "CMake failed in $dir" }
Write-Output $dir
$dte = New-Object -ComObject $ProgId
try {
    $dte.SuppressUI = $true
    $dte.UserControl = $false
    $dte.Solution.Open("$dir\build\SymbolTest.slnx")
    for ($i=0; $i -lt 45; ++$i) {
        Start-Sleep -Seconds 1
        try {
            $project = $dte.Solution.Projects | Where-Object Name -eq 'Models' | Select-Object -First 1
            $result.vc = $project.FullName
            $type = $project.CodeModel.CodeTypeFromFullName('Desktop')
            if ($type -and $type.Members.Count -ge 2) {
                $result.model = $type.FullName
                $result.members = @($type.Members | ForEach-Object { $_.Name })
                $run = $type.Members.Item('Run')
                $result.declaration = $run.Location(1)
                $result.implementation = $run.Location(2)
                $result.line = $run.StartPointOf(1,2).Line
                break
            }
        } catch { $result.lastError = $_.Exception.Message }
    }
    $dte.Solution.Close($false)
    $dte.ExecuteCommand('File.OpenFolder', '"' + $dir + '"')
    Start-Sleep -Seconds 8
    $result.openFolder = $dte.Solution.FullName
    $result.projects = $dte.Solution.Projects.Count
    $result.hasCodeModel = @($dte.Solution.Projects | Where-Object { $_.CodeModel }).Count
} catch {
    $result.error = $_.Exception.Message + $_.ScriptStackTrace
} finally {
    $result | ConvertTo-Json | Tee-Object -FilePath "$dir/results.json"
    $dte.Quit()
}
