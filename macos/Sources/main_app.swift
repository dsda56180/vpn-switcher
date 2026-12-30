import SwiftUI
import AppKit
import ApplicationServices

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        NSAppleEventManager.shared().setEventHandler(
            self,
            andSelector: #selector(handleGetURLEvent(_:withReplyEvent:)),
            forEventClass: AEEventClass(kInternetEventClass),
            andEventID: AEEventID(kAEGetURL)
        )
    }

    @objc func handleGetURLEvent(_ event: NSAppleEventDescriptor, withReplyEvent replyEvent: NSAppleEventDescriptor) {
        guard let s = event.paramDescriptor(forKeyword: AEKeyword(keyDirectObject))?.stringValue,
              let url = URL(string: s) else { return }
        DispatchQueue.main.async {
            VPNController.shared?.handleURL(url)
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        VPNCore.gracefulShutdownUni()
    }
}

final class VPNController: ObservableObject {
    static weak var shared: VPNController?
    @Published var iNodeScenes: [INodeScene] = []
    @Published var uniSessions: [UniSession] = []
    @Published var iNodeConnected: Bool = false
    @Published var iNodeConnectedCoid: String? = nil
    @Published var uniConnected: Bool = false
    @Published var uniUser: String? = nil
    @Published var uniProfile: String? = nil
    @Published var message: String? = nil
    @Published var busy: Bool = false
    @Published var axTrusted: Bool = false

    private var timer: Timer?
    private let workQueue = DispatchQueue(label: "com.daisd.vpnswitcher.work", qos: .userInitiated)

    init() {
        VPNController.shared = self
        refresh()
        timer = Timer.scheduledTimer(withTimeInterval: 1.5, repeats: true) { [weak self] _ in
            self?.refresh()
        }
        RunLoop.main.add(timer!, forMode: .common)
    }

    func refresh() {
        let scenes = VPNCore.loadINodeScenes()
        let sessions = VPNCore.loadUniSessions()
        let ins = VPNCore.iNodeStatus()
        let us = VPNCore.uniStatus()
        let trusted = AXIsProcessTrusted()
        if scenes != iNodeScenes { iNodeScenes = scenes }
        if sessions != uniSessions { uniSessions = sessions }
        if ins.connected != iNodeConnected { iNodeConnected = ins.connected }
        if ins.coid != iNodeConnectedCoid { iNodeConnectedCoid = ins.coid }
        if us.connected != uniConnected { uniConnected = us.connected }
        if us.user != uniUser { uniUser = us.user }
        if us.profile != uniProfile { uniProfile = us.profile }
        if trusted != axTrusted { axTrusted = trusted }
    }

    var menuIcon: String {
        if iNodeConnected && uniConnected { return "lock.shield.fill" }
        if iNodeConnected || uniConnected { return "lock.shield" }
        return "lock.open"
    }

    private func run(_ startMessage: String, _ work: @escaping () -> Bool, done: @escaping (Bool) -> Void) {
        guard !busy else { return }
        busy = true
        message = startMessage
        workQueue.async {
            let ok = work()
            DispatchQueue.main.async {
                self.busy = false
                done(ok)
                self.refresh()
            }
        }
    }

    func selectINode(_ scene: INodeScene) {
        let scenes = iNodeScenes
        run("正在切换 iNode 到 \(scene.name)…", {
            VPNCore.switchINode(to: scene, scenes: scenes)
        }, done: { ok in
            self.message = ok ? "iNode 已连接：\(scene.name)" : "iNode 连接失败，请查看 iNode 窗口提示"
        })
    }

    func disconnectINode() {
        run("正在断开 iNode…", {
            VPNCore.disconnectINode()
        }, done: { ok in
            self.message = ok ? "iNode 已断开" : "iNode 断开失败"
        })
    }

    func selectUni(_ session: UniSession) {
        run("正在无界面连接 UniVPN：\(session.displayName)（\(session.user)）…", {
            VPNCore.switchUni(to: session)
        }, done: { ok in
            let info = UniCoreManager.shared.currentUtunInfo
            self.message = ok
                ? "UniVPN 已连接：\(session.displayName)（\(session.user)）\(info.1)"
                : "UniVPN 连接失败：\(VPNCore.lastUniError)"
        })
    }

