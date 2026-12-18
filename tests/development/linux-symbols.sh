#!/usr/bin/env bash
set -euo pipefail
package=$(realpath "$1")
suite=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d "$PWD/linux-host.XXXXXXXX")
echo "$work"
cd "$work"
unzip -q "$package" -d package
server="$work/package/extension/server/Sunfleck.Development.dll"
test -f package/extension/server/libsunfleck_native.so
test ! -e package/extension/server/sunfleck_native.dll
ldd package/extension/server/libsunfleck_native.so
SUNFLECK_REQUIRE_MSBUILD=1 node "$suite/lsp-smoke.js" "$server"
SUNFLECK_LEGACY=1 node "$suite/lsp-smoke.js" "$server"
mkdir -p fixture/.vscode
node -e 'const fs=require("fs"); fs.writeFileSync("fixture/.vscode/settings.json", JSON.stringify({"sunfleck.dotnetPath":process.argv[1]}))' "$(command -v dotnet)"
echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>' >fixture/Test.csproj
echo 'namespace Demo { public class Desktop { public string Name => "Demo"; } }' >fixture/Models.cs
echo '<Window Model="vm:Desktop" xmlns:vm="clr-namespace:Demo" xmlns="urn:sunfleck:v1" CornerMode="Adaptive"><TextBlock Text="{Binding Name}"/></Window>' >fixture/Main.fleck
export SUNFLECK_SYMBOL_REPORT="$work/results.json"
timeout 100s "${CODE_BIN:-code}" --wait --new-window --skip-welcome --skip-release-notes --disable-updates --disable-telemetry --disable-workspace-trust \
  --user-data-dir="$work/profile" --extensions-dir="$work/extensions" \
  --extensionDevelopmentPath="$work/package/extension" --extensionTestsPath="$suite/vscode-host/managed-symbols.js" \
  "$work/fixture" >host.log 2>&1 || { tail -20 host.log; exit 1; }
if [[ ! -f $SUNFLECK_SYMBOL_REPORT ]]; then
  find profile/logs -name exthost.log -exec tail -20 {} +
fi
node -e 'const r=require(process.env.SUNFLECK_SYMBOL_REPORT); console.log(r); if(!r.done)process.exit(1)'
