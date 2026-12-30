# VPN Switcher（UniVPN / iNode 无界面超轻量切换器）

一个 **macOS 菜单栏 / Windows 系统托盘**的超轻量 VPN 切换工具：
只运行 UniVPN **厂家内核**（不启动官方界面），支持 **UniVPN 多个项目/多地址一键互斥切换**，同时与 **iNode** 完全共存（两者可同时在线，互不干扰）。

## 主要特性

- **只跑内核，不跑界面**：直接通过本地 socket RPC 驱动厂家自身的 `UniVPNCS` 内核，无官方 UI、无内存注入、无 Hook。
- **UniVPN 多项目原地切换**：多个项目配置之间点击一次即可切换（同一时刻只在线一个 UniVPN 项目，避免路由冲突），实测切换约 10–15 秒，全程内核进程复用。
- **与 iNode 同时在线**：
  - **macOS**：直接通过 iNode 本地命名管道协议（`/tmp/iNode/iNodeCmn`）向系统后台认证服务 `AuthenMngService` 发送连接/切换/登出指令，并用本机 UDP `50001` 查询实时状态。**完全不需要启动 iNode 官方界面（`iNodeTray`）**，不模拟鼠标点击窗口，**也不需要辅助功能权限或管理员密码**；场景密码在内存中调用 iNode 自带 `libiNodeUtility.dylib` 的导出函数解密，不落盘、不外传。
  - **Windows**：直接驱动厂家无界面内核 `iNodeMon` / `iNodeCmn` / `iNodeSslvpn`，通过厂家命令行接口 `iNodeCmd` 完成认证与下线；场景密码调用厂家 `inode_utility.dll`（`utl_decrpt`）在内存中解密后作为参数传给后台，不启动 `iNode Client.exe` 官方界面，也不需要管理员密码反复确认（首次通过计划任务自举一次 UAC 授权）。官方界面仅作为可选项保留（用于证书/硬件 Key/门户网页认证等特殊场景）。
  - 注意共存网段：如果某个 UniVPN 项目下发的内网路由/IP 与 iNode 隧道网段重叠（例如两边都分配 `10.0.6.0/24`），两边都会连上但重叠网段路由会冲突；选择网段互不重叠的 UniVPN 项目（例如 `192.168.x.x` 地址池的项目）即可与 iNode 同时稳定在线。
- **安装包已集成厂家双内核二进制**：zip / 安装包内已同时内置 **UniVPN**（`UniVPNCS` + 服务程序 + TAP 驱动）和 **iNode**（`iNodeMon`/`iNodeCmn`/`iNodeSslvpn` 等 18 个核心运行文件 + 虚拟网卡与过滤驱动 + 干净配置骨架，剔除全部 Qt/界面依赖与个人数据）。
  - **Windows 免脚本自举**：不需要运行任何安装 `.bat`，也不需要预先安装官方 UniVPN 或 iNode 客户端。首次连接内核或新增场景时，程序检测到服务/网卡/执行计划任务缺失，会自动弹**一次系统 UAC** 由本程序提权副本直接完成注册与驱动安装（也可在托盘菜单主动点「安装/修复内核服务与驱动（一次 UAC）…」）。
- **跨平台配置备份互导**：支持导出/导入配置 zip（`sysconfig.ini` + `key.ini` + `config/*.ini`），Windows 的 GB18030 编码与 macOS 的 UTF-8 编码自动转换。
- **直接在切换器中新增连接（macOS 与 Windows 均支持）**：不用打开官方客户端界面，就能在菜单栏/托盘切换器里新增 **UniVPN 项目** 或 **iNode 场景**。
  - **UniVPN**：自动写网关 `config/*.ini` 与会话槽位，密码通过厂家内核 `UniVPNCS` 官方接口加密成 `ProfileInfo` 落盘（全程不在磁盘留下明文密码）；新增时若内核未在运行，保存后会自动退出内核不驻留后台。
  - **iNode（macOS）**：自动分配新场景编号 `coid`，密码调用 iNode 自带 `libiNodeUtility.dylib` 加密库写入新 `<coid>.icnf`，并更新 `locations.xml`，保存后立即可无界面连接（需本机 iNode 后台认证服务已安装运行）。
  - **iNode（Windows）**：自动分配新场景编号 `coIdent`（`7003` 起）与 `<N>cfg.xml`，密码通过随包 32 位小组件 `INodeCrypto32.exe` 调用厂家 `inode_utility.dll`（`utl_encrpt`）加密并自校验，临时文件只保存密文；写入 iNode 内核 `Data` 目录时弹一次 **UAC 管理员授权**（若内核未就绪会先在提权流程里完成服务注册）。**添加后直接可在本切换器菜单或命令行无界面连接，无需打开官方客户端**。

