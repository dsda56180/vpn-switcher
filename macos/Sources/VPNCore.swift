import Foundation
import AppKit
import ApplicationServices
import CoreGraphics

// MARK: - 数据模型

struct INodeScene: Identifiable, Equatable {
    let index: Int
    let name: String
    let coid: String
    let gateway: String
    var id: String { coid }
}

struct UniSession: Identifiable, Equatable {
    let index: Int
    let profile: String
    let user: String
    let lastAddr: String
    var displayName: String { profile.replacingOccurrences(of: ".ini", with: "") }
    var id: Int { index }
}

struct INodeStatus {
    var connected: Bool = false
    var coid: String? = nil
}

struct UniStatus {
    var running: Bool = false
    var connected: Bool = false
    var user: String? = nil
    var ipname: String? = nil
    var profile: String? = nil
}

// MARK: - 核心逻辑（同步函数，供菜单栏 App 与命令行测试共用）

enum VPNCore {

    // ---- 路径 ----
    static let home = FileManager.default.homeDirectoryForCurrentUser
    static let uniDir = home.appendingPathComponent(".UniVPN")
    static let uniSysconfig = uniDir.appendingPathComponent("sysconfig.ini")
    static let uniUILog = uniDir.appendingPathComponent("log/UniVPN_UniVPNUI_0.log")
    static let inodeRoot = "/Applications/iNodeClient"
    static let inodeClientFiles = inodeRoot + "/clientfiles"
    static let inodeLocations = inodeClientFiles + "/locations.xml"
    static let inodeLogDir = inodeRoot + "/log"
    static let uniAppPath = "/Applications/UniVPN.app"
    static let inodeAppPath = "/Applications/iNodeClient/iNodeClient.app"

    static func log(_ s: String) {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        FileHandle.standardError.write("[\(f.string(from: Date()))] \(s)\n".data(using: .utf8)!)
    }

    static let gb18030Encoding: String.Encoding = {
        let cf = CFStringEncoding(0x0632) // kCFStringEncodingGB_18030_2000
        return String.Encoding(rawValue: CFStringConvertEncodingToNSStringEncoding(cf))
    }()

    static func readText(_ path: String) -> String? {
        if let s = try? String(contentsOfFile: path, encoding: .utf8) { return s }
        // 兼容 Windows 导出的 GB18030/GBK 编码 ini
        return try? String(contentsOfFile: path, encoding: gb18030Encoding)
    }

    static func normalizeIniToUtf8(at url: URL) {
        guard let data = try? Data(contentsOf: url) else { return }
        // 严格 UTF-8 解码：若已是合法 UTF-8 则不改动
        if let utf8 = String(data: data, encoding: .utf8) {
            let roundtrip = utf8.data(using: .utf8)
            if roundtrip == data || (data.count >= 3 && data.prefix(3) == Data([0xEF,0xBB,0xBF])) { return }
        }
        if let gbk = String(data: data, encoding: gb18030Encoding), let out = gbk.data(using: .utf8) {
            try? out.write(to: url)
        }
    }

    // MARK: iNode 场景读取

    static func loadINodeScenes() -> [INodeScene] {
        guard let xml = readText(inodeLocations) else { return [] }
        var scenes: [INodeScene] = []
        let blockRe = try! NSRegularExpression(pattern: "<location>(.*?)</location>", options: [.dotMatchesLineSeparators])
        let nameRe = try! NSRegularExpression(pattern: "<name>(.*?)</name>", options: [.dotMatchesLineSeparators])
        let coidRe = try! NSRegularExpression(pattern: "<coident>(.*?)</coident>", options: [.dotMatchesLineSeparators])
        let ns = xml as NSString
        let blocks = blockRe.matches(in: xml, range: NSRange(location: 0, length: ns.length))
        var idx = 0
        for m in blocks {
            let body = ns.substring(with: m.range(at: 1))
            let bns = body as NSString
            guard let nm = nameRe.firstMatch(in: body, range: NSRange(location: 0, length: bns.length)),
                  let cm = coidRe.firstMatch(in: body, range: NSRange(location: 0, length: bns.length)) else { continue }
            let name = bns.substring(with: nm.range(at: 1)).trimmingCharacters(in: .whitespacesAndNewlines)
            let coid = bns.substring(with: cm.range(at: 1)).trimmingCharacters(in: .whitespacesAndNewlines)
            var gw = ""
            let cfg = readText(inodeClientFiles + "/7000/\(coid).icnf") ?? ""
            for line in cfg.components(separatedBy: .newlines) {
                if line.hasPrefix("STRREMOTEIP=") {
                    gw = String(line.dropFirst("STRREMOTEIP=".count)).trimmingCharacters(in: .whitespacesAndNewlines)
                }
            }
            scenes.append(INodeScene(index: idx, name: name, coid: coid, gateway: gw))
            idx += 1
        }
        return scenes
    }

    static func latestINodeLogPath() -> String? {
        guard let files = try? FileManager.default.contentsOfDirectory(atPath: inodeLogDir) else { return nil }
        let cands = files.filter { $0.hasPrefix("iNodeSslvpn") && $0.hasSuffix(".log") }.sorted()
        guard let last = cands.last else { return nil }
        return inodeLogDir + "/" + last
    }

    // 兜底：通过 iNodeSslvpn 日志判断 iNode 是否已连接（只读末尾 2MB，避免 debug 日志涨到几十 MB 后全文解析卡 UI）
    static func iNodeStatusFromLog() -> INodeStatus {
        var st = INodeStatus()
        guard let path = latestINodeLogPath(),
              let fh = try? FileHandle(forReadingFrom: URL(fileURLWithPath: path)) else { return st }
        defer { try? fh.close() }
        let size = (try? fh.seekToEnd()) ?? 0
        let tailBytes: UInt64 = 512 * 1024
        if size > tailBytes { try? fh.seek(toOffset: size - tailBytes) }
        let data = fh.readDataToEndOfFile()
        guard let text = String(data: data, encoding: gb18030Encoding) ?? String(data: data, encoding: .utf8) else { return st }
        var lastStart: String? = nil
        for lineSub in text.split(separator: "\n", omittingEmptySubsequences: true) {
            let line = String(lineSub)
            if let r = line.range(of: "message type 1 for connection id ") {
                let rest = String(line[r.upperBound...])
                let digits = rest.prefix { $0.isNumber }
                if !digits.isEmpty { lastStart = String(digits) }
            }
            if line.contains("Tunnel Build SUCCESSFULLY") || line.contains("start connection success.status = 8") {
                st.connected = true
                st.coid = lastStart
            }
            if line.contains("StopConn: stop connection success") || line.contains("Failed to be authenticated") {
                st.connected = false
                st.coid = nil
            }
        }
        return st
    }

    // MARK: iNode 后台内核直控（NPIPE /tmp/iNode/iNodeCmn msgId=5 + UDP 50001 状态查询）
    // 隧道认证、路由、DNS 全部运行在 root 守护进程 AuthenMngService 内；
    // 本模块只向本地 FIFO 写入与官方 UI 一致的 48 字节头 + 二进制协议负载，并通过本机 UDP 50001 查询状态。
    // 不启动 iNodeClient.app，不点击窗口，不需要辅助功能权限或管理员密码。

    private static let inodeNpipePath = "/tmp/iNode/iNodeCmn"
    private static let inodeUtilPath = inodeRoot + "/libs/libiNodeUtility.dylib"

    private static let inodeCryptoHandle: UnsafeMutableRawPointer? = dlopen(inodeUtilPath, RTLD_LAZY | RTLD_LOCAL)

    private static func putU32LE(_ buf: inout [UInt8], _ off: Int, _ v: UInt32) {
        buf[off] = UInt8(v & 0xff)
        buf[off + 1] = UInt8((v >> 8) & 0xff)
        buf[off + 2] = UInt8((v >> 16) & 0xff)
        buf[off + 3] = UInt8((v >> 24) & 0xff)
    }

