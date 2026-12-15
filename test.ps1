$ErrorActionPreference = 'Stop'
dotnet run --project "$PSScriptRoot/tests/ServerTests.csproj" -c Release
if ($LASTEXITCODE) { throw 'Tests failed' }
