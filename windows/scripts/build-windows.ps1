# 自动打包 Windows 发布 zip：单文件 exe + 32位 iNode 密码组件 + 内置 UniVPN 内核 + 内置 iNode 无界面内核（干净配置骨架）
param(
  [string]$VendorDir = "C:\Program Files (x86)\UniVPN",
  [string]$INodeVendorDir = "C:\Program Files (x86)\iNode\iNode Client",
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

# 编译 32 位 iNode 密码加解密小助手（iNode 的 inode_utility.dll 为 32 位，需独立 x86 进程加载）
$csc = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if (Test-Path $csc) {
  & $csc /nologo /platform:x86 /target:exe "/out:$pkgDir\INodeCrypto32.exe" "$PSScriptRoot\..\nativehelper\iNodeCrypto32.cs"
  if ($LASTEXITCODE -ne 0) { throw "compile INodeCrypto32.exe failed" }
} else {
  throw "未找到系统自带 csc.exe，无法生成 INodeCrypto32.exe"
}

# ---------------- UniVPN 内核 ----------------
foreach ($sub in 'promote','serviceclient') {
  robocopy "$VendorDir\$sub" "$pkgDir\kernel\$sub" /E /XF *.log /XD log logs /NFL /NDL /NJH /NJS | Out-Null
}
robocopy "$VendorDir\driver\ev" "$pkgDir\kernel\driver\ev" /E /NFL /NDL /NJH /NJS | Out-Null

# 写出厂空白 sysconfig.ini（绝不把本机私人 Session/账号打包进去）
$cleanSysConfig = @"
[GLOBAL]
ClientName = UniVPN
ClientVersion = 10781.19.0.1009
ClientCustomized = false
ClientLogLevel = 1

[PROXY]
ProxyType = 0
ProxyAddr = 
ProxyPort = 0
ProxyUser = 
ProxyInfo = 

[ADVANCED]
ClientDetectLatestVersion = 1
ClientAutoBoot = 0
ClientLanguageID = 0
ClientServerCheck = 1
ClientShowLogFlag = 0
ClientLastAccessSession = 
ClientSwitchNetwork = 0
ClientTcpBufferSize = 0
ClientMtuValue = 0
ClientReConnectTimeValue = 0
"@
[System.IO.File]::WriteAllText("$pkgDir\kernel\sysconfig.ini", $cleanSysConfig, [System.Text.Encoding]::GetEncoding(936))

# ---------------- iNode 无界面内核 ----------------
$inoPkg = "$pkgDir\inode-kernel"
New-Item -ItemType Directory -Path $inoPkg -Force | Out-Null

if (-not (Test-Path (Join-Path $INodeVendorDir "iNodeCmn.exe"))) {
  throw "未找到厂家 iNode 内核目录：$INodeVendorDir（本机需装有官方 iNode 以便打包时抽取内核）"
}

# 无界面后台守护 + 认证 + SSL VPN + 配置/加密 + 命令行通道 的最小闭包文件
$inoCoreFiles = @(
  'iNodeMon.exe', 'iNodeCmn.exe', 'iNodeSslvpn.exe', 'iNodeSec.exe', 'iNodeImg.exe', 'iNodeCmd.exe',
  'inode_utility.dll', 'inode_utility.dll', 'iNodeUtil.dll', 'inodelog.dll',
  'ACE.dll', 'ACE_SSL.dll', 'BugTrap.dll', 'cppasn1.dll', 'imf.dll', 'libeay32.dll', 'ssleay32.dll', 'OAgentHlp.dll', 'W32N55.dll',
  'msvcr100.dll', 'msvcp100.dll', 'msxml4.dll', 'msxml4r.dll',
  'installVirtualNic.exe', 'netvmini.inf', 'inodevnic.sys', 'inodevnic.cat'
) | Select-Object -Unique
foreach ($f in $inoCoreFiles) {
  $src = Join-Path $INodeVendorDir $f
  if (Test-Path $src) { Copy-Item $src $inoPkg }
}
# 辅助 DLL（部分功能运行时动态加载，带上以防缺库）
foreach ($extra in 'appenddata.dll','inodeauthapi.dll') {
  $src = Join-Path $INodeVendorDir $extra
  if (Test-Path $src) { Copy-Item $src $inoPkg }
}

# 资源文件与配置日志骨架（不含任何日志文件）
if (Test-Path "$INodeVendorDir\Resources") {
  robocopy "$INodeVendorDir\Resources" "$inoPkg\Resources" /E /NFL /NDL /NJH /NJS | Out-Null
}
New-Item -ItemType Directory -Path "$inoPkg\conf\log" -Force | Out-Null
if (Test-Path "$INodeVendorDir\conf\imf.cfg") { Copy-Item "$INodeVendorDir\conf\imf.cfg" "$inoPkg\conf\imf.cfg" }
New-Item -ItemType Directory -Path "$inoPkg\Log" -Force | Out-Null

# 虚拟网卡过滤驱动（Pcandis6 x64 一套完整文件，含官方 ProtInstall.exe）
$pcaSrc = Join-Path $INodeVendorDir "Pcandis6\driver64"
if (Test-Path $pcaSrc) {
  robocopy $pcaSrc "$inoPkg\Pcandis6\driver64" /E /NFL /NDL /NJH /NJS | Out-Null
}
# 部分安装路径按 virtual nic driver 子目录查找网卡驱动，附带一份小体积驱动备份
if (Test-Path "$INodeVendorDir\virtual nic driver") {
  robocopy "$INodeVendorDir\virtual nic driver" "$inoPkg\virtual nic driver" /E /NFL /NDL /NJH /NJS | Out-Null
}

# 干净 Data 目录：只保留协议默认骨架，无任何个人场景、网关、账号或密码
$inoData = "$inoPkg\Data"
New-Item -ItemType Directory -Path "$inoData\7000" -Force | Out-Null
$proto = Get-Content "$INodeVendorDir\Data\proto_cfg.ini" -Raw -Encoding Default
$proto = [regex]::Replace($proto, '(?m)^DAMRegRemindDays=.*$', 'DAMRegRemindDays=')
$proto = [regex]::Replace($proto, '(?m)^DAMRegRemindStamp=.*$', 'DAMRegRemindStamp=')
# 删除厂家记录的最近认证网关 IP 历史段 [AuthTime]
$proto = [regex]::Replace($proto, '(?ms)^\[AuthTime\]\s*\r?\n.*?(?=^\[|\z)', '')
[System.IO.File]::WriteAllText("$inoData\proto_cfg.ini", $proto, [System.Text.Encoding]::GetEncoding(936))

foreach ($f in 'disable.xml','SucAutoRun.cfg','WAV.ini') {
  if (Test-Path "$INodeVendorDir\Data\$f") { Copy-Item "$INodeVendorDir\Data\$f" "$inoData\" }
}
# 放置厂家 main_cfg.dat 结构模板（首次运行时程序会把其中日志路径改写为实际解压目录）
if (Test-Path "$INodeVendorDir\Data\main_cfg.dat") {
  Copy-Item "$INodeVendorDir\Data\main_cfg.dat" "$inoData\main_cfg.dat"
}
[System.IO.File]::WriteAllText("$inoData\conn_cfg.ini", "[7000]`r`nCfgSum=0`r`n[1100]`r`nCfgSum=0`r`n", [System.Text.Encoding]::GetEncoding(936))
$cleanUserCfg = @"
[SysInfo]
bDomainSupp=1
[MainInfo]
[LocalMngCenterIP]
LicMngCenterIp=
[MsgAuthServInfo]
MsgAuthServIP=
MsgAuthServPort=0
[SimAuthServInfo]
SimAuthServIP=
SimAuthServPort=0
"@
[System.IO.File]::WriteAllText("$inoData\iNodeUserCfg.ini", $cleanUserCfg, [System.Text.Encoding]::GetEncoding(936))
$cleanLoc = "<?xml version=`"1.0`" encoding=`"UTF-8`"?>`r`n<locations>`r`n  <currlocation></currlocation>`r`n</locations>`r`n"
[System.IO.File]::WriteAllText("$inoData\locations.xml", $cleanLoc, [System.Text.UTF8Encoding]::new($false))

# ---------------- 启动脚本与使用说明（不再需要安装内核脚本） ----------------
$startBat = "@echo off`r`nstart `"`" `"%~dp0VPNSwitcher.exe`"`r`n"
[System.IO.File]::WriteAllText("$pkgDir\启动VPN切换器.bat", $startBat, [System.Text.Encoding]::GetEncoding(936))

$readmeLines = @(
  '===========================================================',
  '  UniVPN / iNode 超轻量无界面切换器 (VPN Switcher) - Windows 版',
  '===========================================================',
  '',
  '本软件特点：',
  '1. 安装包同时内置 UniVPN 与 iNode 无界面内核，无需安装官方客户端界面也能使用；',
  '2. 只运行厂家后台内核（UniVPNCS / iNodeCmn 等），不启动任何厂家界面窗口；',
  '3. 支持 UniVPN 多个项目一键互斥切换，同时 iNode 可与 UniVPN 同时在线、互不干扰；',
  '3.1 连接/断开时屏幕右下角弹出悬浮过渡卡片：旋转进度动画、完成后弹性成功/失败提示并自动淡出（不抢焦点、不挡鼠标）；',
  '4. 支持在托盘菜单直接新增 UniVPN 项目和 iNode 场景，密码由厂家库加密/解密；',
  '5. 免脚本安装：首次需要内核服务/驱动时，程序自动弹一次系统 UAC 授权，在后台静默完成服务注册、虚拟网卡安装与免重复授权配置，不再需要手动执行任何 .bat 安装脚本。',
  '',
  '快速开始：',
  '1. 将整个 VPNSwitcher 文件夹完整解压到固定且当前用户可写的位置（如桌面或 D:\VPNSwitcher），不要只拷出单个 exe。',
  '2. 双击 VPNSwitcher.exe 启动托盘图标（任务栏右下角）。',
  '3. 在托盘右键菜单点击「安装/修复内核服务与驱动（一次 UAC）…」，或在首次连接 / 新增场景时程序自动弹出一次系统 UAC 授权。',
  '4. 未装过官方 iNode 的机器，内核会自动安装包内 iNode 服务（INODE_SVR_SERVICE）和虚拟网卡；已装官方 iNode 且服务正常时会优先沿用现有 iNode 后台服务。',
  '',
  '新增与连接：',
  '- 托盘菜单选择「新增 UniVPN 项目…」或「新增 iNode 场景…」，填写名称、网关、账号、密码即可。',
  '- UniVPN 项目：在菜单点击项目名一键连接/切换；同一时间仅一个 UniVPN 项目在线。',
  '- iNode 场景：在菜单点击场景名直接无界面连接；再次点击或点「断开 iNode」断开。密码仅经厂家 inode_utility.dll 加解密后存放在 iNode 的 <N>cfg.xml 中，不额外落明文文件。',
  '- 如果本机已安装官方 iNode 且其后台服务已接管，新增的场景也会写入该服务对应的 Data 目录，并自动重启 iNode 后台服务使其立即生效（不影响 UniVPN）。',
  '- 旧 UniVPN 配置也可通过「导入 UniVPN 配置备份(zip)」导入。',
  '',
  '命令行用法（支持脚本调用）：',
  '  VPNSwitcher.exe --cli --list                      列出 UniVPN 项目',
  '  VPNSwitcher.exe --connect 项目名                   连接/切换 UniVPN 项目',
  '  VPNSwitcher.exe --disconnect                      断开 UniVPN',
  '  VPNSwitcher.exe --inode-list                      列出 iNode 场景',
  '  VPNSwitcher.exe --inode-connect 场景名             无界面连接 iNode 场景',
  '  VPNSwitcher.exe --inode-disconnect                无界面断开 iNode',
  '  VPNSwitcher.exe --status                          查询 UniVPN 与 iNode 状态',
  '  VPNSwitcher.exe --setup-kernels                   一次 UAC 安装/修复双内核服务与驱动',
  '  VPNSwitcher.exe --add-uni 名称 网关 账号 密码       直接新增 UniVPN 项目（密码填 - 从标准输入读）',
  '  VPNSwitcher.exe --add-inode 名称 网关 账号 密码     直接新增 iNode 场景',
  '',
  '注意事项：',
  '- 软件会在程序目录 .token-holder 下创建无窗口占位副本（文件名 UniVPN.exe）供厂家 UniVPN 服务获取当前用户 token，断开或退出时自动回收。',
  '- iNode 无界面控制通过程序在首次授权时注册的常驻高权限内核代理（命名管道通信、登录自启）直接调用厂家 iNodeCmd.exe 完成，平时连接/断开不再冷启动 PowerShell 或反复弹 UAC，也不需要 iNode 窗口常驻。',
  '- 若同时打开厂家官方界面和本切换器，两者共用同一后台服务，请勿同时连接不同项目。'
)
[System.IO.File]::WriteAllText("$pkgDir\使用说明.txt", ($readmeLines -join "`r`n") + "`r`n", [System.Text.UTF8Encoding]::new($true))

$outDir = Join-Path $root "release-artifacts"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$zipPath = Join-Path $outDir "VPNSwitcher-$Version-win-x64.zip"
Compress-Archive -Path $pkgDir -DestinationPath $zipPath -CompressionLevel Optimal -Force
Write-Output "Done: $zipPath"
Write-Output "StageDir: $pkgDir"
