$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$DistDir = Join-Path $ScriptDir 'dist'
$OutApk = Join-Path $DistDir 'PicoFileLink.apk'

$JavaHome = if ($env:JAVA_HOME) { $env:JAVA_HOME } else { 'C:\Program Files\Android\openjdk\jdk-21.0.8' }
$AndroidSdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } elseif ($env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT } else { Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
$GradleDistRoot = Join-Path $env:USERPROFILE '.gradle\wrapper\dists\gradle-8.10.2-bin'

$GradleBat = $null
if (Test-Path $GradleDistRoot) {
    foreach ($d in Get-ChildItem -Path $GradleDistRoot -Directory) {
        $cand = Join-Path $d.FullName 'gradle-8.10.2\bin\gradle.bat'
        if (Test-Path $cand) { $GradleBat = $cand; break }
    }
}
if (-not $GradleBat) {
    throw "未找到本地缓存的 Gradle 8.10.2：$GradleDistRoot"
}

$EscapedSdk = ($AndroidSdk -replace '\\', '\\') -replace ':', '\:'
Set-Content -Path (Join-Path $ScriptDir 'local.properties') -Value "sdk.dir=$EscapedSdk" -Encoding UTF8

# Ensure a stable Release signing keystore exists outside the repository
$KeyDir = Join-Path $env:USERPROFILE '.pico-file-link'
$KeystorePath = Join-Path $KeyDir 'release.keystore'
$KeyMetaPath = Join-Path $KeyDir 'keystore.pass'
$KeyAlias = 'picofilelink'

if (-not (Test-Path $KeystorePath)) {
    New-Item -ItemType Directory -Force -Path $KeyDir | Out-Null
    $Keytool = Join-Path $JavaHome 'bin\keytool.exe'
    if (-not (Test-Path $Keytool)) { $Keytool = 'keytool' }
    $RandBytes = New-Object byte[] 18
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($RandBytes)
    $Pass = [Convert]::ToBase64String($RandBytes) -replace '[^A-Za-z0-9]', ''
    if ($Pass.Length -lt 16) { $Pass = $Pass + 'PicoRelease2026' }
    Set-Content -Path $KeyMetaPath -Value $Pass -Encoding ASCII -NoNewline
    Write-Host "Generating local Release signing keystore -> $KeystorePath ..."
    & $Keytool -genkeypair -v -keystore $KeystorePath -storetype PKCS12 -alias $KeyAlias `
        -keyalg RSA -keysize 2048 -validity 10000 `
        -storepass $Pass -keypass $Pass `
        -dname "CN=PICOSpacePro FileLink, OU=OpenSource, O=XiaoMeng, L=CN, ST=CN, C=CN"
    if ($LASTEXITCODE -ne 0) {
        throw "生成 Release 签名证书失败"
    }
}
$StorePass = (Get-Content -Path $KeyMetaPath -Raw).Trim()
$EscapedKs = ($KeystorePath -replace '\\', '\\') -replace ':', '\:'
$SigningPropsContent = @"
storeFile=$EscapedKs
storePassword=$StorePass
keyAlias=$KeyAlias
keyPassword=$StorePass
"@
[System.IO.File]::WriteAllText((Join-Path $ScriptDir 'signing.properties'), $SigningPropsContent, (New-Object System.Text.UTF8Encoding($false)))

$env:JAVA_HOME = $JavaHome
$env:ANDROID_HOME = $AndroidSdk
$env:ANDROID_SDK_ROOT = $AndroidSdk

Push-Location $ScriptDir
try {
    $GradleArgs = @(':app:assembleRelease', '--no-daemon', '--offline')
    Write-Host "Building signed Release VR APK with Gradle 8.10.2 (offline)..."
    & cmd.exe /c "`"$GradleBat`" $($GradleArgs -join ' ')"
    if ($LASTEXITCODE -ne 0) {
        throw "VR Release APK 构建失败，退出码：$LASTEXITCODE"
    }
} finally {
    Pop-Location
}

$BuiltApk = Join-Path $ScriptDir 'app\build\outputs\apk\release\app-release.apk'
if (-not (Test-Path $BuiltApk)) {
    throw "未找到生成的 Release APK：$BuiltApk"
}

New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
Copy-Item -Force $BuiltApk $OutApk
$Mb = [Math]::Round((Get-Item $OutApk).Length / 1MB, 2)
Write-Host "Build succeeded (Release signed): $OutApk ($Mb MB)"
