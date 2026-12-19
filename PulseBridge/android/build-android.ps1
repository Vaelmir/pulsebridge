$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$DistDir = Join-Path $RepoRoot "dist\android"
$TargetDebugApk = Join-Path $DistDir "PulseBridge-debug.apk"
$TargetReleaseApk = Join-Path $DistDir "PulseBridge.apk"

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
    if ($LASTEXITCODE -ne 0) { throw "debug unit tests failed" }
    if (Test-Path ".\keystore.properties") {
        & $GradleCmd :app:testReleaseUnitTest
        if ($LASTEXITCODE -ne 0) { throw "release unit tests failed" }
    }

    if (Test-Path ".\keystore.properties") {
        Write-Host "Building signed release APK..." -ForegroundColor Cyan
        & $GradleCmd :app:assembleRelease
        if ($LASTEXITCODE -ne 0) { throw "release APK build failed" }

        $BuiltApk = Join-Path $ScriptDir "app\build\outputs\apk\release\app-release.apk"
        if (-not (Test-Path $BuiltApk)) {
            throw "Expected signed release APK not found at $BuiltApk"
        }

        New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
        Copy-Item -Force $BuiltApk $TargetReleaseApk
        Write-Host "Copied signed release APK to: $TargetReleaseApk" -ForegroundColor Green
    } else {
        Write-Host "Building Android debug APK..." -ForegroundColor Cyan
        & $GradleCmd :app:assembleDebug
        if ($LASTEXITCODE -ne 0) { throw "debug APK build failed" }

        $BuiltApk = Join-Path $ScriptDir "app\build\outputs\apk\debug\app-debug.apk"
        if (-not (Test-Path $BuiltApk)) {
            throw "Expected APK not found at $BuiltApk"
        }

        New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
        Copy-Item -Force $BuiltApk $TargetDebugApk
        Write-Host "Copied debug APK to: $TargetDebugApk" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}