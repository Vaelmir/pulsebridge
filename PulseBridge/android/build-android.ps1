$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$DistDir = Join-Path $RepoRoot "dist\android"
$TargetDebugApk = Join-Path $DistDir "PulseBridge-debug.apk"

Push-Location $ScriptDir
try {
    $GradleCmd = $null
    if (Test-Path ".\gradlew.bat") {
        $GradleCmd = ".\gradlew.bat"
    } elseif (Get-Command gradle -ErrorAction SilentlyContinue) {
        $GradleCmd = "gradle"
    } else {
        throw "Neither gradlew.bat nor global 'gradle' was found. Install Gradle or Android Studio and run 'gradle wrapper' in $ScriptDir."
    }

    Write-Host "Running Android unit tests..." -ForegroundColor Cyan
    & $GradleCmd :app:testDebugUnitTest

    Write-Host "Building Android debug APK..." -ForegroundColor Cyan
    & $GradleCmd :app:assembleDebug

    $BuiltApk = Join-Path $ScriptDir "app\build\outputs\apk\debug\app-debug.apk"
    if (-not (Test-Path $BuiltApk)) {
        throw "Expected APK not found at $BuiltApk"
    }

    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
    Copy-Item -Force $BuiltApk $TargetDebugApk
    Write-Host "Copied debug APK to: $TargetDebugApk" -ForegroundColor Green
}
finally {
    Pop-Location
}
