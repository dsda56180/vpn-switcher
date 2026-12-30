# Third-Party Software Notice / 第三方软件版权说明

本仓库的**自研源码**（`windows/`、`macos/Sources/` 下的代码）采用 MIT 许可证。

GitHub Releases 提供的安装包中**额外集成了第三方厂家（联软 / UniVPN）的官方内核二进制与虚拟网卡驱动文件**，仅用于实现本地通信互操作（在无需打开官方 UI 的前提下调用厂家自身内核）：

- Windows 安装包内 `kernel/` 目录：
  - `promote/UniVPNPromoteService.exe` 及依赖库
  - `serviceclient/UniVPNCS.exe`、`epsdll.dll`、OpenSSL / libwinpthread 动态库等
  - `driver/ev/` 下的 TAP 虚拟网卡驱动（TAP-Windows，开源 GPLv2 组件）
  - `sysconfig.ini` 为官方出厂空白配置模板（不含任何账号或服务器信息）
- macOS 安装包内核文件：
  - `UniVPNPromoteService`、`UniVPNCS` 及官方国密依赖动态库 `libgmssl.dylib`、`libgmcrypto.dylib`

## 重要声明
1. 上述第三方二进制文件的**全部知识产权归原厂商所有**，本项目的开源许可证不适用于这些文件。
2. 作者不隶属于上述厂商。集成这些文件仅为方便用户在不安装完整官方界面的情况下使用其已合法获得的 VPN 服务；是否允许再次分发由相应厂商政策与当地法律决定，请自行评估使用风险。
3. 若权利人认为此分发不妥，可通过 GitHub Issue 联系作者，作者会配合删除相关二进制分发。
4. 本仓库内**不包含**任何个人账号、密码密文、私人网关配置或日志。使用本软件即表示风险自负。
