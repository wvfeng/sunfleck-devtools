function Start-SunfleckInspectorLaunch([string]$Root, [string]$Label) {
    if (!$IsWindows -or $env:SUNFLECK_DEBUG_PIPE -or $env:SUNFLECK_INSPECTOR_LAUNCH) {
        return
    }
    $launch = [Guid]::NewGuid().ToString('N')
    $directory = Join-Path $env:LOCALAPPDATA 'Sunfleck/Inspector/v1/grants'
    $grant = Join-Path $directory "$launch.json"
    $temporary = Join-Path $directory "$launch.tmp"
    try {
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        $record = @{
            version = 1
            launch = $launch
            ownerPid = $PID
            ownerStart = (Get-Process -Id $PID).StartTime.ToFileTimeUtc().ToString([Globalization.CultureInfo]::InvariantCulture)
            root = $Root
            label = $Label
        }
        [IO.File]::WriteAllText($temporary, ($record | ConvertTo-Json -Compress))
        [IO.File]::Move($temporary, $grant)
        $env:SUNFLECK_INSPECTOR_LAUNCH = $launch
        return $grant
    } catch {
        Write-Warning "Could not authorize the Sunfleck inspector. $($_.Exception.Message)"
    } finally {
        Remove-Item -LiteralPath $temporary -ErrorAction SilentlyContinue
    }
}

function Stop-SunfleckInspectorLaunch([string]$Grant) {
    if ($Grant) {
        Remove-Item -LiteralPath $Grant -ErrorAction SilentlyContinue
        Remove-Item Env:SUNFLECK_INSPECTOR_LAUNCH -ErrorAction SilentlyContinue
    }
}
