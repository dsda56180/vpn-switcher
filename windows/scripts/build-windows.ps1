# 自动打包 Windows 发布 zip：编译单文件 exe + 提取本机厂家内核 + 干净出厂模板 + 安装脚本
param(
  [string]$VendorDir = "C:\Program Files (x86)\UniVPN",
  [string]$Version = "1.0.0"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

Push-Location "$PSScriptRoot\.."
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$PSScriptRoot\..\publish"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Pop-Location

$buildRoot = Join-Path $root "build\win"
$pkgDir = Join-Path $buildRoot "VPNSwitcher"
if (Test-Path $buildRoot) { Remove-Item $buildRoot -Recurse -Force }
New-Item -ItemType Directory -Path "$pkgDir\kernel" -Force | Out-Null
Copy-Item "$PSScriptRoot\..\publish\VPNSwitcher.exe" $pkgDir

foreach ($sub in 'promote','serviceclient') {
  robocopy "$VendorDir\$sub" "$pkgDir\kernel\$sub" /E /XF *.log /XD log logs /NFL /NDL /NJH /NJS | Out-Null
}
robocopy "$VendorDir\driver\ev" "$pkgDir\kernel\driver\ev" /E /NFL /NDL /NJH /NJS | Out-Null
Copy-Item "$VendorDir\sysconfig.ini" "$pkgDir\kernel\sysconfig.ini"

$lines = @(
  '@echo off',
  'chcp 936 >nul',
  'title 安装 UniVPN 无界面内核服务与虚拟网卡',
  'cd /d "%~dp0"',
  'net session >nul 2>&1',
  'if errorlevel 1 (',
  '  echo [提示] 正在请求管理员权限...',
  '  powershell -Command "Start-Process -FilePath ''%~f0'' -Verb RunAs"',
  '  exit /b',
  ')',
  'pushd "%~dp0kernel\promote"',
  '.\UniVPNPromoteService.exe -i',
  '.\UniVPNPromoteService.exe -r',
  'popd',
  'pushd "%~dp0kernel\driver\ev"',
  '.\tapinstall.exe install OemVista.inf tap0901',
  'popd',
  'sc start UniVPNService >nul 2>&1',
  'echo 安装完成！现在可以直接双击 VPNSwitcher.exe 使用。',
  'pause'
)
[System.IO.File]::WriteAllText("$pkgDir\安装内核服务.bat", ($lines -join "`r`n") + "`r`n", [System.Text.Encoding]::GetEncoding(936))
$startBat = "@echo off`r`nstart `"`" `"%~dp0VPNSwitcher.exe`"`r`n"
[System.IO.File]::WriteAllText("$pkgDir\启动VPN切换器.bat", $startBat, [System.Text.Encoding]::GetEncoding(936))

$outDir = Join-Path $root "release-artifacts"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$zipPath = Join-Path $outDir "VPNSwitcher-$Version-win-x64.zip"
Compress-Archive -Path $pkgDir -DestinationPath $zipPath -CompressionLevel Optimal -Force
Write-Output "Done: $zipPath"