    private static func putI32LE(_ buf: inout [UInt8], _ off: Int, _ v: Int32) {
        putU32LE(&buf, off, UInt32(bitPattern: v))
    }

    private static func putU16BE(_ buf: inout [UInt8], _ off: Int, _ v: UInt16) {
        buf[off] = UInt8((v >> 8) & 0xff)
        buf[off + 1] = UInt8(v & 0xff)
    }

    private static func putStr(_ buf: inout [UInt8], _ off: Int, _ str: String, _ maxLen: Int) {
        let b = Array(str.utf8.prefix(max(0, maxLen - 1)))
        for (i, byte) in b.enumerated() { buf[off + i] = byte }
    }

    private static func readICNF(coid: String) -> [String: String] {
        guard let data = FileManager.default.contents(atPath: inodeClientFiles + "/7000/\(coid).icnf") else { return [:] }
        let text = String(data: data, encoding: .utf8) ?? (String(data: data, encoding: gb18030Encoding) ?? "")
        var kv: [String: String] = [:]
        for raw in text.components(separatedBy: .newlines) {
            guard let eq = raw.firstIndex(of: "=") else { continue }
            let k = String(raw[..<eq]).trimmingCharacters(in: .whitespaces)
            let v = String(raw[raw.index(after: eq)...]).trimmingCharacters(in: .whitespaces)
            kv[k] = v
        }
        return kv
    }

    private static func decryptINodePassword(_ enc: String) -> [UInt8]? {
        guard let h = inodeCryptoHandle, let sym = dlsym(h, "utl_decrpt") else { return nil }
        typealias DecFn = @convention(c) (UnsafeMutablePointer<CChar>, UnsafeMutablePointer<Int32>, UnsafePointer<CChar>, Int32) -> Int32
        let fn = unsafeBitCast(sym, to: DecFn.self)
        var out = [CChar](repeating: 0, count: 512)
        var n: Int32 = Int32(out.count)
        let rc = enc.withCString { ptr -> Int32 in fn(&out, &n, ptr, 0) }
        guard rc == 0, n > 0, Int(n) <= out.count else { return nil }
        return out.prefix(Int(n)).map { UInt8(bitPattern: $0) }
    }

    // 官方 NPIPE 单次 writev：48 字节小端头 + 负载
    private static func sendINodeNpipe(msgId: UInt32, payload: [UInt8]) -> Bool {
        var hdr = [UInt8](repeating: 0, count: 48)
        putU32LE(&hdr, 0, 1)
        putU32LE(&hdr, 4, UInt32(Date().timeIntervalSince1970) & 0xffffffff)
        putStr(&hdr, 8, "iNodeClient", 32)
        putU32LE(&hdr, 40, msgId)
        putU32LE(&hdr, 44, UInt32(payload.count))

        let fd = open(inodeNpipePath, O_RDWR)
        guard fd >= 0 else {
            log("无法打开 iNode 本地通信管道 \(inodeNpipePath)")
            return false
        }
        defer { close(fd) }

        return hdr.withUnsafeBufferPointer { hb in
            payload.withUnsafeBufferPointer { pb in
                var iov = [
                    iovec(iov_base: UnsafeMutableRawPointer(mutating: hb.baseAddress), iov_len: hdr.count),
                    iovec(iov_base: UnsafeMutableRawPointer(mutating: pb.baseAddress), iov_len: payload.count)
                ]
                let written = writev(fd, &iov, 2)
                return written == Int(hdr.count + payload.count)
            }
        }
    }

    // UDP 127.0.0.1:50001 查询场景状态：返回厂家下层状态码（1=未连接，0/3=连接中或断开中，2=已连接在线）
    static func inodeUdpState(coid: Int) -> Int? {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        var tv = timeval(tv_sec: 0, tv_usec: 350_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var pkt = [UInt8](repeating: 0, count: 12)
        putU16BE(&pkt, 0, 7000)
        putU16BE(&pkt, 2, UInt16(coid & 0xffff))
        pkt[8] = 7

        var dst = sockaddr_in()
        dst.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        dst.sin_family = sa_family_t(AF_INET)
        dst.sin_port = UInt16(50001).bigEndian
        dst.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))

