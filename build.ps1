param([ValidateSet('win-x64','osx-x64','osx-arm64')][string]$Runtime='win-x64')
$ErrorActionPreference = 'Stop'
dotnet publish "$PSScriptRoot/WebFile.csproj" -c Release -r $Runtime --self-contained true -p:DebugType=None -o "$PSScriptRoot/dist/$Runtime"
if ($LASTEXITCODE) { throw 'Publish failed' }
