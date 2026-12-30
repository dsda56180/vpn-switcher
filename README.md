# VPN Switcher（UniVPN / iNode 无界面超轻量切换器）

一个 **macOS 菜单栏 / Windows 系统托盘**的超轻量 VPN 切换工具：
只运行 UniVPN **厂家内核**（不启动官方界面），支持 **UniVPN 多个项目/多地址一键互斥切换**，同时与 **iNode** 完全共存（两者可同时在线，互不干扰）。

## 主要特性

- **只跑内核，不跑界面**：直接通过本地 socket RPC 驱动厂家自身的 `UniVPNCS` 内核，无官方 UI、无内存注入、无 Hook。
- **UniVPN 多项目原地切换**：多个项目配置之间点击一次即可切换（同一时刻只在线一个 UniVPN 项目，避免路由冲突），实测切换约 10–15 秒，全程内核进程复用。
- **与 iNode 同时在线**：
  - **macOS**：直接通过 iNode 本地命名管道协议（`/tmp/iNode/iNodeCmn`）向系统后台认证服务 `AuthenMngService` 发送连接/切换/登出指令，并用本机 UDP `50001` 查询实时状态。**完全不需要启动 iNode 官方界面（`iNodeTray`）**，不模拟鼠标点击窗口，**也不需要辅助功能权限或管理员密码**；场景密码在内存中调用 iNode 自带 `libiNodeUtility.dylib` 的导出函数解密，不落盘、不外传。
  - **Windows**：显示 iNode 状态并提供打开官方客户端入口（Windows 下 iNode 后台服务常驻）。
  - 注意共存网段：如果某个 UniVPN 项目下发的内网路由/IP 与 iNode 隧道网段重叠（例如两边都分配 `10.0.6.0/24`），两边都会连上但重叠网段路由会冲突；选择网段互不重叠的 UniVPN 项目（例如 `192.168.x.x` 地址池的项目）即可与 iNode 同时稳定在线。
- **安装包已集成厂家内核二进制**：没有安装官方 UniVPN 的机器，只要安装一次内核服务（Windows）或执行 `.pkg`（macOS）即可使用，无需安装厂家完整客户端。
- **跨平台配置备份互导**：支持导出/导入配置 zip（`sysconfig.ini` + `key.ini` + `config/*.ini`），Windows 的 GB18030 编码与 macOS 的 UTF-8 编码自动转换。
- **直接在切换器中新增连接（macOS 与 Windows 均支持）**：不用打开官方客户端界面，就能在菜单栏/托盘切换器里新增 **UniVPN 项目** 或 **iNode 场景**。
  - **UniVPN**：自动写网关 `config/*.ini` 与会话槽位，密码通过厂家内核 `UniVPNCS` 官方接口加密成 `ProfileInfo` 落盘（全程不在磁盘留下明文密码）；新增时若内核未在运行，保存后会自动退出内核不驻留后台。
  - **iNode（macOS）**：自动分配新场景编号 `coid`，密码调用 iNode 自带 `libiNodeUtility.dylib` 加密库写入新 `<coid>.icnf`，并更新 `locations.xml`，保存后立即可无界面连接（需本机 iNode 后台认证服务已安装运行）。
  - **iNode（Windows）**：自动分配新场景编号 `coIdent`（`7003` 起）与 `<N>cfg.xml`，密码通过随包 32 位小组件 `INodeCrypto32.exe` 调用厂家 `inode_utility.dll`（`utl_encrpt`）加密并自校验，临时文件只保存密文；随后弹出一次 **UAC 管理员授权** 将场景写入 iNode 安装目录 `Data`（普通用户对该目录无写权限），添加后可在官方 iNode 客户端中选择该场景连接。

- **自带隐私清理**：安装包只带出厂空白模板，绝不包含任何个人账号、密码密文或公司网关配置；账号配置来自你自己本机已有配置或自行导入的备份 zip。

## 下载安装（Releases）

前往仓库 [Releases](../../releases) 页面下载对应平台安装包：

