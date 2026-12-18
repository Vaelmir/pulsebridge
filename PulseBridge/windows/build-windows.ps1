$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Solution = Join-Path $ScriptDir "PulseBridge.Windows.sln"

Write-Host "Restoring and building PulseBridge Windows solution..." -ForegroundColor Cyan
dotnet restore $Solution
if ($LASTEXITCODE -ne 0) { throw "restore failed" }
dotnet build $Solution -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "build failed" }

Write-Host "Running PulseBridge.Core & protocol unit tests..." -ForegroundColor Cyan
dotnet test $Solution -c Release --no-build
if ($LASTEXITCODE -ne 0) { throw "tests failed" }

Write-Host "Windows build and tests succeeded." -ForegroundColor Green
