import Foundation
import Darwin

// MARK: - UniVPN 无界面内核驱动（直接持有本地 CSDK socket，不启动 Qt UI）

enum UniCoreError: LocalizedError {
    case message(String)
    var errorDescription: String? {
        switch self { case .message(let s): return s }
    }
}

final class UniCoreManager {
    static let shared = UniCoreManager()

    static let extractedCoreRoot = "/usr/local/libexec/univpn-core"
    private var coreRoot: String {
        let fm = FileManager.default
        if fm.isExecutableFile(atPath: Self.extractedCoreRoot + "/promote/UniVPNPromoteService") {
            return Self.extractedCoreRoot
        }
        return "/Applications/UniVPN.app/Contents/MacOS"
    }
    private var promoteBin: String { coreRoot + "/promote/UniVPNPromoteService" }
    private let plistLabel = "com.daisd.univpncs"
    private var plistPath: String { NSHomeDirectory() + "/Library/LaunchAgents/com.daisd.univpncs.plist" }
    private var uniDir: String { NSHomeDirectory() + "/.UniVPN" }
    private var sysIniPath: String { uniDir + "/sysconfig.ini" }

    // Sockets
    private var s0: Int32 = -1
    private var s1: Int32 = -1
    private var s2: Int32 = -1
    private var csdkPort: UInt32 = 0

    private let rpcLock = NSLock()
    private let cond = NSCondition()
    private var frames: [(h: [UInt32], body: [UInt8])] = []
    private var s1Closed = false
    private var kernelStarting = false

    // Tunnel state (guarded by stateLock)
    private let stateLock = NSLock()
    private var _tunnConnected = false
    private var _curProfile = ""
    private var _curUser = ""
    private var _curUtunDev = ""
    private var _curUtunIP = ""

    private init() {
        signal(SIGPIPE, SIG_IGN)
    }

    // MARK: Public state (non-blocking, safe on main thread)

    var kernelAlive: Bool {
        cond.lock()
        let alive = (s1 >= 0 && !s1Closed)
        cond.unlock()
        return alive
    }

    var tunnConnected: Bool {
        stateLock.lock(); defer { stateLock.unlock() }
        return _tunnConnected
    }

    var currentProfile: String {
        stateLock.lock(); defer { stateLock.unlock() }
        return _curProfile
    }

    var currentUser: String {
        stateLock.lock(); defer { stateLock.unlock() }
        return _curUser
    }

    var currentUtunInfo: (String, String) {
        stateLock.lock(); defer { stateLock.unlock() }
        return (_curUtunDev, _curUtunIP)
    }