        let sent = pkt.withUnsafeBytes { pb in
            withUnsafePointer(to: &dst) { dp in
                dp.withMemoryRebound(to: sockaddr.self, capacity: 1) { sp in
                    sendto(fd, pb.baseAddress, pkt.count, 0, sp, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
        guard sent == pkt.count else { return nil }

        var buf = [UInt8](repeating: 0, count: 4096)
        let got = recvfrom(fd, &buf, buf.count, 0, nil, nil)
        guard got >= 18 else { return nil }
        // 报文头 12 字节，回复消息类型在偏移 8，属性 TLV 从 12 开始（tag 0x15 为状态值）
        guard buf[8] == 8 else { return nil }
        var i = 12
        while i + 2 <= Int(got) {
            let tag = Int(buf[i])
            let rlen = Int(buf[i + 1])
            guard rlen >= 2, i + rlen <= Int(got) else { break }
            if tag == 0x15 && rlen >= 6 {
                return (Int(buf[i + 2]) << 24) | (Int(buf[i + 3]) << 16) | (Int(buf[i + 4]) << 8) | Int(buf[i + 5])
            }
            i += rlen
        }
        return nil
    }

    static func iNodeStatus() -> INodeStatus {
        var st = INodeStatus()
        let scenes = loadINodeScenes()
        if scenes.isEmpty { return iNodeStatusFromLog() }
        var gotAnyReply = false
        for s in scenes {
            if let cid = Int(s.coid), let v = inodeUdpState(coid: cid) {
                gotAnyReply = true
                if v == 2 {
                    st.connected = true
                    st.coid = s.coid
                    return st
                }
            }
        }
        if gotAnyReply { return st }
        return iNodeStatusFromLog()
    }

    static func findUniApp() -> NSRunningApplication? {
        return NSWorkspace.shared.runningApplications.first {
            $0.executableURL?.path == uniAppPath + "/Contents/MacOS/UniVPN"
        }
    }

    private static func processRunning(_ name: String) -> Bool {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/pgrep")
        p.arguments = ["-x", name]
        p.standardOutput = Pipe()
        p.standardError = Pipe()
        try? p.run()
        p.waitUntilExit()
        return p.terminationStatus == 0
    }

    private static func buildINodeAuthPayload(coid: String, kv: [String: String], plainPw: [UInt8]) -> [UInt8]? {
        guard let cid = Int32(coid), plainPw.count < 127 else { return nil }
        var p = [UInt8](repeating: 0, count: 0xeaf)
        // 外层 12 字节负载头：innerType=1（启动）、connId、结构体长度 0xea0
        putI32LE(&p, 0, 1)
        putI32LE(&p, 4, cid)
        putI32LE(&p, 8, 0xea0)
        // _SslvpnUser 结构体起始偏移 S = 12
        let S = 12
        putI32LE(&p, S + 0x00, 7000)
        putI32LE(&p, S + 0x04, cid)
        putI32LE(&p, S + 0x10, 1)
        putStr(&p, S + 0x14, kv["USER_NAME"] ?? "", 0x7f)
        for (i, b) in plainPw.enumerated() { p[S + 0x95 + i] = b }
        putI32LE(&p, S + 0x118, 1)
        putI32LE(&p, S + 0x11c, 0)
        putI32LE(&p, S + 0x124, Int32(kv["REMOTEIP"] ?? "0") ?? 0)
        putI32LE(&p, S + 0x128, Int32(kv["REMOTEPOTR"] ?? "10444") ?? 10444)
        putI32LE(&p, S + 0x12c, Int32(kv["REAUTHINTERVAL"] ?? "0") ?? 0)
        putI32LE(&p, S + 0x130, Int32(kv["REAUTHTIMES"] ?? "0") ?? 0)
        putI32LE(&p, S + 0x134, Int32(kv["DOMAINID"] ?? "-1") ?? -1)
        // DOMAINNAME (S+0x138) 保持空串：网关不下发域列表时非空会触发 qryVpnPara 失败
        putI32LE(&p, S + 0x1b8, Int32(kv["AUTHTYPE"] ?? "15") ?? 15)
        putStr(&p, S + 0x1bc, kv["AUTHNAME"] ?? "RADIUS", 0x40)
        // AuthProto = 1（官方默认协议版本，0 会导致 TLS 握手 tlsv1 alert protocol version）
        putI32LE(&p, S + 0x94c, 1)

        let gw = (kv["STRREMOTEIP"] ?? "").components(separatedBy: ":").first ?? ""
        let host = (kv["STRREMOTEHOST"].map { $0.isEmpty ? gw : $0 }) ?? gw
        putStr(&p, 0x430, host, 128)
        putStr(&p, 0x4b0, gw, 64)
        return p
    }

    // 官方认证参数/网关版本预查询（SslvpnMsgProc innerType=200 -> CSslVpnMgr::queryVpnAuthParam）。
    // 直接连接（innerType=1）在厂家后台走的是 startConn(false)，依赖 CHttpsAuth 单例内存中已缓存的网关版本号；
    // 机器或 AuthenMngService 重启后该缓存清零，会跳过版本探测退回老式 V3 login_submit.cgi，
    // 被 7.0/60P 新固件网关以 HTTP 400 拒绝。连接前先发送一次 innerType=200 探测：
    // 后台请求 /svpn/index.cgi 并跟随 302 到 /client_getinfo.cgi（Server: SSLVPN-Gateway/7.0），
    // 从而把单例网关版本置为 7.0，随后连接自动走 V7 XML 认证（/_xml/login.cgi）。
    private static func buildINodeAuthParamQueryPayload(coid: String, kv: [String: String]) -> [UInt8]? {
        guard let cid = Int32(coid) else { return nil }
        var q = [UInt8](repeating: 0, count: 0xeaf)
        putI32LE(&q, 0, 200)
        putI32LE(&q, 4, cid)
        putI32LE(&q, 8, 0xea0)
        // _SslvpnDomainListReq 起始偏移 S = 12
        let S = 12
        putI32LE(&q, S + 0x00, Int32(kv["AUTHTYPE"] ?? "15") ?? 15)
        putI32LE(&q, S + 0x04, Int32(kv["REMOTEPOTR"] ?? "10444") ?? 10444)
        let gw = (kv["STRREMOTEIP"] ?? "").components(separatedBy: ":").first ?? ""
        putStr(&q, S + 0x08, gw, 64)
        // 结构体 +0x578 为 AuthProto/TLS 协议标志：为 0 会导致握手 tlsv1 alert protocol version
        putI32LE(&q, S + 0x578, 1)
        putI32LE(&q, S + 0x57c, 0)
        putI32LE(&q, S + 0x580, 0)
        return q
    }

    // MARK: - iNode NPIPE 线程池护航 + 官方 UDP 登出通道

    private static let inodePoolHelperDir = "/tmp/vpn-switcher-inode-rt"
    private static let inodePoolHelperBin = "/tmp/vpn-switcher-inode-rt/iNodeTray"
    private static let inodePoolHelperPidFile = "/tmp/vpn-switcher-inode-rt/helper.pid"

    // 无界面模式下，厂家库会在连接/断开后向 NPIPE 线程池投递 EAD_AUTH_REQ（MsgType 21）。
    // 其处理函数 procEadAuthReq 会循环 pgrep iNodeTray 直到官方 UI 进程出现（官方 UI 不开时最多占死全部 5 个工作线程，
    // 导致后续所有 NPIPE 连接/断开消息无人处理）。这里用一个 0 CPU、约 300KB 内存的 sleep 副本（仅 comm 名匹配 pgrep）
    // 让该循环立即退出，其后续 domain 超时（<=10s）与参数校验失败会自然返回，工作线程随之归还线程池。
    // 只启动/终止本目录下自建的这个进程，绝不触碰真正的官方 iNodeTray 进程。
    private static func isOurPoolHelper(_ pid: Int32) -> Bool {
        guard pid > 0 else { return false }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/ps")
        p.arguments = ["-p", String(pid), "-o", "comm="]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = Pipe()
        guard (try? p.run()) != nil else { return false }
        p.waitUntilExit()
        let out = String(data: pipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return out == inodePoolHelperBin
    }

    private static func spawnPoolUnblocker(seconds: Int) {
        let fm = FileManager.default
        try? fm.createDirectory(atPath: inodePoolHelperDir, withIntermediateDirectories: true)
        if !fm.fileExists(atPath: inodePoolHelperBin) {
            do {
                try fm.copyItem(atPath: "/bin/sleep", toPath: inodePoolHelperBin)
            } catch { return }
        }
        chmod(inodePoolHelperBin, 0o755)
        let p = Process()
        p.executableURL = URL(fileURLWithPath: inodePoolHelperBin)
        p.arguments = [String(seconds)]
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        do {
            try p.run()
            try? String(p.processIdentifier).write(toFile: inodePoolHelperPidFile, atomically: true, encoding: .utf8)
        } catch {
            log("启动 iNode NPIPE 线程池护航进程失败：\(error.localizedDescription)")
        }
    }

    private static func ensureINodePoolUnblocker() {
        if let s = try? String(contentsOfFile: inodePoolHelperPidFile, encoding: .utf8),
           let pid = Int32(s.trimmingCharacters(in: .whitespacesAndNewlines)),
           kill(pid, 0) == 0, isOurPoolHelper(pid) {
            return
        }
        spawnPoolUnblocker(seconds: 3600)
    }

    private static func stopINodePoolUnblocker() {
        guard let s = try? String(contentsOfFile: inodePoolHelperPidFile, encoding: .utf8),
              let pid = Int32(s.trimmingCharacters(in: .whitespacesAndNewlines)) else { return }
        try? FileManager.default.removeItem(atPath: inodePoolHelperPidFile)
        if isOurPoolHelper(pid) {
            kill(pid, SIGTERM)
        }
    }

    // 断开收尾后厂家库仍可能投递迟到的 EAD 消息：先保留护航 25 秒再让其自行退出，保证空闲时不留任何后台进程
    private static func releasePoolUnblockerAfterDisconnect() {
        stopINodePoolUnblocker()
        spawnPoolUnblocker(seconds: 25)
    }

    // 官方 iNodecmd 登出协议：UDP 127.0.0.1:50001，12 字节头 MsgType=3（协议号 7000、Connect ID=内部连接 ID）。
    // 由后台独立的 procMain 线程直接执行 CSslVpnMgr::stopConn，不经过会被 EAD 占满的 NPIPE 线程池。
    // 注意内部连接 ID（connId）等于会话启动时的编号（可能是已删除场景的 700x），与当前磁盘上的 .icnf 场景号未必一致，
    // 而后台只按内部 connId 精确匹配才执行 stopConn（不匹配时毫秒级直接返回，无副作用）。因此覆盖发送候选编号。
    @discardableResult
    private static func sendINodeUdpLogoff(coids: Set<Int>) -> Bool {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return false }
        defer { close(fd) }

        var dst = sockaddr_in()
        dst.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        dst.sin_family = sa_family_t(AF_INET)
        dst.sin_port = UInt16(50001).bigEndian
        dst.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))

        var anySent = false
        for cid in coids.sorted() where cid >= 0 && cid <= 0xffff {
            var pkt = [UInt8](repeating: 0, count: 12)
            putU16BE(&pkt, 0, 7000)
            putU16BE(&pkt, 2, UInt16(cid))
            pkt[8] = 3
            let sent = pkt.withUnsafeBytes { pb in
                withUnsafePointer(to: &dst) { dp in
                    dp.withMemoryRebound(to: sockaddr.self, capacity: 1) { sp in
                        sendto(fd, pb.baseAddress, pkt.count, 0, sp, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }
            if sent == pkt.count { anySent = true }
        }
        return anySent
    }

    /// 无界面原生连接/切换 iNode 场景（内核自动先断旧场景再连新场景）
    // 厂家 SSLVPN 日志增量读取器：从打开时的文件末尾往后只读新增字节，用 Latin1 无损单字节映射匹配 ASCII 关键字，
    // 不受 GBK 多字节跨块影响，也不重复扫描几十 MB 的历史日志。
    private final class INodeLogTail {
        private let fd: Int32
        private var acc = [UInt8]()
        init?() {
            guard let path = latestINodeLogPath() else { return nil }
            let f = open(path, O_RDONLY)
            guard f >= 0 else { return nil }
            fd = f
            _ = lseek(fd, 0, SEEK_END)
        }
        deinit { _ = close(fd) }

        func readNew() -> String {
            var tmp = [UInt8](repeating: 0, count: 65536)
            while true {
                let n = tmp.withUnsafeMutableBytes { Darwin.read(fd, $0.baseAddress, $0.count) }
                if n <= 0 { break }
                acc.append(contentsOf: tmp[0..<Int(n)])
                if n < 65536 { break }
            }
            if acc.count > 2 * 1024 * 1024 { acc.removeFirst(acc.count - 1024 * 1024) }
            return String(bytes: acc, encoding: .isoLatin1) ?? ""
        }

        func mark() {
            _ = readNew()
            acc.removeAll(keepingCapacity: true)
        }
    }

    // 后台 AuthenMngService 的身份标识（PID + 启动时间），用于判断 V7 协议版本缓存是否因后台重启而失效
    private static func inodeDaemonIdentity() -> String? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/pgrep")
        p.arguments = ["-x", "AuthenMngService"]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = Pipe()
        guard (try? p.run()) != nil else { return nil }
        p.waitUntilExit()
        let pidOut = String(data: pipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        guard let pid = pidOut.split(separator: "\n").first.map(String.init), !pid.isEmpty else { return nil }
        let p2 = Process()
        p2.executableURL = URL(fileURLWithPath: "/bin/ps")
        p2.arguments = ["-o", "lstart=", "-p", pid]
        let pipe2 = Pipe()
        p2.standardOutput = pipe2
        p2.standardError = Pipe()
        guard (try? p2.run()) != nil else { return nil }
        p2.waitUntilExit()
        let ls = String(data: pipe2.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return pid + "|" + ls
    }

    private static let inodeV7CacheFile = "/tmp/vpn-switcher-inode-v7cache.txt"

    private static func isINodeV7Cached(gw: String) -> Bool {
        guard let id = inodeDaemonIdentity(),
              let raw = try? String(contentsOfFile: inodeV7CacheFile, encoding: .utf8) else { return false }
        let parts = raw.trimmingCharacters(in: .whitespacesAndNewlines).components(separatedBy: "\n")
        return parts.count == 2 && parts[0] == id && parts[1] == gw
    }

    private static func saveINodeV7Cache(gw: String) {
        guard let id = inodeDaemonIdentity() else { return }
        try? "\(id)\n\(gw)".write(toFile: inodeV7CacheFile, atomically: true, encoding: .utf8)
    }

    private static func clearINodeV7Cache() {
        try? FileManager.default.removeItem(atPath: inodeV7CacheFile)
    }

    // 本机 utun 上是否存在隧道 IPv4（getifaddrs 纯本地系统调用，微秒级；macOS 自带 utun 只有 IPv6 link-local）
    private static func inodeTunnelIPv4Present() -> Bool {
        var addrs: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&addrs) == 0, let first = addrs else { return false }
        defer { freeifaddrs(first) }
        var cur: UnsafeMutablePointer<ifaddrs>? = first
        while let a = cur {
            let name = String(cString: a.pointee.ifa_name)
            if name.hasPrefix("utun"), let sa = a.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
                var addr = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
                var hostBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                if inet_ntop(AF_INET, &addr, &hostBuf, socklen_t(INET_ADDRSTRLEN)) != nil {
                    let ip = String(cString: hostBuf)
                    if !ip.hasPrefix("169.254.") { return true }
                }
            }
            cur = a.pointee.ifa_next
        }
        return false
    }

    static func switchINode(to scene: INodeScene, scenes: [INodeScene]) -> Bool {
        guard FileManager.default.fileExists(atPath: inodeNpipePath) && processRunning("AuthenMngService") else {
            log("iNode 后台服务 AuthenMngService 未运行（请确认已安装 iNode 且系统守护服务已启动）")
            return false
        }
        guard let cid = Int(scene.coid) else { return false }
        let st0 = iNodeStatus()
        if st0.connected && st0.coid == scene.coid && inodeUdpState(coid: cid) == 2 && inodeTunnelIPv4Present() {
            ensureINodePoolUnblocker()
            log("iNode 已连接到 \(scene.name)")
            return true
        }
        let kv = readICNF(coid: scene.coid)
        guard !kv.isEmpty, let enc = kv["PASSWORD"], !enc.isEmpty, let pw = decryptINodePassword(enc) else {
            log("读取或解密 iNode 配置失败：\(scene.name)（\(scene.coid).icnf）")
            return false
        }
        guard let payload = buildINodeAuthPayload(coid: scene.coid, kv: kv, plainPw: pw) else {
            log("构造 iNode 认证负载失败")
            return false
        }
        let gw = (kv["STRREMOTEIP"] ?? "").components(separatedBy: ":").first ?? ""

        ensureINodePoolUnblocker()
        // 若紧接在上一次快速断开后重连，厂家后台 StopConn 还有收尾线程在跑（status 尚未归零），
        // 事件驱动等其回到空闲态再发连接，避免新连接被忽略或与旧 StopConn 并发冲突（正常已空闲则 0 等待）。
        let idleDeadline = Date().addingTimeInterval(10)
        while Date() < idleDeadline {
            let u = inodeUdpState(coid: cid)
            if u == nil || u == 1 { break }
            usleep(150_000)
        }
        // 厂家后台在 Tunnel Build SUCCESSFULLY 后还会固定 sleep 4 秒才把状态置为 8；
        // 这里直接增量盯「隧道建成」事件并辅以 UDP 在线状态，隧道真正就绪即返回，不再多等厂家收尾 sleep。
        var skippedPreQuery = false
        for round in 0..<2 {
            let forcePreQuery = (round == 1)
            let tail = INodeLogTail()
            if !forcePreQuery && !gw.isEmpty && isINodeV7Cached(gw: gw) {
                skippedPreQuery = true
            } else if let qp = buildINodeAuthParamQueryPayload(coid: scene.coid, kv: kv) {
                skippedPreQuery = false
                log("预探测 iNode 网关协议版本（自动识别 V7/V3）：\(scene.name)")
                _ = sendINodeNpipe(msgId: 5, payload: qp)
                // 事件驱动等待探测完成（正常约 0.5s），替代原来的固定 0.9s 盲等
                if let tail = tail {
                    let qDeadline = Date().addingTimeInterval(3)
                    while Date() < qDeadline {
                        let s = tail.readNew()
                        if s.contains("getAuthParam: the response is OK") {
                            saveINodeV7Cache(gw: gw)
                            break
                        }
                        if s.contains("qryAuthParam: failed") { break }
                        usleep(50_000)
                    }
                    tail.mark()
                } else {
                    usleep(900_000)
                }
            }

            log("无界面发送 iNode 连接指令：\(scene.name)（coid=\(scene.coid)，无需启动官方窗口）")
            guard sendINodeNpipe(msgId: 5, payload: payload) else { return false }

            var sawActive = false
            var tick = 0
            let deadline = Date().addingTimeInterval(60)
            var authRejected = false
            while Date() < deadline {
                usleep(200_000)
                tick += 1
                if let tail = tail {
                    let s = tail.readNew()
                    // 等厂家状态正式落定为 8（Tunnel Build SUCCESSFULLY 后还有 4s 收尾才置 8），保证紧接着断开/重连状态一致
                    if s.contains("start connection success.status = 8.") && inodeTunnelIPv4Present() {
                        log("iNode 已连接（内核直控）：\(scene.name)")
                        return true
                    }
                    if s.contains("Failed to be authenticated by the remote gateway") {
                        authRejected = true
                        break
                    }
                }
                // UDP 仅用于失败回退检测；成功以日志 status=8 为准，避免在 status=8 前 1~2s 的 UDP 提前翻转窗口返回
                if tick % 3 == 0, let v = inodeUdpState(coid: cid) {
                    if v != 1 { sawActive = true }
                    if v == 1 && sawActive { authRejected = true; break }
                }
            }

            if authRejected && skippedPreQuery && round == 0 {
                log("跳过预探测后连接被拒，清除缓存并补做一次协议预探测")
                clearINodeV7Cache()
                continue
            }
            log(authRejected ? "iNode 连接被网关拒绝或认证失败：\(scene.name)" : "iNode 连接超时：\(scene.name)")
            return false
        }
        return false
    }

    /// 无界面断开 iNode 当前连接（UDP 官方登出通道，不受 NPIPE 线程池占用影响）
    static func disconnectINode() -> Bool {
        let scenes = loadINodeScenes()
        guard processRunning("AuthenMngService") else {
            log("iNode 后台服务未运行")
            return false
        }
        let st0 = iNodeStatus()
        // 只对当前在线的 coid 做轻量 UDP 查询（单次 <1ms），避免全场景遍历及大日志兜底
        var watchCoids = scenes.compactMap { Int($0.coid) }.filter { inodeUdpState(coid: $0) == 2 }
        let allSceneCoids = Array(Set(scenes.compactMap { Int($0.coid) } + [7000]))
        if watchCoids.isEmpty { watchCoids = allSceneCoids }
        func isUdpOnline() -> Bool {
            for c in watchCoids where inodeUdpState(coid: c) == 2 { return true }
            return false
        }
        // utun 已有隧道 IPv4 也说明隧道已建好（可能刚 Tunnel Build 完、厂家 status 尚未落 8），绝不能误判为「尚未连接」
        if !isUdpOnline() && !st0.connected && !inodeTunnelIPv4Present() {
            log("iNode 尚未连接")
            releasePoolUnblockerAfterDisconnect()
            return true
        }

        let candidates = Set(allSceneCoids)

        // 断开期间保持护航进程存活，确保厂家 StopConn 触发的 EAD 收尾消息不会占死 NPIPE 线程
        ensureINodePoolUnblocker()
        log("无界面发送 iNode 断开指令…（官方登出通道）")

        // 厂家在收到 logout.cgi 200 OK 后还会固定 sleep 4 秒才置 status=0；提前识别网关登出成功即视为完成
        func finishCheck(_ s: String) -> Bool {
            let sawShut = s.contains("svpn.cli.shut: success.")
            var sawGwLogoutOk = false
            if let r = s.range(of: "GET /_xml/logout.cgi") {
                sawGwLogoutOk = s[r.upperBound...].contains("RspData HTTP/1.1 200 OK")
            }
            let sawStopSuccess = s.contains("StopConn: stop connection success")
            if sawShut && sawGwLogoutOk { return true }
            if sawStopSuccess && !isUdpOnline() { return true }
            return false
        }

        if let tail = INodeLogTail() {
            tail.mark()
            _ = sendINodeUdpLogoff(coids: candidates)
            let deadline = Date().addingTimeInterval(12)
            while Date() < deadline {
                usleep(200_000)
                if finishCheck(tail.readNew()) {
                    releasePoolUnblockerAfterDisconnect()
                    log("iNode 已断开")
                    return true
                }
            }
            // 超时兜底：补发一次登出并轻量确认
            _ = sendINodeUdpLogoff(coids: candidates)
            let second = Date().addingTimeInterval(8)
            while Date() < second {
                usleep(300_000)
                if !isUdpOnline() || finishCheck(tail.readNew()) {
                    releasePoolUnblockerAfterDisconnect()
                    log("iNode 已断开")
                    return true
                }
            }
            let ok = !isUdpOnline()
            if ok { releasePoolUnblockerAfterDisconnect() }
            return ok
        }

        _ = sendINodeUdpLogoff(coids: candidates)
        let deadline = Date().addingTimeInterval(12)
        while Date() < deadline {
            usleep(300_000)
            if !isUdpOnline() {
                releasePoolUnblockerAfterDisconnect()
                log("iNode 已断开")
                return true
            }
        }
        return !isUdpOnline()
    }

    // MARK: 在切换器中直接新增连接（iNode 场景 / UniVPN 项目）

    private static func encryptINodePassword(_ plain: [UInt8]) -> String? {
        guard let h = inodeCryptoHandle, let sym = dlsym(h, "utl_encrpt"), !plain.isEmpty else { return nil }
        typealias EncFn = @convention(c) (UnsafeMutablePointer<CChar>, Int32, UnsafePointer<CChar>, Int32, UnsafeMutableRawPointer?) -> Int32
        let fn = unsafeBitCast(sym, to: EncFn.self)
        var out = [CChar](repeating: 0, count: 1024)
        let cap = Int32(out.count)
        let rc = plain.withUnsafeBytes { raw -> Int32 in
            guard let base = raw.baseAddress else { return -1 }
            return fn(&out, cap, base.assumingMemoryBound(to: CChar.self), Int32(plain.count), nil)
        }
        guard rc == 0 else { return nil }
        let enc = String(cString: out)
        // 自校验：确保厂家解密函数能解回原文
        guard let back = decryptINodePassword(enc), back == plain else { return nil }
        return enc
    }

    private static func inodeRemoteIPInt(_ host: String) -> UInt32 {
        var addr = in_addr()
        if inet_pton(AF_INET, host, &addr) == 1 { return addr.s_addr }
        // 域名则解析第一个 IPv4 地址；失败返回 0（连接负载会走 STRREMOTEHOST 域名）
        var hints = addrinfo()
        hints.ai_family = AF_INET
        hints.ai_socktype = SOCK_STREAM
        var res: UnsafeMutablePointer<addrinfo>? = nil
        if getaddrinfo(host, nil, &hints, &res) == 0, let r = res {
            defer { freeaddrinfo(res) }
            if let sa = r.pointee.ai_addr?.withMemoryRebound(to: sockaddr_in.self, capacity: 1, { $0.pointee }) {
                return sa.sin_addr.s_addr
            }
        }
        return 0
    }

    private static func xmlEscape(_ s: String) -> String {
        s.replacingOccurrences(of: "&", with: "&amp;")
            .replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;")
    }

    /// 新增 iNode 场景：加密密码写新 `<coid>.icnf` 并追加到 `locations.xml`，全程无需官方界面
    static func addINodeConnection(name: String, gateway: String, user: String, password: String) -> (Bool, String) {
        let cleanName = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleanName.isEmpty, cleanName.count <= 40,
              cleanName.rangeOfCharacter(from: CharacterSet(charactersIn: "<>\n\r")) == nil else {
            return (false, "场景名称不能为空，且不能包含 < > 或换行")
        }
        let scenes = loadINodeScenes()
        if scenes.contains(where: { $0.name == cleanName }) {
            return (false, "已存在同名 iNode 场景：\(cleanName)")
        }
        guard let (host, port) = UniCoreManager.parseGateway(gateway, defaultPort: 10444) else {
            return (false, "网关地址格式不正确（示例：1.2.3.4:10444）")
        }
        let cleanUser = user.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleanUser.isEmpty, cleanUser.count <= 100,
              cleanUser.rangeOfCharacter(from: CharacterSet.newlines) == nil else {
            return (false, "用户名不能为空")
        }
        let pwBytes = Array(password.utf8)
        guard !pwBytes.isEmpty, pwBytes.count < 120, !password.contains("\n"), !password.contains("\r"), !password.contains("\0") else {
            return (false, "密码不能为空、不超过 120 个英文字节，且不能包含换行")
        }
        guard FileManager.default.isWritableFile(atPath: inodeClientFiles + "/7000") else {
            return (false, "无权限写入 iNode 配置目录，请确认 iNode 已安装")
        }
        guard let enc = encryptINodePassword(pwBytes) else {
            return (false, "调用 iNode 厂家加密库失败（libiNodeUtility.dylib utl_encrpt）")
        }

        let used = scenes.compactMap { Int($0.coid) }
        var newCoid = max(7000, used.max() ?? 7000) + 1
        while FileManager.default.fileExists(atPath: inodeClientFiles + "/7000/\(newCoid).icnf") { newCoid += 1 }

        let remoteIP = inodeRemoteIPInt(host)
        let isLiteralIP = { var a = in_addr(); return inet_pton(AF_INET, host, &a) == 1 }()
        let strHost = isLiteralIP ? "" : host
        let kv: [(String, String)] = [
            ("CONNECT_NAME", cleanName),
            ("COIDENT", String(newCoid)),
            ("USER_NAME", cleanUser),
            ("SAVE_USERNAME", "1"),
            ("PASSWORD", enc),
            ("SAVE_PASSWORD", "1"),
            ("MSGAUTH", "0"),
            ("RSA", "0"),
            ("AUTO_AUTHEN", "0"),
            ("ONLINE_STATUS", "0"),
            ("CHOOSECERT", "0"),
            ("REAUTHTIMES", "3"),
            ("REAUTHINTERVAL", "5"),
            ("AUTHTYPE", "15"),
            ("AUTHNAME", "RADIUS"),
            ("REMOTEIP", String(remoteIP)),
            ("REMOTEPOTR", String(port)),
            ("DOMAINID", "-1"),
            ("DOMAINNAME", ""),
            ("AUTHMODE", "0"),
            ("STRREMOTEIP", "\(host):\(port)"),
            ("STRREMOTEHOST", strHost),
            ("VERIFYSERVER", "0"),
            ("TLS_VERSION", "1"),
            ("CERT_TYPE", "0"),
            ("ROOTFILE", ""),
            ("CLIENTFILE", ""),
            ("CLIENTCERTPWD", "c+PckpVimj0="),
            ("NEED_RESUME_CONN", "0"),
        ]
        // 与官方 .icnf 格式保持一致（行尾 \t\n）
        let icnfText = kv.map { "\($0.0)=\($0.1)\t\n" }.joined()
        let icnfPath = inodeClientFiles + "/7000/\(newCoid).icnf"
        guard let originalXml = readText(inodeLocations), originalXml.contains("</locations>") else {
            return (false, "读取 iNode locations.xml 失败")
        }
        do {
            try icnfText.write(toFile: icnfPath, atomically: false, encoding: .utf8)
            try FileManager.default.setAttributes([.posixPermissions: 0o666], ofItemAtPath: icnfPath)
            let entry = """
                        <location>
                            <name>\(xmlEscape(cleanName))</name>
                            <connections>
                                <connection>
                                    <proto>7000</proto>
                                    <coident>\(newCoid)</coident>
                                </connection>
                            </connections>
                        </location>

            """
            let newXml = originalXml.replacingOccurrences(of: "</locations>", with: entry + "        </locations>")
            try newXml.write(toFile: inodeLocations, atomically: true, encoding: .utf8)
        } catch {
            try? FileManager.default.removeItem(atPath: icnfPath)
            return (false, "写入 iNode 配置失败：\(error.localizedDescription)")
        }

        if loadINodeScenes().contains(where: { $0.coid == String(newCoid) }) {
            return (true, "已新增 iNode 场景「\(cleanName)」（编号 \(newCoid)，网关 \(host):\(port)），可直接点击连接")
        }
        try? FileManager.default.removeItem(atPath: icnfPath)
        try? originalXml.write(toFile: inodeLocations, atomically: true, encoding: .utf8)
        return (false, "新增后未在场景列表中读到该项目，已回滚")
    }

    static func addUniConnection(name: String, gateway: String, user: String, password: String) -> (Bool, String) {
        do {
            let s = try UniCoreManager.shared.addSession(name: name, gateway: gateway, user: user, password: password)
            return (true, "已新增 UniVPN 项目「\(s.displayName)」（账号 \(s.user)，网关 \(s.lastAddr)）")
        } catch {
            return (false, error.localizedDescription)
        }
    }

    // MARK: UniVPN 配置与状态

    struct Sysconfig {
        var sessions: [UniSession] = []
        var lastAccess: String = ""
        var raw: String = ""
    }

    static func parseSysconfig(_ text: String) -> Sysconfig {
        var sc = Sysconfig()
        sc.raw = text
        var section = ""
        var fields: [String: String] = [:]
        func flush() {
            if section.hasPrefix("Session") {
                if let p = fields["ProfileName"], !p.isEmpty {
                    let num = Int(section.dropFirst("Session".count)) ?? sc.sessions.count
                    sc.sessions.append(UniSession(index: num, profile: p, user: fields["ProfileUser"] ?? "", lastAddr: fields["LastLoginAddr"] ?? ""))
                }
            }
            if section == "ADVANCED" {
                sc.lastAccess = fields["ClientLastAccessSession"] ?? ""
            }
        }
        for rawLine in text.components(separatedBy: .newlines) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("[") && line.hasSuffix("]") {
                flush()
                section = String(line.dropFirst().dropLast())
                fields = [:]
            } else if let eq = line.firstIndex(of: "=") {
                let k = line[..<eq].trimmingCharacters(in: .whitespaces)
                let v = line[line.index(after: eq)...].trimmingCharacters(in: .whitespaces)
                fields[k] = v
            }
        }
        flush()
        sc.sessions.sort { $0.index < $1.index }
        return sc
    }

    static func loadUniSessions() -> [UniSession] {
        guard let t = readText(uniSysconfig.path) else { return [] }
        return parseSysconfig(t).sessions
    }

    // 交换两个 Session 块的字段内容（保留 [SessionN] 标题），用于让同名项目的指定账号排在前面
    static func swapSessionBodies(_ text: String, _ a: Int, _ b: Int) -> String {
        let lines = text.components(separatedBy: "\n")
        func sectionNum(_ line: String) -> Int? {
            let t = line.trimmingCharacters(in: .whitespaces)
            guard t.hasPrefix("[Session"), t.hasSuffix("]") else { return nil }
            let inner = String(t.dropFirst().dropLast()).dropFirst("Session".count)
            return Int(inner)
        }
        // 找出各 Session 块的行范围（标题行 next; 到下一个 [ 开头行为止）
        func blockRange(_ n: Int) -> (Int, Int)? {
            for (i, l) in lines.enumerated() where sectionNum(l) == n {
                var j = i + 1
                while j < lines.count {
                    let t = lines[j].trimmingCharacters(in: .whitespaces)
                    if t.hasPrefix("[") && t.hasSuffix("]") { break }
                    j += 1
                }
                return (i, j)
            }
            return nil
        }
        guard let ra = blockRange(a), let rb = blockRange(b) else { return text }
        let bodyA = Array(lines[(ra.0 + 1)..<ra.1])
        let bodyB = Array(lines[(rb.0 + 1)..<rb.1])
        // 保持每块字段顺序相同的话直接互换；若长度/顺序不同，这里按原样替换内容
        var out: [String] = []
        var i = 0
        while i < lines.count {
            if i == ra.0 {
                out.append(lines[i])
                out.append(contentsOf: bodyB)
                i = ra.1
            } else if i == rb.0 {
                out.append(lines[i])
                out.append(contentsOf: bodyA)
                i = rb.1
            } else {
                out.append(lines[i])
                i += 1
            }
        }
        return out.joined(separator: "\n")
    }

    static func setLastAccessSession(_ text: String, profile: String) -> String {
        var lines = text.components(separatedBy: "\n")
        var found = false
        for (i, l) in lines.enumerated() {
            if l.trimmingCharacters(in: .whitespaces).hasPrefix("ClientLastAccessSession") {
                lines[i] = "ClientLastAccessSession = \(profile)"
                found = true
            }
        }
        if !found {
            if let idx = lines.firstIndex(where: { $0.trimmingCharacters(in: .whitespaces) == "[ADVANCED]" }) {
                lines.insert("ClientLastAccessSession = \(profile)", at: idx + 1)
            }
        }
        return lines.joined(separator: "\n")
    }

    static var lastUniError: String = ""

    static func uniStatus() -> UniStatus {
        let live = UniCoreManager.shared.liveStatus()
        if !live.running, let ext = UniCoreManager.readExternalState(), ext.connected, uniCSExists(), !UniCoreManager.utunIPv4s().isEmpty {
            var st = UniStatus()
            st.running = true
            st.connected = true
            st.user = ext.user
            st.profile = ext.profile
            st.ipname = ext.profile
            return st
        }
        if live.running {
            var st = UniStatus()
            st.running = true
            st.connected = live.connected
            st.user = live.user
            st.profile = live.profile
            st.ipname = live.profile
            return st
        }
        return uniUIStatus()
    }

    static func uniUIStatus() -> UniStatus {
        var st = UniStatus()
        guard let app = findUniApp() else { return st }
        st.running = true
        guard let text = readText(uniUILog.path) else { return st }
        // 只解析当前 UniVPN 进程这一轮启动之后的日志，避免读到旧进程残留的“已连接”状态
        let marker = "start log number is 0, pid is \(app.processIdentifier)"
        guard let startRange = text.range(of: marker, options: .backwards) else { return st }
        let segment = String(text[startRange.lowerBound...])
        var connected = false
        var user: String? = nil
        var ipname: String? = nil
        for lineSub in segment.split(separator: "\n", omittingEmptySubsequences: true) {
            let line = String(lineSub)
            if let r = line.range(of: "qstr_ipname = ") {
                let rest = String(line[r.upperBound...])
                if let ur = rest.range(of: " qstr_usernameUTF8 = ") {
                    ipname = String(rest[..<ur.lowerBound]).trimmingCharacters(in: .whitespaces)
                    user = String(rest[ur.upperBound...]).trimmingCharacters(in: .whitespaces)
                }
            }
            if line.contains("[Ssl login signal_setLoginSuccess]") { connected = true }
            if line.contains("connetion stop begin") || line.contains("ssl logout finish") { connected = false }
        }
        st.connected = connected && st.running
        st.user = user
        st.ipname = ipname
        return st
    }

    static func axFindButton(_ el: AXUIElement, title: String, depth: Int = 0) -> AXUIElement? {
        if depth > 10 { return nil }
        var roleObj: AnyObject?
        var titleObj: AnyObject?
        AXUIElementCopyAttributeValue(el, kAXRoleAttribute as CFString, &roleObj)
        AXUIElementCopyAttributeValue(el, kAXTitleAttribute as CFString, &titleObj)
        let role = (roleObj as? String) ?? ""
        let t = (titleObj as? String) ?? ""
        if role == "AXButton" && t == title { return el }
        var kidsObj: AnyObject?
        if AXUIElementCopyAttributeValue(el, kAXChildrenAttribute as CFString, &kidsObj) == .success,
           let kids = kidsObj as? [AXUIElement] {
            for k in kids {
                if let f = axFindButton(k, title: title, depth: depth + 1) { return f }
            }
        }
        return nil
    }

    static func pressUniButton(_ title: String) -> Bool {
        guard let app = findUniApp() else { return false }
        let ax = AXUIElementCreateApplication(app.processIdentifier)
        guard let btn = axFindButton(ax, title: title) else { return false }
        let r = AXUIElementPerformAction(btn, kAXPressAction as CFString)
        return r == .success
    }

    static func disconnectUni() -> Bool {
        if UniCoreManager.shared.kernelAlive {
            log("无界面模式断开 UniVPN 并停止内核…")
            let ok = UniCoreManager.shared.disconnectGraceful(stopKernelToo: true)
            log(ok ? "UniVPN 已断开（内核已退出）" : "UniVPN 断开失败")
            return ok
        }
        return disconnectUniUI()
    }

    static func disconnectUniUI() -> Bool {
        let st = uniUIStatus()
        if !st.connected { log("UniVPN 尚未连接"); return true }
        log("断开 UniVPN…")
        let baseline = (readText(uniUILog.path) ?? "").components(separatedBy: "\n").count
        var pressed = false
        for _ in 0..<3 {
            if pressUniButton("Disconnect") { pressed = true; break }
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/open")
            p.arguments = ["-a", uniAppPath]
            try? p.run()
            p.waitUntilExit()
            usleep(900_000)
        }
        _ = pressed
        // 必须等到服务端注销握手完成（ssl logout finish），否则立即杀进程会留下 UniVPNCS 孤儿进程
        let deadline = Date().addingTimeInterval(12)
        var finished = false
        while Date() < deadline {
            usleep(350_000)
            let lines = (readText(uniUILog.path) ?? "").components(separatedBy: "\n")
            if lines.count > baseline {
                let newPart = lines[baseline...].joined(separator: "\n")
                if newPart.contains("ssl logout finish") { finished = true; break }
            }
        }
        if finished {
            usleep(900_000)
            log("UniVPN 已断开")
            return true
        }
        log("UniVPN 断开超时")
        return !uniStatus().connected
    }

    static func uniCSExists() -> Bool {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/pgrep")
        p.arguments = ["-x", "UniVPNCS"]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = pipe
        try? p.run()
        p.waitUntilExit()
        return p.terminationStatus == 0
    }

    static func quitUniApp() {
        if let app = findUniApp() {
            app.terminate()
            let deadline = Date().addingTimeInterval(3)
            while Date() < deadline {
                if findUniApp() == nil { break }
                usleep(120_000)
            }
            if let still = findUniApp() {
                kill(still.processIdentifier, SIGKILL)
            }
        }
        // 等 UniVPNCS 后台服务退出，避免旧服务占着 RPC 端口导致新实例启动失败
        let deadline2 = Date().addingTimeInterval(6)
        while Date() < deadline2 {
            if !uniCSExists() { break }
            usleep(200_000)
        }
        if uniCSExists() {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/pkill")
            p.arguments = ["-x", "UniVPNCS"]
            try? p.run()
            p.waitUntilExit()
            usleep(800_000)
        }
        usleep(500_000)
    }

    static func launchUniApp() {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        p.arguments = ["-na", uniAppPath]
        try? p.run()
        p.waitUntilExit()
    }

    /// 无界面原生内核切换（不启动 Qt UI，原地切换 4 个项目）
    static func switchUni(to session: UniSession) -> Bool {
        do {
            let (dev, ip) = try UniCoreManager.shared.connect(session: session)
            lastUniError = ""
            log("UniVPN 无界面隧道已就绪：\(session.displayName)（\(session.user)）\(dev) \(ip)")
            return true
        } catch {
            lastUniError = error.localizedDescription
            log("UniVPN 无界面切换失败：\(lastUniError)")
            return false
        }
    }

    /// 应用退出前：优雅登出并关闭内核 socket，确保 CS 清理路由/DNS 后退出
    static func gracefulShutdownUni() {
        if UniCoreManager.shared.kernelAlive {
            _ = UniCoreManager.shared.disconnectGraceful(stopKernelToo: true)
        }
    }

    static func switchUniLegacyUI(to session: UniSession) -> Bool {
        guard let raw = readText(uniSysconfig.path) else {
            log("读取 UniVPN sysconfig 失败")
            return false
        }
        let sc = parseSysconfig(raw)
        guard let target = sc.sessions.first(where: { $0.index == session.index }) else {
            log("找不到 UniVPN 会话 \(session.index)")
            return false
        }
        // 正在连接的就是目标账号则直接返回
        let before = uniStatus()
        if before.connected && before.user == target.user {
            log("UniVPN 已连接 \(target.displayName)（\(target.user)）")
            return true
        }
        // 先退出已有 UniVPN 界面
        if before.running || uniCSExists() {
            if before.connected { _ = disconnectUni() }
            quitUniApp()
        }
        // 修改配置：同名项目若目标账号不在第一个匹配位置，交换 Session 块内容
        var text = raw
        let sameProfile = sc.sessions.filter { $0.profile == target.profile }.sorted { $0.index < $1.index }
        if let first = sameProfile.first, first.index != target.index {
            text = swapSessionBodies(text, first.index, target.index)
            log("已切换同名项目的账号顺序：\(target.user)")
        }
        text = setLastAccessSession(text, profile: target.profile)
        do {
            try text.write(toFile: uniSysconfig.path, atomically: true, encoding: .utf8)
        } catch {
            log("写入 sysconfig 失败：\(error)")
            return false
        }
        log("启动 UniVPN 并自动登录 \(target.displayName)（\(target.user)）…")
        launchUniApp()
        let deadline = Date().addingTimeInterval(40)
        while Date() < deadline {
            usleep(800_000)
            let s = uniStatus()
            if s.connected && (target.user.isEmpty || s.user == target.user) {
                log("UniVPN 已连接：\(target.displayName)（\(s.user ?? "")）")
                return true
            }
        }
        log("UniVPN 连接超时或失败，请查看 UniVPN 窗口提示")
        return false
    }

    /// 导出当前 UniVPN 配置（sysconfig.ini、key.ini、config/*.ini）为 zip
    static func exportUniConfig(to zipURL: URL) -> (Bool, String) {
        let fm = FileManager.default
        let tmp = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("UniVPNExport-\(UUID().uuidString)")
        defer { try? fm.removeItem(at: tmp) }
        do {
            try fm.createDirectory(atPath: tmp.appendingPathComponent("config").path, withIntermediateDirectories: true)
            for f in ["sysconfig.ini", "key.ini"] {
                let src = uniDir.appendingPathComponent(f)
                if fm.fileExists(atPath: src.path) { try fm.copyItem(at: src, to: tmp.appendingPathComponent(f)) }
            }
            let cfgSrc = uniDir.appendingPathComponent("config")
            if fm.fileExists(atPath: cfgSrc.path) {
                for item in try fm.contentsOfDirectory(atPath: cfgSrc.path) where item.hasSuffix(".ini") {
                    try fm.copyItem(at: cfgSrc.appendingPathComponent(item), to: tmp.appendingPathComponent("config/\(item)"))
                }
            }
            if fm.fileExists(atPath: zipURL.path) { try fm.removeItem(at: zipURL) }
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
            p.arguments = ["-c", "-k", tmp.path, zipURL.path]
            try p.run()
            p.waitUntilExit()
            return (p.terminationStatus == 0, p.terminationStatus == 0 ? "配置备份已导出（含密码密文，请妥善保管）" : "打包失败")
        } catch { return (false, "导出失败：\(error.localizedDescription)") }
    }

    /// 从 zip 或含 sysconfig.ini 的目录导入配置（自动备份旧配置）
    static func importUniConfig(from srcURL: URL) -> (Bool, String) {
        let fm = FileManager.default
        let tmp = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("UniVPNImport-\(UUID().uuidString)")
        defer { try? fm.removeItem(at: tmp) }
        var baseDir = srcURL
        do {
            try fm.createDirectory(at: tmp, withIntermediateDirectories: true)
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: srcURL.path, isDirectory: &isDir) else { return (false, "路径不存在") }
            if !isDir.boolValue {
                let p = Process()
                p.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
                p.arguments = ["-x", "-k", srcURL.path, tmp.path]
                try p.run()
                p.waitUntilExit()
                guard p.terminationStatus == 0 else { return (false, "解压 zip 失败") }
                baseDir = tmp
            }
            let candidates = (try? fm.contentsOfDirectory(atPath: baseDir.path).map { baseDir.appendingPathComponent($0) }) ?? []
            if !fm.fileExists(atPath: baseDir.appendingPathComponent("sysconfig.ini").path) {
                if let sub = candidates.first(where: { fm.fileExists(atPath: $0.appendingPathComponent("sysconfig.ini").path) }) {
                    baseDir = sub
                }
            }
            guard fm.fileExists(atPath: baseDir.appendingPathComponent("sysconfig.ini").path) else {
                return (false, "未找到 sysconfig.ini，请导入配置备份 zip 或配置目录")
            }
            if UniCoreManager.shared.kernelAlive || uniStatus().connected {
                _ = disconnectUni()
            }
            try fm.createDirectory(atPath: uniDir.path, withIntermediateDirectories: true)
            if fm.fileExists(atPath: uniSysconfig.path) {
                let stamp = String(Date().timeIntervalSince1970)
                let bdir = uniDir.appendingPathComponent("backup_\(stamp)")
                try? fm.createDirectory(atPath: bdir.path, withIntermediateDirectories: true)
                for f in ["sysconfig.ini", "key.ini"] {
                    let s = uniDir.appendingPathComponent(f)
                    if fm.fileExists(atPath: s.path) { try? fm.copyItem(at: s, to: bdir.appendingPathComponent(f)) }
                }
                try? fm.removeItem(at: uniSysconfig)
            }
            try fm.copyItem(at: baseDir.appendingPathComponent("sysconfig.ini"), to: uniSysconfig)
            normalizeIniToUtf8(at: uniSysconfig)
            let keySrc = baseDir.appendingPathComponent("key.ini")
            if fm.fileExists(atPath: keySrc.path) {
                let dst = uniDir.appendingPathComponent("key.ini")
                if fm.fileExists(atPath: dst.path) { try fm.removeItem(at: dst) }
                try fm.copyItem(at: keySrc, to: dst)
            }
            let cfgSrc = baseDir.appendingPathComponent("config")
            if fm.fileExists(atPath: cfgSrc.path) {
                for item in try fm.contentsOfDirectory(atPath: cfgSrc.path) where item.hasSuffix(".ini") {
                    let dst = uniDir.appendingPathComponent("config/\(item)")
                    try? fm.createDirectory(atPath: dst.deletingLastPathComponent().path, withIntermediateDirectories: true)
                    if fm.fileExists(atPath: dst.path) { try fm.removeItem(at: dst) }
                    try fm.copyItem(at: cfgSrc.appendingPathComponent(item), to: dst)
                    normalizeIniToUtf8(at: dst)
                }
            }
            return (true, "配置导入成功，点击菜单项目即可连接")
        } catch { return (false, "导入失败：\(error.localizedDescription)") }
    }
}