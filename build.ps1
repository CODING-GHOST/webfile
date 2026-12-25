param([ValidateSet('win-x64','osx-x64','osx-arm64')][string]$Runtime='win-x64')
$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot "dist/$Runtime"
# 每次发布到空目录，避免旧版运行时文件混入原生包。
$stage = Join-Path $PSScriptRoot "obj/native-$Runtime"
dotnet publish "$PSScriptRoot/WebFile.csproj" -c Release -r $Runtime -p:DebugType=None -p:StripSymbols=true -o $stage
if ($LASTEXITCODE) { throw 'Publish failed' }
$files = Get-ChildItem -LiteralPath $stage -File | Where-Object { $_.Extension -ne '.pdb' }
if (!$files -or $files.Name -contains 'WebFile.dll') { throw 'Expected Native AOT output' }
New-Item -ItemType Directory -Force -Path "$PSScriptRoot/dist" | Out-Null
if ((Test-Path -LiteralPath "$output/WebFile.dll") -or (Test-Path -LiteralPath "$output/libcoreclr.dylib")) {
    Move-Item -LiteralPath $output -Destination "$PSScriptRoot/obj/legacy-$Runtime-$([guid]::NewGuid())"
}
New-Item -ItemType Directory -Force -Path $output | Out-Null
foreach ($file in $files) {
    Move-Item -LiteralPath $file.FullName -Destination $output -Force
}