    /// 当前所有带 IPv4 的 utun 接口（getifaddrs，无子进程开销）
    static func utunIPv4s() -> [String: String] {
        var ifaddr: UnsafeMutablePointer<ifaddrs>? = nil
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return [:] }
        defer { freeifaddrs(ifaddr) }
        var res: [String: String] = [:]
        var p: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = p {
            let name = String(cString: cur.pointee.ifa_name)
            if name.hasPrefix("utun"), let sa = cur.pointee.ifa_addr, Int32(sa.pointee.sa_family) == AF_INET {
                var copy = sa.pointee
                var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                if getnameinfo(&copy, socklen_t(copy.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 {
                    let ip = String(cString: host)
                    if !ip.hasPrefix("169.254") { res[name] = ip }
                }
            }
            p = cur.pointee.ifa_next
        }
        return res
    }

    // MARK: Process & LaunchAgent management

    private func runProc(_ launchPath: String, _ args: [String]) -> (Int32, String) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: launchPath)
        p.arguments = args
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = pipe
        do { try p.run() } catch { return (-1, "\(error)") }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return (p.terminationStatus, String(data: data, encoding: .utf8) ?? "")
    }

    private func findUniPids() -> [pid_t] {
        let (rc, out) = runProc("/bin/ps", ["-axo", "pid=,args="])
        guard rc == 0 else { return [] }
        var pids: [pid_t] = []
        for lineSub in out.split(separator: "\n") {
            let line = lineSub.trimmingCharacters(in: .whitespaces)
            let parts = line.split(maxSplits: 1, whereSeparator: { $0 == " " || $0 == "\t" })
            guard parts.count == 2, let pid = Int32(parts[0]) else { continue }
            let firstArg = String(parts[1]).split(whereSeparator: { $0 == " " || $0 == "\t" }).first.map(String.init) ?? ""
            let base = (firstArg as NSString).lastPathComponent
            if ["UniVPN", "UniVPNCS", "UniVPNPromoteService"].contains(base) {
                pids.append(pid_t(pid))
            }
        }
        return pids.filter { $0 != getpid() }
    }

    private func stopKernel() {
        let uid = getuid()
        _ = runProc("/bin/launchctl", ["bootout", "gui/\(uid)/\(plistLabel)"])
        for pid in findUniPids() {
            // 不在调这里时发登出，仅用于启动前清理孤儿内核
            kill(pid, SIGKILL)
        }
        Thread.sleep(forTimeInterval: 0.6)
        closeSockets()
    }

    private func closeSockets() {
        let fds = [s1, s2, s0]
        s1 = -1; s2 = -1; s0 = -1
        cond.lock()
        s1Closed = true
        frames.removeAll()
        cond.broadcast()
        cond.unlock()
        for fd in fds where fd >= 0 {
            close(fd)
        }
    }

    private func ensureLaunchAgentPlist() throws {
        let dict: [String: Any] = [
            "Label": plistLabel,
            "ProgramArguments": [promoteBin],
            "WorkingDirectory": coreRoot,
            "RunAtLoad": true,
            "KeepAlive": false,
            "StandardOutPath": "/tmp/univpncs_launchd.out",
            "StandardErrorPath": "/tmp/univpncs_launchd.err",
        ]
        let data = try PropertyListSerialization.data(fromPropertyList: dict, format: .xml, options: 0)
        let dir = (plistPath as NSString).deletingLastPathComponent
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        try data.write(to: URL(fileURLWithPath: plistPath), options: .atomic)
    }

    // MARK: BSD socket helpers

    private func openTCP(_ port: UInt16) -> Int32 {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        if fd < 0 { return -1 }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t((port << 8) | (port >> 8)) // htons
        addr.sin_addr = in_addr(s_addr: 0x0100007F) // 127.0.0.1
        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if rc != 0 {
            close(fd)
            return -1
        }
        return fd
    }

    private func sendAll(_ fd: Int32, _ bytes: [UInt8]) throws {
        guard fd >= 0, !bytes.isEmpty else { return }
        var off = 0
        while off < bytes.count {
            let n = bytes.withUnsafeBytes { ptr -> Int in
                let base = ptr.baseAddress!.advanced(by: off)
                return Darwin.send(fd, base, bytes.count - off, 0)
            }
            if n < 0 {
                if errno == EINTR { continue }
                throw UniCoreError.message("socket send 失败 (errno \(errno))")
            }
            if n == 0 { throw UniCoreError.message("socket send 返回 0") }
            off += n
        }
    }

    private func recvExact(_ fd: Int32, _ n: Int) -> [UInt8]? {
        guard fd >= 0, n > 0 else { return [] }
        var buf = [UInt8](repeating: 0, count: n)
        var off = 0
        while off < n {
            let r = buf.withUnsafeMutableBytes { ptr -> Int in
                Darwin.recv(fd, ptr.baseAddress!.advanced(by: off), n - off, 0)
            }
            if r < 0 {
                if errno == EINTR { continue }
                return nil
            }
            if r == 0 { return nil }
            off += r
        }
        return buf
    }

    private func packHdrBE(_ h0: UInt32, _ h1: UInt32, _ h2: UInt32, _ h3: UInt32, _ h4: UInt32, _ h5: UInt32) -> [UInt8] {
        let vals = [h0, h1, h2, h3, h4, h5]
        var out = [UInt8]()
        out.reserveCapacity(24)
        for v in vals {
            out.append(UInt8((v >> 24) & 0xff))
            out.append(UInt8((v >> 16) & 0xff))
            out.append(UInt8((v >> 8) & 0xff))
            out.append(UInt8(v & 0xff))
        }
        return out
    }

    private func unpackBE32(_ b: [UInt8], _ off: Int) -> UInt32 {
        return (UInt32(b[off]) << 24) | (UInt32(b[off+1]) << 16) | (UInt32(b[off+2]) << 8) | UInt32(b[off+3])
    }

    private func putLE32(_ b: inout [UInt8], _ off: Int, _ v: UInt32) {
        b[off] = UInt8(v & 0xff)
        b[off+1] = UInt8((v >> 8) & 0xff)
        b[off+2] = UInt8((v >> 16) & 0xff)
        b[off+3] = UInt8((v >> 24) & 0xff)
    }

    private func putLE16(_ b: inout [UInt8], _ off: Int, _ v: UInt16) {
        b[off] = UInt8(v & 0xff)
        b[off+1] = UInt8((v >> 8) & 0xff)
    }

    private func putString(_ b: inout [UInt8], _ off: Int, _ maxLen: Int, _ s: String) {
        let u = Array(s.utf8)
        let n = min(u.count, maxLen)
        for i in 0..<n { b[off + i] = u[i] }
    }

    // MARK: Background readers (keep S0/S2 drained, queue S1 frames)

    private func startDrainer(fd: Int32) {
        DispatchQueue.global(qos: .utility).async {
            while true {
                guard let hdr = self.recvExact(fd, 24), hdr.count == 24 else { return }
                let blen = Int(self.unpackBE32(hdr, 20))
                if blen > 16_000_000 { return }
                if blen > 0 {
                    guard self.recvExact(fd, blen) != nil else { return }
                }
            }
        }
    }

    private func startS1Reader(fd: Int32) {
        cond.lock()
        s1Closed = false
        frames.removeAll()
        cond.unlock()
        DispatchQueue.global(qos: .userInitiated).async {
            while true {
                guard let hdr = self.recvExact(fd, 24), hdr.count == 24 else { break }
                let blen = Int(self.unpackBE32(hdr, 20))
                if blen > 16_000_000 { break }
                var body: [UInt8] = []
                if blen > 0 {
                    guard let b = self.recvExact(fd, blen), b.count == blen else { break }
                    body = b
                }
                let h = (0..<6).map { self.unpackBE32(hdr, $0 * 4) }
                self.cond.lock()
                self.frames.append((h, body))
                self.cond.signal()
                self.cond.unlock()
            }
            self.cond.lock()
            self.s1Closed = true
            self.cond.broadcast()
            self.cond.unlock()
        }
    }

    // MARK: RPC

    @discardableResult
    private func rpc(_ h3: UInt32, _ h4: UInt32, _ body: [UInt8] = [], timeout: TimeInterval = 20) throws -> (h: [UInt32], body: [UInt8]) {
        rpcLock.lock()
        defer { rpcLock.unlock() }

        cond.lock()
        let fd = s1
        let closedBefore = s1Closed
        frames.removeAll()
        cond.unlock()
        if fd < 0 || closedBefore { throw UniCoreError.message("UniVPN 内核连接未建立") }

        do {
            try sendAll(fd, packHdrBE(2, 4, 1, h3, h4, UInt32(body.count)) + body)
        } catch {
            throw error
        }

        let deadline = Date().addingTimeInterval(timeout)
        cond.lock()
        defer { cond.unlock() }
        while Date() < deadline {
            if let idx = frames.firstIndex(where: { $0.h[3] == h3 }) {
                let item = frames[idx]
                frames.removeSubrange(0...idx)
                return item
            }
            if s1Closed {
                throw UniCoreError.message("UniVPNCS 关闭了控制连接")
            }
            let remain = deadline.timeIntervalSinceNow
            if remain <= 0 { break }
            _ = cond.wait(until: Date(timeIntervalSinceNow: min(remain, 0.5)))
        }
        throw UniCoreError.message(String(format: "RPC (%u,%u) 超时 (%.0fs)", h3, h4, timeout))
    }

    private func expectH4(_ h: [UInt32], _ expected: UInt32, _ label: String) throws {
        guard h.count >= 5, h[4] == expected else {
            let got = h.count >= 5 ? h[4] : 0
            throw UniCoreError.message(String(format: "%@ 失败，返回码 0x%x（预期 0x%x）", label, got, expected))
        }
    }

    // MARK: Config parsing

    private func readGateways(_ profile: String) -> [(String, UInt16)] {
        let path = uniDir + "/config/" + profile
        guard let txt = try? String(contentsOfFile: path, encoding: .utf8) else { return [] }
        var gws: [(String, UInt16)] = []
        var curAddr: String? = nil
        for lineSub in txt.split(separator: "\n", omittingEmptySubsequences: true) {
            let line = lineSub.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("GatewayAddress"), let eq = line.firstIndex(of: "=") {
                curAddr = line[line.index(after: eq)...].trimmingCharacters(in: .whitespaces)
            } else if line.hasPrefix("GatewayPort"), let eq = line.firstIndex(of: "="), let a = curAddr, !a.isEmpty {
                let ps = line[line.index(after: eq)...].trimmingCharacters(in: .whitespaces)
                let digits = ps.prefix { $0.isNumber }
                if let port = UInt16(digits), port > 0 {
                    gws.append((a, port))
                    curAddr = nil
                }
            }
        }
        return gws
    }

    private func setLastSession(_ profile: String) throws {
        var txt = try String(contentsOfFile: sysIniPath, encoding: .utf8)
        let re = try NSRegularExpression(pattern: "(?m)^ClientLastAccessSession\\s*=.*$")
        let range = NSRange(txt.startIndex..<txt.endIndex, in: txt)
        if re.firstMatch(in: txt, range: range) != nil {
            txt = re.stringByReplacingMatches(in: txt, range: range, withTemplate: "ClientLastAccessSession = " + profile)
        } else {
            txt = txt.replacingOccurrences(of: "[ADVANCED]", with: "[ADVANCED]\nClientLastAccessSession = \(profile)")
        }
        try txt.write(toFile: sysIniPath, atomically: true, encoding: .utf8)
    }

    // MARK: Packet builders

    private func makeSitePrefBody(_ gws: [(String, UInt16)]) -> [UInt8] {
        var b = [UInt8](repeating: 0, count: 2512)
        putLE32(&b, 0, 1)
        putString(&b, 4, 255, "\(gws[0].0):\(gws[0].1)")
        putLE32(&b, 260, 1)
        for (i, g) in gws.prefix(16).enumerated() {
            let off = 264 + i * 140
            putString(&b, off, 127, g.0)
            putLE16(&b, off + 128, g.1)
        }
        putLE32(&b, 2504, UInt32(min(gws.count, 16)))
        putLE32(&b, 2508, 1)
        return b
    }

    private func makeLoginBody(_ gwStr: String, _ user: String, _ profile: String) -> [UInt8] {
        var b = [UInt8](repeating: 0, count: 2108)
        putLE32(&b, 8, 1)
        putLE32(&b, 12, 1)
        putString(&b, 1044, 200, gwStr)
        putString(&b, 1300, 200, user)
        putString(&b, 1844, 200, profile)
        return b
    }

    private func makeLinkSelBody(_ ip: String, _ port: UInt16) -> [UInt8] {
        var b = [UInt8](repeating: 0, count: 136)
        putLE32(&b, 0, 1)
        putString(&b, 4, 120, ip)
        putLE16(&b, 132, port)
        return b
    }

    private func makeSessCfgBody(_ gwStr: String, _ user: String, _ profile: String, password: String = "", autoLogin: Bool = true) -> [UInt8] {
        // 808 字节会话结构体（字段偏移经 UniVPNCS 写会话处理函数核实）：
        // +0 ConnectType, +4 RemPwd, +8 AutoLogin, +0xc AuthType,
        // +0x10 LastLoginAddr, +0xa0 ProfileName, +0x125 ProfileUser, +0x225 CertFingerprint, +0x2a6 明文密码
        var b = [UInt8](repeating: 0, count: 808)
        // UniVPNCS 处理函数入口（0x100015820）会对偏移 0/4/8/12 的 u32 做 bswap，故必须按大端写入
        b[3] = 1
        b[7] = 1
        b[11] = autoLogin ? 1 : 0
        b[15] = 0
        putString(&b, 16, 130, gwStr)
        putString(&b, 160, 120, profile)
        putString(&b, 293, 120, user)
        putString(&b, 549, 128, "")
        putString(&b, 678, 128, password)
        return b
    }

    // MARK: Lifecycle

    /// 未安装官方 UniVPN 时自动初始化最小配置目录（CS 固定读写 ~/.UniVPN）
    private func ensureUniConfigDir() {
        let fm = FileManager.default
        try? fm.createDirectory(atPath: uniDir + "/config", withIntermediateDirectories: true)
        try? fm.createDirectory(atPath: uniDir + "/log", withIntermediateDirectories: true)
        if !fm.fileExists(atPath: sysIniPath) {
            var s = """
            [GLOBAL]
            ClientName=UniVPN
            ClientVersion=10781.21.0.1222
            ClientCustomized=false
            ClientLogLevel=1
            [ADVANCED]
            ClientDetectLatestVersion=0
            ClientAutoBoot=0
            ClientLanguageID=1000
            ClientServerCheck=0
            ClientShowLogFlag=0
            ClientLastAccessSession=
            ClientSwitchNetwork=0
            ClientTcpBufferSize=0
            ClientMtuValue=1300
            ClientReConnectTimeValue=5
            [PROXY]
            ProxyType=0
            ProxyAddr=
            ProxyPort=0
            ProxyUser=
            ProxyInfo=

            """
            for i in 0..<5 {
                s += "[Session\(i)]\nConnectType=0\nRemPwd=1\nProfileName=\nProfileUser=\nProfileInfo=\nAutoLogin=0\nLastLoginAddr=\nAuthType=0\nCertFingerprint=\n"
            }
            try? s.write(toFile: sysIniPath, atomically: true, encoding: .utf8)
        }
    }

    /// 若 App 内置了 univpn-core 但系统目录尚未释放，用一次性管理员授权释放并设置 root setuid
    private func ensureExtractedCoreInstalled() {
        let fm = FileManager.default
        if fm.isExecutableFile(atPath: Self.extractedCoreRoot + "/promote/UniVPNPromoteService") { return }
        guard let resDir = Bundle.main.resourceURL?.path else { return }
        let bundled = resDir + "/univpn-core"
        guard fm.isExecutableFile(atPath: bundled + "/promote/UniVPNPromoteService") else { return }
        let dst = Self.extractedCoreRoot
        let shell = "mkdir -p '\(dst)/promote' '\(dst)/serviceclient' && cp -f '\(bundled)/promote/UniVPNPromoteService' '\(dst)/promote/' && cp -f '\(bundled)/serviceclient/'* '\(dst)/serviceclient/' && chown -R root:wheel '\(dst)' && chmod 755 '\(dst)' '\(dst)/promote' '\(dst)/serviceclient' '\(dst)/promote/UniVPNPromoteService' && chmod 4755 '\(dst)/serviceclient/UniVPNCS' && chmod 644 '\(dst)/serviceclient/'*.dylib"
        let src = "do shell script " + appleScriptQuote(shell) + " with administrator privileges"
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
        p.arguments = ["-e", src]
        try? p.run()
        p.waitUntilExit()
    }

    private func appleScriptQuote(_ s: String) -> String {
        let escaped = s.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
        return "\"" + escaped + "\""
    }

    func startKernel() throws {
        if kernelAlive { return }
        ensureExtractedCoreInstalled()
        rpcLock.lock()
        guard !kernelStarting else {
            rpcLock.unlock()
            throw UniCoreError.message("内核正在启动中")
        }
        kernelStarting = true
        rpcLock.unlock()
        defer { kernelStarting = false }

        // 若 Qt UI 在跑，先正常退出（避免同时占会话/端口）
        if VPNCore.findUniApp() != nil {
            if VPNCore.uniStatus().connected { _ = VPNCore.disconnectUni() }
            VPNCore.quitUniApp()
        }
        stopKernel()
        try ensureLaunchAgentPlist()
        let uid = getuid()
        _ = runProc("/bin/launchctl", ["bootout", "gui/\(uid)/\(plistLabel)"])
        Thread.sleep(forTimeInterval: 0.3)
        let (rc, out) = runProc("/bin/launchctl", ["bootstrap", "gui/\(uid)", plistPath])
        if rc != 0 && !out.contains("service already loaded") {
            throw UniCoreError.message("launchd 启动 UniVPN 内核失败: \(out)")
        }

        // 连 S0: 29191
        var fd0: Int32 = -1
        for _ in 0..<40 {
            fd0 = openTCP(29191)
            if fd0 >= 0 { break }
            Thread.sleep(forTimeInterval: 0.25)
        }
        guard fd0 >= 0 else { throw UniCoreError.message("无法连接 PromoteService 29191") }
        s0 = fd0

        ensureUniConfigDir()
        let user = NSUserName()
        var body = [UInt8](repeating: 0, count: 1056)
        putString(&body, 0, 31, user)
        putString(&body, 0x20, 512, coreRoot)
        do {
            try sendAll(fd0, packHdrBE(2, 1, 2, 1, 0x10006, 0x420) + body)
            guard let hdr = recvExact(fd0, 24), hdr.count == 24 else {
                throw UniCoreError.message("读取 CSDK 端口响应失败")
            }
            let plen = Int(unpackBE32(hdr, 20))
            let pb = plen > 0 ? (recvExact(fd0, plen) ?? []) : []
            csdkPort = pb.count >= 4 ? unpackBE32(pb, 0) : 19060
            if csdkPort == 0 { csdkPort = 19060 }
        } catch {
            closeSockets()
            throw error
        }

        startDrainer(fd: fd0)

        var fd1: Int32 = -1
        for _ in 0..<60 {
            fd1 = openTCP(UInt16(csdkPort & 0xffff))
            if fd1 >= 0 { break }
            Thread.sleep(forTimeInterval: 0.25)
        }
        guard fd1 >= 0 else {
            closeSockets()
            throw UniCoreError.message("无法连接 CSDK 端口 \(csdkPort)")
        }
        s1 = fd1
        let fd2 = openTCP(UInt16(csdkPort & 0xffff))
        guard fd2 >= 0 else {
            closeSockets()
            throw UniCoreError.message("无法连接第二个 CSDK socket")
        }
        s2 = fd2
        do {
            try sendAll(fd1, packHdrBE(2, 4, 1, 1, 65542, 0))
            try sendAll(fd2, packHdrBE(2, 4, 2, 1, 65542, 0))
        } catch {
            closeSockets()
            throw error
        }
        startS1Reader(fd: fd1)
        startDrainer(fd: fd2)
        Thread.sleep(forTimeInterval: 0.4)
    }

    /// 原地登出当前隧道（保持 S0/S1/S2 不断开，供同内核快速切换）
    private func logoutInPlace() {
        if tunnConnected && kernelAlive {
            _ = try? rpc(3, 8, [], timeout: 20)
        }
        stateLock.lock()
        _tunnConnected = false
        _curProfile = ""
        _curUser = ""
        stateLock.unlock()
        persistState(connected: false)
        Thread.sleep(forTimeInterval: 2.5)
    }

    /// 无界面连接到指定会话，返回 (utun设备名, 虚拟IP)
    @discardableResult
    func connect(session: UniSession) throws -> (String, String) {
        // 已连接同一目标
        if tunnConnected && currentProfile == session.profile && currentUser == session.user && !Self.utunIPv4s().isEmpty {
            let info = currentUtunInfo
            return info
        }
        if tunnConnected {
            logoutInPlace()
        } else if kernelAlive && !currentProfile.isEmpty {
            // 内核在跑但状态标记为未连接（例如刚切换过），确保登出干净
            _ = try? rpc(3, 8, [], timeout: 15)
            Thread.sleep(forTimeInterval: 2.0)
        }
        if !kernelAlive {
            try startKernel()
        }

        guard let target = VPNCore.loadUniSessions().first(where: { $0.index == session.index && $0.profile == session.profile }) ?? VPNCore.loadUniSessions().first(where: { $0.profile == session.profile && $0.user == session.user }) else {
            throw UniCoreError.message("sysconfig 中找不到会话 \(session.displayName)")
        }
        let gateways = readGateways(target.profile)
        guard !gateways.isEmpty else {
            throw UniCoreError.message("\(target.profile) 没有解析到网关地址")
        }
        try setLastSession(target.profile)

        var pb = [UInt8](repeating: 0, count: 16)
        putString(&pb, 0, 16, target.profile)

        // 1. 读全局配置
        _ = try rpc(9, 2, [], timeout: 20)
        // 2. 读配置
        _ = try rpc(9, 6, pb, timeout: 20)
        // 3. 站点优选（2512B）
        let (hSP, _) = try rpc(1, 4, makeSitePrefBody(gateways), timeout: 45)
        try expectH4(hSP, 0x10000, "站点优选")
        // 4. 读配置 2
        _ = try rpc(9, 6, pb, timeout: 20)
        // 5. 站点信息列表
        let (hSI, slist) = try rpc(1, 18, [], timeout: 20)
        try expectH4(hSI, 0x10002, "站点列表")
        var sites: [(String, UInt16)] = []
        let count = slist.count / 140
        for i in 0..<count {
            let off = i * 140
            let slice = Array(slist[off..<(off + 128)])
            let raw = slice.prefix { $0 != 0 }
            if let ip = String(data: Data(raw), encoding: .utf8)?.trimmingCharacters(in: .whitespaces), !ip.isEmpty {
                let port = UInt16(slist[off + 128]) | (UInt16(slist[off + 129]) << 8)
                sites.append((ip, port))
            }
        }
        guard !sites.isEmpty else {
            throw UniCoreError.message("站点列表为空，无法选路")
        }
        let lastIP = target.lastAddr.components(separatedBy: ":").first ?? ""
        let chosen = sites.first(where: { $0.0 == lastIP }) ?? sites[0]
        // 6. 选路
        let (hLS, _) = try rpc(1, 17, makeLinkSelBody(chosen.0, chosen.1), timeout: 20)
        try expectH4(hLS, 0x10004, "线路选择")
        let gwStr = "\(chosen.0):\(chosen.1)"
        // 7. SSL 登录
        let (hLG, _) = try rpc(3, 5, makeLoginBody(gwStr, target.user, target.profile), timeout: 45)
        try expectH4(hLG, 0x20000, "SSL 登录")
        // 8. 写会话配置
        let (hSC, _) = try rpc(9, 3, makeSessCfgBody(gwStr, target.user, target.profile), timeout: 20)
        if hSC[4] != 0xd0004 {
            throw UniCoreError.message(String(format: "写会话配置异常 0x%x", hSC[4]))
        }
        // 9. 读全局配置 2
        _ = try rpc(9, 2, [], timeout: 20)
        // 10. CNEM 启动
        let beforeUtun = Self.utunIPv4s()
        let (hCS, _) = try rpc(5, 10, [0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 1], timeout: 30)
        try expectH4(hCS, 0x70000, "隧道启动")

        // 11. 等 utun IPv4 就绪（取新出现的 utun，或当前唯一的带 IP utun）
        for _ in 0..<20 {
            Thread.sleep(forTimeInterval: 0.5)
            let now = Self.utunIPv4s()
            if let newItem = now.first(where: { beforeUtun[$0.key] != $0.value }) {
                stateLock.lock()
                _tunnConnected = true
                _curProfile = target.profile
                _curUser = target.user
                _curUtunDev = newItem.key
                _curUtunIP = newItem.value
                stateLock.unlock()
                persistState(connected: true)
                return (newItem.key, newItem.value)
            }
        }
        throw UniCoreError.message("隧道已登录但 10 秒内未检测到虚拟网卡 IP")
    }


    private var stateFilePath: String { uniDir + "/vpnswitcher_state.json" }

    private func persistState(connected: Bool) {
        stateLock.lock()
        let obj: [String: Any] = [
            "connected": connected,
            "profile": _curProfile,
            "user": _curUser,
            "ip": _curUtunIP,
            "ts": Date().timeIntervalSince1970,
        ]
        stateLock.unlock()
        if let d = try? JSONSerialization.data(withJSONObject: obj) {
            try? d.write(to: URL(fileURLWithPath: stateFilePath), options: .atomic)
        }
    }

    static func readExternalState() -> (connected: Bool, profile: String?, user: String?)? {
        let path = NSHomeDirectory() + "/.UniVPN/vpnswitcher_state.json"
        guard let d = try? Data(contentsOf: URL(fileURLWithPath: path)),
              let obj = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any] else { return nil }
        return (obj["connected"] as? Bool ?? false, obj["profile"] as? String, obj["user"] as? String)
    }

    /// 非阻塞读取当前无界面隧道实时状态（供 1.5s UI 刷新调用）
    func liveStatus() -> (running: Bool, connected: Bool, user: String?, profile: String?) {
        let alive = kernelAlive
        stateLock.lock()
        let tc = _tunnConnected
        let cp = _curProfile
        let cu = _curUser
        let dev = _curUtunDev
        stateLock.unlock()
        guard alive && tc else {
            return (alive, false, nil, nil)
        }
        let utuns = Self.utunIPv4s()
        if !utuns.isEmpty && (dev.isEmpty || utuns[dev] != nil) {
            return (true, true, cu, cp)
        }
        return (true, false, nil, nil)
    }

    /// 优雅断开并彻底关闭内核（关闭三条 socket 后 CS 自动清路由/DNS 并退出）
    func disconnectGraceful(stopKernelToo: Bool = true) -> Bool {
        if kernelAlive {
            if tunnConnected {
                _ = try? rpc(3, 8, [], timeout: 20)
                Thread.sleep(forTimeInterval: 2.5)
            }
            stateLock.lock()
            _tunnConnected = false
            _curProfile = ""
            _curUser = ""
            stateLock.unlock()
            persistState(connected: false)
            if stopKernelToo {
                closeSockets()
                let deadline = Date().addingTimeInterval(6)
                while Date() < deadline {
                    let remaining = findUniPids()
                    if remaining.isEmpty { break }
                    Thread.sleep(forTimeInterval: 0.25)
                }
                if !findUniPids().isEmpty {
                    stopKernel()
                }
            }
            return true
        }
        stateLock.lock()
        _tunnConnected = false
        _curProfile = ""
        _curUser = ""
        stateLock.unlock()
        persistState(connected: false)
        return true
    }

    // MARK: 新增 UniVPN 连接（写网关 ini + 会话槽位，密码交由厂家 CS 内核加密落盘 ProfileInfo）

    /// 解析用户输入的网关（支持纯 IP/域名、`host:port`、`https://host:port/`），缺省端口由调用方给出
    static func parseGateway(_ raw: String, defaultPort: Int) -> (host: String, port: Int)? {
        var s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        for prefix in ["https://", "http://", "sslvpn://", "vpn://"] where s.lowercased().hasPrefix(prefix) {
            s = String(s.dropFirst(prefix.count))
        }
        if let slash = s.firstIndex(of: "/") { s = String(s[..<slash]) }
        guard !s.isEmpty else { return nil }
        var host = s
        var port = defaultPort
        if s.hasPrefix("["), let closeB = s.firstIndex(of: "]") {
            host = String(s[s.index(after: s.startIndex)..<closeB])
            let rest = s[s.index(after: closeB)...]
            if rest.hasPrefix(":"), let p = Int(rest.dropFirst()), (1...65535).contains(p) { port = p }
        } else if s.filter({ $0 == ":" }).count == 1, let colon = s.firstIndex(of: ":") {
            host = String(s[..<colon])
            guard let p = Int(s[s.index(after: colon)...]), (1...65535).contains(p) else { return nil }
            port = p
        }
        host = host.trimmingCharacters(in: .whitespaces)
        guard !host.isEmpty, host.rangeOfCharacter(from: CharacterSet(charactersIn: " \t\n\r=<>")) == nil else { return nil }
        return (host, port)
    }

    /// 返回新增的 UniSession；若调用前内核未运行且未建立隧道，保存完成后会关闭内核不驻留后台
    @discardableResult
    func addSession(name: String, gateway: String, user: String, password: String, autoLogin: Bool = true) throws -> UniSession {
        var cleanName = name.trimmingCharacters(in: .whitespacesAndNewlines)
        if cleanName.lowercased().hasSuffix(".ini") { cleanName = String(cleanName.dropLast(4)) }
        guard !cleanName.isEmpty, cleanName.count <= 40,
              cleanName.rangeOfCharacter(from: CharacterSet(charactersIn: "/\\\n\r")) == nil else {
            throw UniCoreError.message("项目名称不能为空、不能含路径分隔符，且长度不超过 40 字")
        }
        let profile = cleanName + ".ini"
        if VPNCore.loadUniSessions().contains(where: { $0.profile.caseInsensitiveCompare(profile) == .orderedSame }) {
            throw UniCoreError.message("已存在同名 UniVPN 项目：\(cleanName)")
        }
        guard let (host, port) = Self.parseGateway(gateway, defaultPort: 10443) else {
            throw UniCoreError.message("网关地址格式不正确（示例：1.2.3.4:10443 或 vpn.example.com）")
        }
        let cleanUser = user.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleanUser.isEmpty, cleanUser.count <= 100 else {
            throw UniCoreError.message("用户名不能为空且不超过 100 字符")
        }
        let pwBytes = Array(password.utf8)
        guard !pwBytes.isEmpty, pwBytes.count < 127, !password.contains("\n"), !password.contains("\r"), !password.contains("\0") else {
            throw UniCoreError.message("密码不能为空、不超过 120 个英文字节，且不能包含换行")
        }

        let fm = FileManager.default
        let cfgPath = uniDir + "/config/" + profile
        let prevCfgData = fm.contents(atPath: cfgPath)
        let originalSys = try String(contentsOfFile: sysIniPath, encoding: .utf8)

        // 1. 写网关 profile ini（与官方 config/*.ini 结构一致）
        let gwIni = """
        [GLOBAL]
        iConnectionType = 1
        Description = 
        sign_certificate = 
        encryp_certificate = 
        GatewayAddress = \(host)
        GatewayPort = \(port)
        TunnelMode = 2
        PreflinkEnable = 0
        DefaultGateway = -1
        iroutecoverEnable = 1
        igmalgorithmEnable = 0
        PreflinkTotal = 0

        [PreLink0]
        GatewayAddress = \(host)
        GatewayPort = \(port)

        """
        try gwIni.write(toFile: cfgPath, atomically: true, encoding: .utf8)

        // 2. 在 sysconfig.ini 里占用第一个空 Session 槽位（或追加新槽位），不触碰 [UserN] 备选账号段
        let blockBody = [
            "ConnectType = 1",
            "RemPwd = 1",
            "ProfileName = \(profile)",
            "ProfileUser = \(cleanUser)",
            "ProfileInfo = ",
            "AutoLogin = \(autoLogin ? 1 : 0)",
            "LastLoginAddr = \(host):\(port)",
            "AuthType = 0",
            "CertFingerprint = ",
        ]
        var lines = originalSys.components(separatedBy: "\n")
        func sectionNum(_ line: String) -> Int? {
            let t = line.trimmingCharacters(in: .whitespaces)
            guard t.hasPrefix("[Session"), t.hasSuffix("]") else { return nil }
            return Int(t.dropFirst(8).dropLast())
        }
        var emptyBlock: (Int, Int)? = nil
        var maxSessionNum = -1
        var i = 0
        while i < lines.count {
            if let n = sectionNum(lines[i]) {
                var j = i + 1
                while j < lines.count {
                    let t = lines[j].trimmingCharacters(in: .whitespaces)
                    if t.hasPrefix("[") && t.hasSuffix("]") { break }
                    j += 1
                }
                maxSessionNum = max(maxSessionNum, n)
                if n >= 0 && n < 128 && emptyBlock == nil {
                    let hasProfile = lines[(i + 1)..<j].contains { l in
                        let lt = l.trimmingCharacters(in: .whitespaces)
                        guard lt.hasPrefix("ProfileName"), let eq = lt.firstIndex(of: "=") else { return false }
                        return !lt[lt.index(after: eq)...].trimmingCharacters(in: .whitespaces).isEmpty
                    }
                    if !hasProfile { emptyBlock = (i, j) }
                }
            }
            i += 1
        }

        let slotNum: Int
        if let (s, e) = emptyBlock {
            slotNum = sectionNum(lines[s])!
            lines.replaceSubrange((s + 1)..<e, with: blockBody)
        } else {
            let n = max(0, maxSessionNum + 1)
            guard n < 128 else {
                throw UniCoreError.message("UniVPN Session 槽位已满（128）")
            }
            slotNum = n
            while lines.last?.trimmingCharacters(in: .whitespaces).isEmpty == true { lines.removeLast() }
            lines.append("")
            lines.append("[Session\(slotNum)]")
            lines.append(contentsOf: blockBody)
            lines.append("")
        }
        try lines.joined(separator: "\n").write(toFile: sysIniPath, atomically: true, encoding: .utf8)

        let wasKernelAlive = kernelAlive
        do {
            if !kernelAlive { try startKernel() }
            let (hSC, _) = try rpc(9, 3, makeSessCfgBody("\(host):\(port)", cleanUser, profile, password: password, autoLogin: autoLogin), timeout: 20)
            guard hSC.count >= 5, hSC[4] == 0xd0004 else {
                let code = hSC.count >= 5 ? hSC[4] : 0
                throw UniCoreError.message(String(format: "内核保存会话配置返回异常 0x%x", code))
            }
            // 验证厂家已加密写入 ProfileInfo
            guard let savedTxt = try? String(contentsOfFile: sysIniPath, encoding: .utf8) else {
                throw UniCoreError.message("保存后读取 sysconfig.ini 失败")
            }
            let savedLines = savedTxt.components(separatedBy: "\n")
            var inTarget = false
            var encryptedOk = false
            for l in savedLines {
                let t = l.trimmingCharacters(in: .whitespaces)
                if t.hasPrefix("[") && t.hasSuffix("]") {
                    inTarget = (t == "[Session\(slotNum)]")
                    continue
                }
                if inTarget, t.hasPrefix("ProfileInfo"), let eq = t.firstIndex(of: "=") {
                    let v = t[t.index(after: eq)...].trimmingCharacters(in: .whitespaces)
                    if v.count >= 32 { encryptedOk = true }
                }
            }
            guard encryptedOk else {
                throw UniCoreError.message("密码加密结果未写入 ProfileInfo")
            }

            // 若本次仅为新增配置临时拉起内核，保存后关闭内核，不在后台驻留
            if !wasKernelAlive && !tunnConnected {
                _ = disconnectGraceful(stopKernelToo: true)
            }
            let idx = VPNCore.loadUniSessions().first(where: { $0.profile == profile })?.index ?? slotNum
            return UniSession(index: idx, profile: profile, user: cleanUser, lastAddr: "\(host):\(port)")
        } catch {
            // 失败回滚配置与网关文件
            try? originalSys.write(toFile: sysIniPath, atomically: true, encoding: .utf8)
            if let prev = prevCfgData { try? prev.write(to: URL(fileURLWithPath: cfgPath)) } else { try? fm.removeItem(atPath: cfgPath) }
            if !wasKernelAlive && !tunnConnected { _ = disconnectGraceful(stopKernelToo: true) }
            throw error
        }
    }
}
