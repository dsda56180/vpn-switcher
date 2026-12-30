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

    // 通过 iNodeSslvpn 日志判断 iNode 是否已连接以及连接的是哪个 coid
    static func iNodeStatus() -> INodeStatus {
        var st = INodeStatus()
        guard let path = latestINodeLogPath(), let text = readText(path) else { return st }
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
            if line.contains("StopConn: stop connection success") {
                st.connected = false
                st.coid = nil
            }
            if line.contains("svpn.mgr.qryAuthParam: failed")
                || line.contains("failed to connect the remote server")
                || line.contains("StartConn: start connection failed") {
                st.connected = false
                st.coid = nil
            }
        }
        return st
    }

    // MARK: iNode 进程 / 窗口

    static func findINodeApp() -> NSRunningApplication? {
        return NSWorkspace.shared.runningApplications.first {
            $0.executableURL?.path == inodeAppPath + "/Contents/MacOS/iNodeTray"
        }
    }

    static func findUniApp() -> NSRunningApplication? {
        return NSWorkspace.shared.runningApplications.first {
            $0.executableURL?.path == uniAppPath + "/Contents/MacOS/UniVPN"
        }
    }

    static func inodeWindowBounds(pid: pid_t) -> CGRect? {
        guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
        var best: CGRect? = nil
        for w in list {
            guard let ownerPID = w["kCGWindowOwnerPID"] as? pid_t, ownerPID == pid else { continue }
            guard let layer = w["kCGWindowLayer"] as? Int, layer == 0 else { continue }
            guard let b = w["kCGWindowBounds"] as? [String: Any],
                  let x = b["X"] as? CGFloat, let y = b["Y"] as? CGFloat,
                  let width = b["Width"] as? CGFloat, let height = b["Height"] as? CGFloat else { continue }
            if width >= 250 && height >= 400 {
                let rect = CGRect(x: x, y: y, width: width, height: height)
                if best == nil || rect.width * rect.height > best!.width * best!.height { best = rect }
            }
        }
        return best
    }

    static func postKey(_ code: CGKeyCode) {
        let src = CGEventSource(stateID: .hidSystemState)
        CGEvent(keyboardEventSource: src, virtualKey: code, keyDown: true)?.post(tap: .cghidEventTap)
        usleep(60_000)
        CGEvent(keyboardEventSource: src, virtualKey: code, keyDown: false)?.post(tap: .cghidEventTap)
    }

    static func inodeHasDialog(pid: pid_t) -> Bool {
        guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return false }
        for w in list {
            guard let ownerPID = w["kCGWindowOwnerPID"] as? pid_t, ownerPID == pid else { continue }
            guard let layer = w["kCGWindowLayer"] as? Int, layer != 0 else { continue }
            if let b = w["kCGWindowBounds"] as? [String: Any],
               let width = b["Width"] as? CGFloat, let height = b["Height"] as? CGFloat,
               width >= 150 && height >= 80 {
                return true
            }
        }
        return false
    }

    // 关闭 iNode 的 ProcessNotifydlg 提示框（Esc 可关闭）
    static func dismissINodeDialogs(pid: pid_t) {
        guard inodeHasDialog(pid: pid) else { return }
        if let app = findINodeApp() { app.activate(options: [.activateAllWindows]) }
        usleep(350_000)
        postKey(53)
        usleep(600_000)
    }

    static func ensureINodeWindow() -> CGRect? {
        var app = findINodeApp()
        if app == nil {
            let url = URL(fileURLWithPath: inodeAppPath)
            let cfg = NSWorkspace.OpenConfiguration()
            cfg.activates = true
            let sem = DispatchSemaphore(value: 0)
            NSWorkspace.shared.openApplication(at: url, configuration: cfg) { _, _ in sem.signal() }
            _ = sem.wait(timeout: .now() + 6)
            usleep(2_500_000)
            app = findINodeApp()
        }
        guard let running = app else { return nil }
        // 唤起已有窗口
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        p.arguments = ["-a", inodeAppPath]
        try? p.run()
        p.waitUntilExit()
        running.activate(options: [.activateAllWindows])
        usleep(700_000)
        if inodeHasDialog(pid: running.processIdentifier) {
            postKey(53)
            usleep(600_000)
            let p2 = Process()
            p2.executableURL = URL(fileURLWithPath: "/usr/bin/open")
            p2.arguments = ["-a", inodeAppPath]
            try? p2.run()
            p2.waitUntilExit()
            running.activate(options: [.activateAllWindows])
            usleep(600_000)
        }
        for _ in 0..<8 {
            if let rect = inodeWindowBounds(pid: running.processIdentifier) { return rect }
            usleep(300_000)
        }
        return nil
    }

    static func postClick(_ point: CGPoint) {
        let src = CGEventSource(stateID: .hidSystemState)
        CGEvent(mouseEventSource: src, mouseType: .mouseMoved, mouseCursorPosition: point, mouseButton: .left)?.post(tap: .cghidEventTap)
        usleep(120_000)
        CGEvent(mouseEventSource: src, mouseType: .leftMouseDown, mouseCursorPosition: point, mouseButton: .left)?.post(tap: .cghidEventTap)
        usleep(70_000)
        CGEvent(mouseEventSource: src, mouseType: .leftMouseUp, mouseCursorPosition: point, mouseButton: .left)?.post(tap: .cghidEventTap)
    }

    static func inodeConnectButtonPoint(_ b: CGRect) -> CGPoint {
        return CGPoint(x: b.minX + b.width * 0.49, y: b.minY + b.height * 0.722)
    }

    static func inodeSceneTabPoint(_ b: CGRect, index: Int, count: Int) -> CGPoint {
        let n = CGFloat(max(count, 1))
        return CGPoint(x: b.minX + b.width * (CGFloat(index) + 0.5) / n, y: b.minY + b.height * 0.20)
    }

    static func switchINode(to scene: INodeScene, scenes: [INodeScene]) -> Bool {
        guard AXIsProcessTrusted() else {
            log("辅助功能未授权")
            return false
        }
        guard let b = ensureINodeWindow() else {
            log("找不到 iNode 窗口")
            return false
        }
        let st = iNodeStatus()
        if st.connected {
            if st.coid == scene.coid {
                log("iNode 已连接到 \(scene.name)")
                return true
            }
            log("断开当前 iNode 连接…")
            postClick(inodeConnectButtonPoint(b))
            let deadline = Date().addingTimeInterval(8)
            while Date() < deadline {
                usleep(400_000)
                if !iNodeStatus().connected { break }
            }
            if iNodeStatus().connected {
                log("iNode 断开失败")
                return false
            }
        }
        // 重新确保窗口在最前
        guard let b2 = ensureINodeWindow() else { return false }
        let tabPt = inodeSceneTabPoint(b2, index: scene.index, count: scenes.count)
        log("点击场景「\(scene.name)」")
        postClick(tabPt)
        usleep(700_000)
        log("点击连接")
        postClick(inodeConnectButtonPoint(b2))
        let deadline = Date().addingTimeInterval(25)
        while Date() < deadline {
            usleep(500_000)
            let s = iNodeStatus()
            if s.connected && s.coid == scene.coid {
                log("iNode 已连接：\(scene.name)")
                return true
            }
        }
        if let app = findINodeApp() { dismissINodeDialogs(pid: app.processIdentifier) }
        log("iNode 连接超时或失败：\(scene.name)")
        return false
    }

    static func disconnectINode() -> Bool {
        guard AXIsProcessTrusted() else { log("辅助功能未授权"); return false }
        guard let b = ensureINodeWindow() else { log("找不到 iNode 窗口"); return false }
        let st = iNodeStatus()
        if !st.connected { log("iNode 尚未连接"); return true }
        postClick(inodeConnectButtonPoint(b))
        let deadline = Date().addingTimeInterval(8)
        while Date() < deadline {
            usleep(400_000)
            if !iNodeStatus().connected { log("iNode 已断开"); return true }
        }
        log("iNode 断开超时")
        return false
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