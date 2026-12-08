$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$SrcDir = Join-Path $ScriptDir 'src'
$AssetsDir = Join-Path $ScriptDir 'assets'
$DistDir = Join-Path $ScriptDir 'dist'
$OutExe = Join-Path $DistDir 'PICOSpacePro文件互传.exe'
$AppIco = Join-Path $AssetsDir 'app.ico'
$Csc = Join-Path ($env:WINDIR) 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $Csc)) {
    throw "未找到 .NET Framework 4.x 编译器：$Csc"
}

New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

$Sources = Get-ChildItem -Path $SrcDir -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName }
if ($Sources.Count -eq 0) {
    throw "未在 $SrcDir 中找到 C# 源码文件"
}

$ArgsList = @(
    '/nologo',
    '/utf8output',
    '/target:winexe',
    '/platform:x64',
    '/optimize+',
    ("/out:" + $OutExe),
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Web.Extensions.dll',
    '/reference:Microsoft.CSharp.dll'
)
if (Test-Path $AppIco) {
    $ArgsList += ("/win32icon:" + $AppIco)
}
$ArgsList += $Sources

Write-Host "Compiling $($Sources.Count) C# files -> $OutExe ..."
& $Csc @ArgsList
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码：$LASTEXITCODE"
}

$FileInfo = Get-Item $OutExe
$SizeKb = [Math]::Round($FileInfo.Length / 1024.0, 1)
Write-Host "Build succeeded: $OutExe ($SizeKb KB)"
