$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$Project = Join-Path $ScriptDir "PulseBridge.Windows\PulseBridge.Windows.csproj"
$TempPublishDir = Join-Path $ScriptDir "bin\publish-win-x64"
$DistDir = Join-Path $RepoRoot "dist\windows"
$OutputExe = Join-Path $DistDir "PulseBridge.exe"

Write-Host "Publishing self-contained single-file win-x64 PulseBridge.exe..." -ForegroundColor Cyan

if (Test-Path $TempPublishDir) {
    Remove-Item -Recurse -Force $TempPublishDir
}

dotnet publish $Project `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $TempPublishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
$PublishedExe = Join-Path $TempPublishDir "PulseBridge.exe"
if (-not (Test-Path $PublishedExe)) {
    throw "Expected published executable not found at $PublishedExe"
}

Copy-Item -Force $PublishedExe $OutputExe
Write-Host "Published standalone executable to: $OutputExe" -ForegroundColor Green
