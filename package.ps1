param([string]$Runtime='win-x64',[string]$ToolDirectory)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/build.ps1" -Runtime $Runtime
$publish = "$PSScriptRoot/dist/$Runtime"
$archive = "$PSScriptRoot/dist/WebFile-$Runtime.zip"
if ($Runtime -eq 'win-x64') {
    Copy-Item "$PSScriptRoot/README.md","$PSScriptRoot/assets/NOTICE.md" -Destination $publish -Force
    Compress-Archive -Path "$publish/*" -DestinationPath $archive -Force
    if ($ToolDirectory) {
        New-Item -ItemType Directory -Force -Path $ToolDirectory | Out-Null
        Copy-Item "$publish/*" -Destination $ToolDirectory -Recurse -Force
    }
} else {
    & /bin/bash "$PSScriptRoot/assets/package-mac.sh" $Runtime
    if ($LASTEXITCODE) { throw 'Mac packaging failed' }
}
Get-Item $archive
