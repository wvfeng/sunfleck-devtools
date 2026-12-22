# Shared checks for evidence produced by vscode-acceptance.ps1, including multi-suite runs.
param([string]$Run, [string]$SuiteName, [string]$ServerDirectory)
function Read-Evidence([string]$Name) { Get-Content -LiteralPath (Join-Path $directory $Name) -Raw | ConvertFrom-Json }
function Check([bool]$Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Get-PayloadHash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }

$runPath = (Resolve-Path -LiteralPath $Run).Path
$directory = Join-Path $runPath $SuiteName
$summary = Get-Content -LiteralPath (Join-Path $runPath 'summary.json') -Raw | ConvertFrom-Json
$selected = @($summary.Suites | Where-Object Suite -eq $SuiteName)
Check ($selected.Count -eq 1 -and $selected[0].Passed -and !$selected[0].TimedOut -and $selected[0].ExitCode -eq 0) "Missing or failed suite: $SuiteName"
$fixture = Read-Evidence 'fixture.json'
$hostResult = Read-Evidence "vscode-$SuiteName-result.json"
$matrix = Read-Evidence "$SuiteName-matrix.json"
$protocol = @(Get-Content -LiteralPath (Join-Path $directory "$SuiteName-protocol.jsonl") | ForEach-Object { $_ | ConvertFrom-Json })
Check ($hostResult.errors.Count -eq 0 -and $hostResult.workspaceTrusted -and 'installed-package' -in $hostResult.passed -and
    $hostResult.extensionPath -eq $fixture.Installed -and $selected[0].Result.extensionPath -eq $fixture.Installed) 'Host or installed extension differs.'
Check ($matrix.clientInstances -eq 1 -and $matrix.servicePid -gt 0 -and
    $matrix.clientModule -eq (Join-Path $fixture.Installed 'dist/language-client.js')) 'Expected one installed client.'
Check ($matrix.protocolRecords -eq $protocol.Count -and $protocol.Count -gt 0 -and
    @($protocol | Where-Object { $_.error -or $_.servicePid -ne $matrix.servicePid }).Count -eq 0) 'Protocol errors or service identity changed.'
$settings = Get-Content -LiteralPath (Join-Path $directory 'profile/User/settings.json') -Raw | ConvertFrom-Json

$packageHash = Get-PayloadHash $summary.Package
Check ($packageHash -eq $summary.PackageSHA256) 'Package changed after acceptance.'
$payload = @()
$archive = [IO.Compression.ZipFile]::OpenRead($summary.Package)
try {
    $reader = [IO.StreamReader]::new($archive.GetEntry('extension/package.json').Open())
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    $identity = "$($manifest.publisher).$($manifest.name)-$($manifest.version)"
    Check ($fixture.Installed -eq (Join-Path $directory "extensions/$identity")) 'Unexpected VSIX installation path.'
    foreach ($relative in @('dist/extension.js', 'dist/language-client.js', 'package.json', 'server/Sunfleck.Development.dll', 'server/Sunfleck.dll', 'server/sunfleck_native.dll')) {
        $entry = $archive.GetEntry('extension/' + $relative)
        Check ($null -ne $entry) "Missing package payload: $relative"
        $stream = $entry.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        Check ($hash -eq (Get-PayloadHash (Join-Path $fixture.Installed $relative))) "Installed payload differs: $relative"
        if ($ServerDirectory) {
            $source = if ($relative.StartsWith('server/')) { Join-Path $ServerDirectory $relative.Substring(7) }
                      else { Join-Path $PSScriptRoot "../../editors/vscode/$relative" }
            Check ($hash -eq (Get-PayloadHash $source)) "Current build differs: $relative"
        }
        $payload += @{ File = $relative; SHA256 = $hash }
    }
} finally { $archive.Dispose() }
