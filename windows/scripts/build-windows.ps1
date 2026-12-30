# 自动打包 Windows 发布 zip：编译单文件 exe + 32位 iNode 加密组件 + 提取本机厂家内核 + 安装脚本与使用说明
param(
  [string]$VendorDir = "C:\Program Files (x86)\UniVPN",
  [string]$Version = "1.0.0"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

# NuGet 缓存优先放 D 盘，避免占满系统盘
if ([string]::IsNullOrEmpty($env:NUGET_PACKAGES) -and (Test-Path "D:\")) {
  $env:NUGET_PACKAGES = "D:\nuget-cache\packages"
}

Push-Location "$PSScriptRoot\.."
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$PSScriptRoot\..\publish"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Pop-Location

# 使用全新干净暂存目录，避开任何被旧进程挂起句柄占用的目录
$stageBase = Join-Path $root ("build\stage_" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$pkgDir = Join-Path $stageBase "VPNSwitcher"
New-Item -ItemType Directory -Path "$pkgDir\kernel" -Force | Out-Null
Copy-Item "$PSScriptRoot\..\publish\VPNSwitcher.exe" $pkgDir

# 编译 32 位 iNode 密码加密小助手（iNode 的 inode_utility.dll 为 32 位，需独立 x86 进程加载）
$csc = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if (Test-Path $csc) {
  & $csc /nologo /platform:x86 /target:exe "/out:$pkgDir\INodeCrypto32.exe" "$PSScriptRoot\..\nativehelper\iNodeCrypto32.cs"
  if ($LASTEXITCODE -ne 0) { throw "compile INodeCrypto32.exe failed" }
} else {
  Write-Warning "未找到系统自带 csc.exe，未生成 INodeCrypto32.exe（新增 iNode 场景功能将不可用）"
}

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

$readmeLines = @(
  '===========================================================',
  '  UniVPN / iNode 超轻量无界面切换器 (VPN Switcher) - Windows 版',
  '===========================================================',
  '',
  '本软件特点：',
  '1. 只运行 UniVPN 厂家内核（UniVPNPromoteService + UniVPNCS），不启动官方界面；',
  '2. 支持 UniVPN 多个项目/多地址一键互斥切换（同一时间只有一个 UniVPN 项目在线）；',
  '3. 与 iNode 共存（iNode 走原有官方客户端方式连接）；',
  '4. 支持在托盘菜单直接新增 UniVPN 项目和 iNode 场景，无需打开官方界面配置；',
  '5. 安装包已内置 UniVPN 厂家内核二进制，未安装官方 UniVPN 也能使用。',
  '',
  '首次使用步骤：',
  '1. 将整个 VPNSwitcher 文件夹解压到固定位置（如桌面或 D 盘），不要只拷出单个 exe。',
  '2. 若本机从未装过官方 UniVPN：双击「安装内核服务.bat」（自动请求管理员权限）安装内核服务与 TAP 网卡；已装过官方 UniVPN 可跳过。',
  '3. 双击 VPNSwitcher.exe 启动托盘图标（任务栏右下角）。',
  '',
  '新增连接：',
  '- 托盘右键菜单选择「新增 UniVPN 项目…」或「新增 iNode 场景…」，在表单里填写名称、网关、账号、密码保存即可。',
  '- 新增 UniVPN 项目的密码由厂家内核加密写入 ProfileInfo，不落明文盘；若内核未在运行，保存后会自动回收临时内核。',
  '- 新增 iNode 场景会调用厂家 inode_utility.dll 加密密码（通过随包 32 位小组件 INodeCrypto32.exe），并弹出一次 UAC 管理员授权写入 iNode 配置目录；添加后可在官方 iNode 客户端里看到并连接该场景。',
  '- 旧配置也可通过「导入 UniVPN 配置备份(zip)」导入。',
  '',
  '命令行用法（支持脚本调用）：',
  '  VPNSwitcher.exe --cli --list             列出全部可用项目',
  '  VPNSwitcher.exe --connect 项目名          连接或切换指定项目',
  '  VPNSwitcher.exe --status                 查询 UniVPN 和 iNode 在线状态',
  '  VPNSwitcher.exe --disconnect             优雅断开 UniVPN 并回收内核',
  '  VPNSwitcher.exe --add-uni 名称 网关 账号 密码     直接新增 UniVPN 项目（密码填 - 从标准输入读）',
  '  VPNSwitcher.exe --add-inode 名称 网关 账号 密码   直接新增 iNode 场景（会弹 UAC 授权）',
  '',
  '注意事项：',
  '- 软件会在程序目录 .token-holder 下创建无窗口占位副本（文件名 UniVPN.exe）供厂家服务获取当前用户 token，断开连接或退出切换器时自动回收。',
  '- 若同时打开官方 UniVPN 界面和本切换器，两者会共用同一内核，请勿同时连接不同项目。'
)
[System.IO.File]::WriteAllText("$pkgDir\使用说明.txt", ($readmeLines -join "`r`n") + "`r`n", [System.Text.UTF8Encoding]::new($true))

$outDir = Join-Path $root "release-artifacts"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$zipPath = Join-Path $outDir "VPNSwitcher-$Version-win-x64.zip"
Compress-Archive -Path $pkgDir -DestinationPath $zipPath -CompressionLevel Optimal -Force
Write-Output "Done: $zipPath"
Write-Output "StageDir: $pkgDir"