| 平台 | 文件 | 说明 |
| --- | --- | --- |
| Windows 10/11 x64 | `VPNSwitcher-1.0.0-win-x64.zip` | 自包含单文件 exe（内嵌 .NET 9 运行时）+ 完整厂家内核 + TAP 驱动 |
| macOS (Apple Silicon / Intel 按打包版本) | `VPNSwitcher-1.0.0-macOS.pkg` | 标准安装包，把自研 App 与厂家内核一起安装到系统目录 |
| macOS 绿色版 | `VPNSwitcher-1.0.0-macOS.zip` | `VPN切换器.app`，首次运行自动释放内置内核到系统目录 |

### Windows 使用步骤
1. 将 zip 整个解压到固定目录（例如桌面或 D 盘），**不要只单独拷出 `VPNSwitcher.exe`**。
2. 若本机从未安装过官方 UniVPN，双击 **`安装内核服务.bat`**（自动请求 UAC 管理员权限），安装 `UniVPNService` 服务和 TAP 网卡驱动；如果本机已经装过官方 UniVPN，可以直接跳过这一步。
3. 双击 `VPNSwitcher.exe`（或 `启动VPN切换器.bat`）启动托盘切换器。
   - 托盘圆点变绿 = UniVPN 已连接；变灰 = 未连接。
   - 右键菜单点击任意项目即可连接或原地切换；点击带 `✔` 的当前项目即断开。
   - 菜单内提供 **新增 UniVPN 项目… / 新增 iNode 场景…**、**打开 iNode 客户端** 入口、`导出/导入配置备份 zip`、`开机自动启动`。
   - 新增 UniVPN 项目在表单里填名称、网关（`IP:端口` 或域名）、用户名、密码即可，密码由厂家内核加密保存；新增 iNode 场景保存时会弹一次 UAC 授权确认。

### macOS 使用步骤
1. 下载 `.pkg` 并双击安装（安装过程会请求一次系统管理员密码，用于把厂家内核以安全权限安装到 `/usr/local/libexec/univpn-core`）。
2. 打开 `VPN切换器.app`（如提示未签名，可在“系统设置 → 隐私与安全性”中允许打开），顶部菜单栏出现图标。
3. 第一次使用：菜单中选择 **导入配置**（导入之前用官方 UniVPN 或从 Windows 切换器导出的配置 zip），或在菜单中选择已识别出的本地配置项目。
4. macOS 菜单内可直接一键连接/切换/断开 iNode 场景（无界面内核直控）；两者互不抢占，可同时在线。
5. 菜单底部点击 **新增 iNode 连接…** 或 **新增 UniVPN 连接…** 可弹出表单直接录入名称、网关地址（支持 `IP:端口` 或域名，UniVPN 默认端口 `10443`、iNode 默认端口 `10444`）、用户名和密码；保存成功即出现在上方列表中，无需启动官方界面。

## 命令行用法

### Windows
```bat
VPNSwitcher.exe --cli --list             列出所有可用项目（Session 序号 / 配置名 / 用户名）
VPNSwitcher.exe --connect 广州           连接或切换到指定项目（支持序号、配置名、项目名、用户名；未启动托盘会自动拉起）
VPNSwitcher.exe --status                 查看 UniVPN 和 iNode 状态
VPNSwitcher.exe --disconnect             优雅登出并回收内核与占位进程
VPNSwitcher.exe --add-uni <名称> <网关[:端口]> <用户名> <密码|->      直接新增 UniVPN 项目
VPNSwitcher.exe --add-inode <名称> <网关[:端口]> <用户名> <密码|->    直接新增 iNode 场景（弹一次 UAC）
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

## 自行编译

- **Windows**：需要 .NET SDK 9，进入 `windows/` 执行：
  ```powershell
  dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
  ```
  编译产物可与官方 UniVPN 安装目录中的 `promote/`、`serviceclient/`、`driver/ev/` 及干净 `sysconfig.ini` 一起按上述结构打包。
- **macOS**：进入 `macos/scripts/` 执行 `./package_pkg.sh`（默认从本机官方 UniVPN 提取 4 个内核文件，或传入自定义内核目录路径）。

## 安全与免责声明
- 本项目与 UniVPN（联软）、iNode（新华三）官方无任何关联，相关名称归各自权利人所有。
- 自研代码采用 MIT 许可证；安装包内集成的第三方厂家二进制**版权仍归原厂商所有**，详细说明见 [NOTICE.md](NOTICE.md)。请自行评估所在组织的安全与合规政策后使用。
- 作者不保证 VPN 服务质量或特定网关的兼容性，请先在非关键场景验证。