    func disconnectUni() {
        run("正在断开 UniVPN…", {
            VPNCore.disconnectUni()
        }, done: { ok in
            self.message = ok ? "UniVPN 已断开，内核已退出" : "UniVPN 断开失败"
        })
    }

    func quitApp() {
        guard !busy else { return }
        busy = true
        message = "正在清理 UniVPN 隧道并退出…"
        workQueue.async {
            VPNCore.gracefulShutdownUni()
            DispatchQueue.main.async {
                NSApp.terminate(nil)
            }
        }
    }

    func handleURL(_ url: URL) {
        guard url.scheme == "vpnswitcher" else { return }
        let comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
        let items = comps?.queryItems ?? []
        if url.host == "uni-disconnect" || url.host == "uni_disconn" {
            disconnectUni()
            return
        }
        if url.host == "uni" {
            let idx = items.first(where: { $0.name == "index" })?.value.flatMap(Int.init)
            if let idx = idx, let s = uniSessions.first(where: { $0.index == idx }) {
                selectUni(s)
            }
        }
    }

    func requestAX() {
        let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(opts)
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
        message = "请在 系统设置 → 隐私与安全性 → 辅助功能 中勾选「VPN切换器」，然后回到菜单操作"
    }

    func refreshManually() {
        message = nil
        refresh()
    }

    func importConfig() {
        NSApp.activate(ignoringOtherApps: true)
        let panel = NSOpenPanel()
        panel.title = "选择 UniVPN 配置备份 zip 或配置目录"
        panel.canChooseFiles = true
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        if panel.runModal() == .OK, let url = panel.url {
            let (_, msg) = VPNCore.importUniConfig(from: url)
            message = msg
            refresh()
        }
    }

    func exportConfig() {
        NSApp.activate(ignoringOtherApps: true)
        let panel = NSSavePanel()
        panel.title = "导出 UniVPN 配置备份"
        panel.nameFieldStringValue = "UniVPN配置备份.zip"
        if panel.runModal() == .OK, let url = panel.url {
            let (_, msg) = VPNCore.exportUniConfig(to: url)
            message = msg
        }
    }
}

struct MenuContentView: View {
    @ObservedObject var controller: VPNController

    func mark(_ active: Bool) -> String { active ? "● " : "○ " }

    var body: some View {
        if let msg = controller.message {
            Text(msg)
            Divider()
        }
        if !controller.iNodeScenes.isEmpty && !controller.axTrusted {
            Button("⚠️ 未授权辅助功能（iNode 自动切换需要，点此授权）") {
                controller.requestAX()
            }
            Divider()
        }
        if !controller.iNodeScenes.isEmpty {
            Section("iNode") {
                ForEach(controller.iNodeScenes) { scene in
                    let active = controller.iNodeConnected && controller.iNodeConnectedCoid == scene.coid
                    Button("\(mark(active))\(scene.name)  \(scene.gateway)") {
                        controller.selectINode(scene)
                    }
                    .disabled(controller.busy)
                }
                if controller.iNodeConnected {
                    Button("断开 iNode") { controller.disconnectINode() }
                        .disabled(controller.busy)
                }
            }
        }
        Section("UniVPN（无界面内核）· 同时只连一个") {
            ForEach(controller.uniSessions) { s in
                let active = controller.uniConnected && (controller.uniProfile == s.profile || controller.uniProfile == nil && controller.uniUser == s.user)
                Button("\(mark(active))\(s.displayName)（\(s.user)）") {
                    controller.selectUni(s)
                }
                .disabled(controller.busy)
            }
            if controller.uniConnected {
                Button("断开 UniVPN") { controller.disconnectUni() }
                    .disabled(controller.busy)
            }
        }
        Divider()
        Button("导入 UniVPN 配置备份…") { controller.importConfig() }
            .disabled(controller.busy)
        Button("导出 UniVPN 配置备份…") { controller.exportConfig() }
        Button("刷新状态") { controller.refreshManually() }
        Button("退出 VPN切换器") { controller.quitApp() }
    }
}

@main
struct VPNSwitcherApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var controller = VPNController()

    var body: some Scene {
        MenuBarExtra {
            MenuContentView(controller: controller)
        } label: {
            Image(systemName: controller.menuIcon)
        }
        .menuBarExtraStyle(.menu)
    }
}
