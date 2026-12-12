param(
  [switch]$CompileOnly,
  [string]$DeployTarget = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$srcFile = Join-Path $repoRoot "src\ArchonBatchUploadWPF.cs"
$manifestFile = Join-Path $repoRoot "assets\app.manifest"
$iconFile = Join-Path $repoRoot "assets\prism.ico"
$buildDir = Join-Path $repoRoot "build"
New-Item -ItemType Directory -Path $buildDir -Force | Out-Null

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpfLib = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$outExe = Join-Path $buildDir "Archon 批量上传.exe"

if (-not (Test-Path $srcFile)) { throw "Source not found: $srcFile" }

Write-Host "Compiling $srcFile ..."
& $csc /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 `
  "/win32manifest:$manifestFile" `
  "/win32icon:$iconFile" `
  "/resource:$iconFile,prism.ico" `
  "/lib:$wpfLib" `
  /r:PresentationFramework.dll,PresentationCore.dll,WindowsBase.dll,System.Xaml.dll,System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll,Microsoft.CSharp.dll `
  "/out:$outExe" `
  $srcFile

if ($LASTEXITCODE -ne 0) { throw "csc.exe failed with exit code $LASTEXITCODE" }
Write-Host "Compile OK: $outExe ($((Get-Item $outExe).Length) bytes)"

if ($CompileOnly -or [string]::IsNullOrWhiteSpace($DeployTarget)) { return }

if (Test-Path (Split-Path -Parent $DeployTarget)) {
  Copy-Item $outExe $DeployTarget -Force
  Write-Host "Deployed: $DeployTarget"
}
