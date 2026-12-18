$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Solution = Join-Path $ScriptDir "PulseBridge.Windows.sln"

Write-Host "Restoring and building PulseBridge Windows solution..." -ForegroundColor Cyan
dotnet restore $Solution
dotnet build $Solution -c Release --no-restore

Write-Host "Running PulseBridge.Core & protocol unit tests..." -ForegroundColor Cyan
dotnet test $Solution -c Release --no-build

Write-Host "Windows build and tests succeeded." -ForegroundColor Green
