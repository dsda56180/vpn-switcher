import Foundation
import AppKit
import ApplicationServices

func printStatus() {
    let scenes = VPNCore.loadINodeScenes()
    let ins = VPNCore.iNodeStatus()
    let sessions = VPNCore.loadUniSessions()
    let us = VPNCore.uniStatus()
    print("AX trusted: \(AXIsProcessTrusted())")
    print("iNode connected=\(ins.connected) coid=\(ins.coid ?? "-")")
    for s in scenes {
        print("  iNode scene[\(s.index)] \(s.name) coid=\(s.coid) gw=\(s.gateway)")
    }
    print("UniVPN running=\(us.running) connected=\(us.connected) user=\(us.user ?? "-") profile=\(us.profile ?? us.ipname ?? "-")")
    for s in sessions {
        print("  Uni[\(s.index)] \(s.profile) user=\(s.user) last=\(s.lastAddr)")
    }
}

// Uni 控制交给常驻菜单栏 App（socket 由常驻进程持有，CLI 退出不会带走隧道）
func sendURLToApp(_ urlStr: String) -> Bool {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: "/usr/bin/open")
    p.arguments = ["-b", "com.daisd.vpnswitcher", urlStr]
    try? p.run()
    p.waitUntilExit()
    return p.terminationStatus == 0
}

func readPasswordArg(_ arg: String) -> String {
    if arg != "-" { return arg }
    let data = FileHandle.standardInput.readDataToEndOfFile()
    var s = String(data: data, encoding: .utf8) ?? ""
    while s.hasSuffix("\n") || s.hasSuffix("\r") { s.removeLast() }
    return s
}

func addViaRunningApp(kind: String, name: String, gateway: String, user: String, password: String) -> (Bool, String) {
    let dir = NSHomeDirectory() + "/.UniVPN"
    try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
    let uuid = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
    let reqPath = "\(dir)/.vpnswitcher_add_\(uuid).json"
    let resPath = "\(dir)/.vpnswitcher_add_\(uuid).result.json"
    let obj: [String: String] = ["kind": kind, "name": name, "gateway": gateway, "user": user, "password": password]
    guard let d = try? JSONSerialization.data(withJSONObject: obj), (try? d.write(to: URL(fileURLWithPath: reqPath), options: .atomic)) != nil else {
        return (false, "写入临时请求失败")
    }
    try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: reqPath)
    guard sendURLToApp("vpnswitcher://\(kind == "inode" ? "add-inode" : "add-uni")?req=\(uuid)") else {
        try? FileManager.default.removeItem(atPath: reqPath)
        return (false, "无法通知常驻菜单栏 App")
    }
    let deadline = Date().addingTimeInterval(60)
    while Date() < deadline {
        Thread.sleep(forTimeInterval: 0.3)
        if let data = FileManager.default.contents(atPath: resPath),
           let o = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] {
            let ok = o["ok"] as? Bool ?? false
            let msg = o["msg"] as? String ?? (ok ? "OK" : "FAIL")
            try? FileManager.default.removeItem(atPath: resPath)
            try? FileManager.default.removeItem(atPath: reqPath)
            return (ok, msg)
        }
    }
    try? FileManager.default.removeItem(atPath: reqPath)
    return (false, "等待菜单栏 App 处理超时")
}

func appIsRunning() -> Bool {
    NSWorkspace.shared.runningApplications.contains { $0.bundleIdentifier == "com.daisd.vpnswitcher" }
}

let args = CommandLine.arguments
if args.count < 2 {
    print("usage: vpnctl --status | --inode <name> | --inode-disconnect | --uni <user|index> | --uni-disconnect")
    print("       vpnctl --add-inode <名称> <网关[:端口]> <用户名> <密码|->")
    print("       vpnctl --add-uni <名称> <网关[:端口]> <用户名> <密码|->   （密码填 - 时从标准输入读取）")
    exit(2)
}
switch args[1] {
case "--add-inode":
    guard args.count >= 6 else { print("usage: vpnctl --add-inode <名称> <网关[:端口]> <用户名> <密码|->"); exit(2) }
    let pw = readPasswordArg(args[5])
    let r = VPNCore.addINodeConnection(name: args[2], gateway: args[3], user: args[4], password: pw)
    print(r.1)
    exit(r.0 ? 0 : 1)
case "--add-uni":
    guard args.count >= 6 else { print("usage: vpnctl --add-uni <名称> <网关[:端口]> <用户名> <密码|->"); exit(2) }
    let pw = readPasswordArg(args[5])
    let r: (Bool, String) = appIsRunning()
        ? addViaRunningApp(kind: "uni", name: args[2], gateway: args[3], user: args[4], password: pw)
        : VPNCore.addUniConnection(name: args[2], gateway: args[3], user: args[4], password: pw)
    print(r.1)
    exit(r.0 ? 0 : 1)
case "--status":
    printStatus()
case "--inode":
    guard args.count >= 3 else { print("missing scene name"); exit(2) }
    let scenes = VPNCore.loadINodeScenes()
    guard let sc = scenes.first(where: { $0.name == args[2] || $0.coid == args[2] }) else {
        print("scene not found: \(args[2])"); exit(2)
    }
    let ok = VPNCore.switchINode(to: sc, scenes: scenes)
    print(ok ? "OK" : "FAIL")
    exit(ok ? 0 : 1)
case "--inode-disconnect":
    let ok = VPNCore.disconnectINode()
    print(ok ? "OK" : "FAIL")
    exit(ok ? 0 : 1)
case "--uni":
    guard args.count >= 3 else { print("missing target"); exit(2) }
    let sessions = VPNCore.loadUniSessions()
    let target = sessions.first(where: { $0.user == args[2] || "\($0.index)" == args[2] || $0.profile == args[2] })
    guard let t = target else { print("session not found: \(args[2])"); exit(2) }
    _ = sendURLToApp("vpnswitcher://uni?index=\(t.index)")
    print("已下发无界面连接指令到常驻切换器：\(t.profile)（\(t.user)）")
    // 轮询状态最多 50s
    let deadline = Date().addingTimeInterval(50)
    while Date() < deadline {
        Thread.sleep(forTimeInterval: 1.0)
        let st = VPNCore.uniStatus()
        if st.connected && st.profile == t.profile && st.user == t.user {
            print("OK 已连接 \(st.profile ?? "") (\(st.user ?? ""))")
            exit(0)
        }
    }
    print("已下发，等待隧道就绪超时（请查看菜单栏切换器顶部消息）")
    exit(1)
case "--uni-disconnect":
    _ = sendURLToApp("vpnswitcher://uni-disconnect")
    let deadline = Date().addingTimeInterval(25)
    while Date() < deadline {
        Thread.sleep(forTimeInterval: 0.8)
        let st = VPNCore.uniStatus()
        if !st.connected && !st.running {
            print("OK 已断开并退出内核")
            exit(0)
        }
    }
    print("OK 已下发断开")
    exit(0)
default:
    print("unknown option")
    exit(2)
}