- **自带隐私清理**：安装包只带出厂空白模板，绝不包含任何个人账号、密码密文或公司网关配置；账号配置来自你自己本机已有配置或自行导入的备份 zip。

## 下载安装（Releases）

前往仓库 [Releases](../../releases) 页面下载对应平台安装包：

| 平台 | 文件 | 说明 |
| --- | --- | --- |
| Windows 10/11 x64 | `VPNSwitcher-1.0.0-win-x64.zip` | 自包含单文件 exe（内嵌 .NET 9 运行时）+ UniVPN 与 iNode 双厂家无界面内核 + TAP/虚拟网卡驱动 |
| macOS (Apple Silicon / Intel 按打包版本) | `VPNSwitcher-1.0.0-macOS.pkg` | 标准安装包，把自研 App 与厂家内核一起安装到系统目录 |
| macOS 绿色版 | `VPNSwitcher-1.0.0-macOS.zip` | `VPN切换器.app`，首次运行自动释放内置内核到系统目录 |

### Windows 使用步骤
1. 将 zip 整个解压到固定目录（例如 `D:\VPNSwitcher` 或 `%LOCALAPPDATA%\Programs\VPNSwitcher`），**不要只单独拷出 `VPNSwitcher.exe`**，也不要在使用中移动或删除 `kernel\` 与 `inode-kernel\` 目录（厂家内核服务从该目录常驻运行）。
2. 双击 `VPNSwitcher.exe` 启动托盘切换器（无需运行任何安装脚本）。
3. 首次使用内核功能时会弹**一次 UAC 系统管理员授权**（用于安装/注册 UniVPNService 与 TAP 网卡、iNode `INODE_SVR_SERVICE` 虚拟网卡及免 UAC 执行任务 `VPNSwitcherINodeRunner`）。授权完成后，后续日常连接、切换、断开均**不再弹 UAC**。也可提前点击托盘菜单「安装/修复内核服务与驱动（一次 UAC）…」一次性配好。
4. 托盘与菜单说明：
   - 托盘圆点变绿 = UniVPN 或 iNode 任一在线；变灰 = 未连接。
   - UniVPN 菜单区：点击任意项目连接或原地切换，点击带 `✔` 的当前项目即断开。
   - iNode 菜单区：直接列出本地全部场景，点击即无界面连接，再次点击当前在线场景或点「断开 iNode」即下线。
   - 菜单内提供 **新增 UniVPN 项目… / 新增 iNode 场景…**（iNode 写入 `Data` 时会弹一次 UAC）、`导出/导入配置备份 zip`、`开机自动启动`，以及可选项「打开官方 iNode 界面（可选）」（仅当本机装过官方客户端时显示）。
5. 兼容说明：Windows 无界面 iNode 面向标准 **SSL VPN 用户名+密码** 场景（proto 7000）；如果单位网关强制要求门户网页验证码、短信二次认证或 USB Key 证书认证，仍可使用可选入口打开官方界面处理。
6. 共存网段提醒：UniVPN 与 iNode 可以同时在线，但如果两边下发的内网网段重叠会导致路由冲突，请选择地址池网段互不重叠的项目同时使用。

### macOS 使用步骤
1. 下载 `.pkg` 并双击安装（安装过程会请求一次系统管理员密码，用于把厂家内核以安全权限安装到 `/usr/local/libexec/univpn-core`）。
2. 打开 `VPN切换器.app`（如提示未签名，可在“系统设置 → 隐私与安全性”中允许打开），顶部菜单栏出现图标。
3. 第一次使用：菜单中选择 **导入配置**（导入之前用官方 UniVPN 或从 Windows 切换器导出的配置 zip），或在菜单中选择已识别出的本地配置项目。
4. macOS 菜单内可直接一键连接/切换/断开 iNode 场景（无界面内核直控）；两者互不抢占，可同时在线。
5. 菜单底部点击 **新增 iNode 连接…** 或 **新增 UniVPN 连接…** 可弹出表单直接录入名称、网关地址（支持 `IP:端口` 或域名，UniVPN 默认端口 `10443`、iNode 默认端口 `10444`）、用户名和密码；保存成功即出现在上方列表中，无需启动官方界面。

## 命令行用法

### Windows
在非交互式终端/PowerShell 中建议统一加 `--cli` 前缀，确保控制台输出完整回显：
```bat
VPNSwitcher.exe --cli --list             列出所有 UniVPN 可用项目（Session 序号 / 配置名 / 用户名）
VPNSwitcher.exe --cli --connect 广州     连接或切换到指定 UniVPN 项目（支持序号、配置名、项目名、用户名）
VPNSwitcher.exe --cli --disconnect       优雅断开 UniVPN 并回收内核与占位进程
VPNSwitcher.exe --cli --inode-list       列出本地全部 iNode 场景（coIdent / 场景名 / 用户名 / 网关）
VPNSwitcher.exe --cli --inode-connect <场景名>   无界面连接 iNode 场景（日常连接免 UAC）
VPNSwitcher.exe --cli --inode-disconnect         无界面断开 iNode（不影响 UniVPN）
VPNSwitcher.exe --cli --status           查看 UniVPN 和 iNode 实时状态与最近操作提示
VPNSwitcher.exe --cli --setup-kernels    手动触发一次 UAC 安装/修复双内核服务、网卡与执行计划任务
VPNSwitcher.exe --add-uni <名称> <网关[:端口]> <用户名> <密码|->      直接新增 UniVPN 项目
VPNSwitcher.exe --add-inode <名称> <网关[:端口]> <用户名> <密码|->    直接新增 iNode 场景（写 Data 时弹一次 UAC）
```
密码参数填 `-` 从标准输入读入，例如：`echo 密码 | VPNSwitcher.exe --add-uni 新项目 vpn.example.com:10443 myuser -`。

### macOS
`.pkg` 安装后会自动链接命令行工具 `/usr/local/bin/vpnctl`（UniVPN 控制指令通过常驻菜单栏 App 执行，隧道不会因命令结束而中断）：
```bash
vpnctl --status                 查看 iNode 场景、UniVPN 状态与所有会话列表
vpnctl --uni 4                  按序号或配置名或用户名连接 UniVPN（例如 --uni 4 或 --uni 广州.ini）
vpnctl --uni-disconnect         优雅断开 UniVPN 并退出内核
vpnctl --inode <场景名|coid>    连接指定 iNode 场景（内核直控，无需官方窗口/菜单栏 App 常驻，约 4–5 秒上线）
vpnctl --inode-disconnect       断开 iNode（无界面直控）
vpnctl --add-inode <名称> <网关[:端口]> <用户名> <密码>    直接新增 iNode 场景
vpnctl --add-uni <名称> <网关[:端口]> <用户名> <密码>      直接新增 UniVPN 项目
```
密码参数填 `-` 可从标准输入读入密码，避免留在终端历史与进程参数中，例如：
```bash
read -s VPNPW && echo "$VPNPW" | vpnctl --add-uni 新项目A vpn.example.com:10443 myuser - && unset VPNPW
```
另外绿色版 zip 内 App 的 `Contents/Resources/vpnctl` 也可直接使用。

## 工作原理简述
- **Windows**：向本机 `UniVPNService`（`127.0.0.1:29190`）发送 S0 启动请求拿到 CS 监听端口，通过 S1/S2 通道发送本地 RPC（配置读取 `(9,6)` 用 GBK 编码的配置名、线路选择 `(1,18)`、登录 `(3,5)`、隧道启动 CNEM `(5,10)`、登出 `(3,8)`）。厂家 PromoteService 在拉起内核前会查找名为 `UniVPN.exe` 的用户进程复制其登录 token；切换器在程序目录 `.token-holder/` 下生成自身的一个无窗口副本承担该角色（断开/退出时自动回收），从而避免拉起官方界面，也保证 CS 以当前用户身份读取 `%APPDATA%\UniVPN` 下的配置。
- **macOS**：厂家 `UniVPNPromoteService` + setuid root 的 `UniVPNCS` 抽离到 `/usr/local/libexec/univpn-core`，通过同样的本地 socket 协议驱动，菜单栏 App 常驻管理状态与互斥切换。
- **Windows iNode 无界面**：厂家 `iNodeCmd.exe` 非管理员运行时会在 `Global\` 事件命名空间和 HKLM 注册表写入处因权限不足返回 `C1004`，因此在首次一次 UAC 时注册一个以当前用户最高权限运行的计划任务 `VPNSwitcherINodeRunner`。日常连接/断开时，切换器把请求参数（场景 `-s`、连接 `-c`、账号 `-u`、GBK 密码 Base64 `-p` 等）写成 JSON 投入本地队列目录，通过普通权限 `schtasks /Run` 触发后台脚本调用 `iNodeCmd` 并回读结果与 `result.ini`（每次执行前先清理旧 `result.ini` 避免误判），全程不弹 UAC、不启动官方界面。密码解密使用 32 位辅助进程加载厂家 `inode_utility.dll` 的 `utl_decrpt` 完成。
- **macOS iNode 无界面**：连接走本地命名管道协议（`msgId=5`，下发 `_SslvpnUser` 认证结构体），解密 `.icnf` 中的 `PASSWORD` 使用厂家 `libiNodeUtility.dylib` 的 `utl_decrpt`。无界面模式下厂家库投递的 EAD 安全检查消息会因检测不到官方界面进程而长期占用 NPIPE 工作线程池，切换器在连接期间用一个极轻量的 `sleep` 副本进程（仅进程名匹配厂家检查条件、不加载任何界面、0 CPU，断开后数秒自动退出）让该检查快速跳过，保证线程池始终可用。断开则走厂家命令行工具使用的本地 UDP 控制通道（`127.0.0.1:50001` 登出消息），由后台独立线程直接停止隧道并按候选内部连接编号覆盖投递，即使内部连接编号与场景号不一致或管道队列繁忙也能稳定下线。

## 自行编译

- **Windows**：需要 .NET SDK 9 和本机已安装的官方 UniVPN / iNode（脚本会自动从中提取双内核闭包、剔除 Qt/日志/个人配置并加密消毒 `proto_cfg.ini` 等模板）：
  ```powershell
  powershell -ExecutionPolicy Bypass -File windows\scripts\build-windows.ps1
  # 非默认安装路径时：
  # .\windows\scripts\build-windows.ps1 -VendorDir "D:\UniVPN" -INodeVendorDir "D:\iNode\iNode Client"
  ```
  产物输出到 `release-artifacts/VPNSwitcher-<版本>-win-x64.zip`，无需手动整理任何内核目录。
- **macOS**：进入 `macos/scripts/` 执行 `./package_pkg.sh`（默认从本机官方 UniVPN 提取 4 个内核文件，或传入自定义内核目录路径）。

## 安全与免责声明
- 本项目与 UniVPN（联软）、iNode（新华三）官方无任何关联，相关名称归各自权利人所有。
- 自研代码采用 MIT 许可证；安装包内集成的第三方厂家二进制**版权仍归原厂商所有**，详细说明见 [NOTICE.md](NOTICE.md)。请自行评估所在组织的安全与合规政策后使用。
- 作者不保证 VPN 服务质量或特定网关的兼容性，请先在非关键场景验证。
