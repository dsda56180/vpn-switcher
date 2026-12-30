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

    enum TransitionPhase: Equatable {
        case idle
        case connecting(String)
        case disconnecting(String)
        case succeeded(String)
        case failed(String)

        var text: String {
            switch self {
            case .idle: return ""
            case .connecting(let s), .disconnecting(let s), .succeeded(let s), .failed(let s): return s
            }
        }
    }

    @Published var phase: TransitionPhase = .idle
    private var bannerClearItem: DispatchWorkItem?

    var isTransitioning: Bool {
        switch phase {
        case .connecting, .disconnecting: return true
        default: return false
        }
    }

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
        if isTransitioning { return "arrow.triangle.2.circlepath" }
        if iNodeConnected && uniConnected { return "lock.shield.fill" }
        if iNodeConnected || uniConnected { return "lock.shield" }
        return "lock.open"
    }

    private func setPhase(_ newPhase: TransitionPhase, animation: Animation? = .spring(response: 0.35, dampingFraction: 0.82)) {
        bannerClearItem?.cancel()
        bannerClearItem = nil
        if let a = animation {
            withAnimation(a) { phase = newPhase }
        } else {
            phase = newPhase
        }
        TransitionHUDController.shared.update(phase: newPhase)
    }

    private func scheduleBannerDismiss(after delay: TimeInterval = 3.2) {
        let item = DispatchWorkItem { [weak self] in
            guard let self = self else { return }
            self.message = nil
            self.setPhase(.idle, animation: .easeOut(duration: 0.35))
        }
        bannerClearItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
    }

    private func run(_ startPhase: TransitionPhase, _ work: @escaping () -> Bool, resultMessage: @escaping (Bool) -> String) {
        guard !busy else { return }
        busy = true
        message = startPhase.text
        setPhase(startPhase)
        workQueue.async {
            let ok = work()
            DispatchQueue.main.async {
                let msg = resultMessage(ok)
                self.busy = false
                self.message = msg
                self.refresh()
                self.setPhase(ok ? .succeeded(msg) : .failed(msg))
                self.scheduleBannerDismiss()
            }
        }
    }

    func selectINode(_ scene: INodeScene) {
        let scenes = iNodeScenes
        run(.connecting("正在连接 iNode：\(scene.name)…"), {
            VPNCore.switchINode(to: scene, scenes: scenes)
        }, resultMessage: { ok in
            ok ? "iNode 已连接：\(scene.name)" : "iNode 连接失败（可检查该场景账号/网关或查看日志）"
        })
    }

    func disconnectINode() {
        run(.disconnecting("正在断开 iNode…"), {
            VPNCore.disconnectINode()
        }, resultMessage: { ok in
            ok ? "iNode 已断开" : "iNode 断开失败"
        })
    }

    func selectUni(_ session: UniSession) {
        run(.connecting("正在连接 UniVPN：\(session.displayName)…"), {
            VPNCore.switchUni(to: session)
        }, resultMessage: { ok in
            let info = UniCoreManager.shared.currentUtunInfo
            return ok
                ? "UniVPN 已连接：\(session.displayName)（\(session.user)）\(info.1)"
                : "UniVPN 连接失败：\(VPNCore.lastUniError)"
        })
    }

    func disconnectUni() {
        run(.disconnecting("正在断开 UniVPN…"), {
            VPNCore.disconnectUni()
        }, resultMessage: { ok in
            ok ? "UniVPN 已断开，内核已退出" : "UniVPN 断开失败"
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

    func addConnection(kind: String, name: String, gateway: String, user: String, password: String, completion: @escaping (Bool, String) -> Void) {
        guard !busy else { completion(false, "当前有任务正在执行，请稍后再试"); return }
        busy = true
        message = "正在新增 \(kind == "inode" ? "iNode" : "UniVPN") 连接：\(name)…"
        workQueue.async {
            let res = kind == "inode"
                ? VPNCore.addINodeConnection(name: name, gateway: gateway, user: user, password: password)
                : VPNCore.addUniConnection(name: name, gateway: gateway, user: user, password: password)
            DispatchQueue.main.async {
                self.busy = false
                self.message = res.1
                self.refresh()
                completion(res.0, res.1)
            }
        }
    }

    func openAddConnectionWindow(kind: String) {
        AddConnectionWindowController.shared.show(kind: kind) { [weak self] k, n, g, u, p, done in
            self?.addConnection(kind: k, name: n, gateway: g, user: u, password: p, completion: done)
                ?? done(false, "控制器未就绪")
        }
    }

    private func handleAddRequest(_ uuid: String) {
        guard uuid.rangeOfCharacter(from: CharacterSet.alphanumerics.inverted) == nil else { return }
        let home = NSHomeDirectory() + "/.UniVPN"
        let reqPath = "\(home)/.vpnswitcher_add_\(uuid).json"
        let resPath = "\(home)/.vpnswitcher_add_\(uuid).result.json"
        defer { try? FileManager.default.removeItem(atPath: reqPath) }
        guard let data = FileManager.default.contents(atPath: reqPath),
              let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: String] else {
            let err: [String: Any] = ["ok": false, "msg": "读取新增请求失败"]
            if let d = try? JSONSerialization.data(withJSONObject: err) { try? d.write(to: URL(fileURLWithPath: resPath), options: .atomic) }
            return
        }
        addConnection(kind: obj["kind"] ?? "uni",
                      name: obj["name"] ?? "",
                      gateway: obj["gateway"] ?? "",
                      user: obj["user"] ?? "",
                      password: obj["password"] ?? "") { ok, msg in
            let out: [String: Any] = ["ok": ok, "msg": msg]
            if let d = try? JSONSerialization.data(withJSONObject: out) {
                try? d.write(to: URL(fileURLWithPath: resPath), options: .atomic)
                try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: resPath)
            }
        }
    }

    func handleURL(_ url: URL) {
        guard url.scheme == "vpnswitcher" else { return }
        let comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
        let items = comps?.queryItems ?? []
        if url.host == "add-uni" || url.host == "add-inode" {
            let uuid = items.first(where: { $0.name == "req" })?.value ?? ""
            handleAddRequest(uuid)
            return
        }
        if url.host == "inode-disconnect" || url.host == "inode_disconn" {
            disconnectINode()
            return
        }
        if url.host == "inode" {
            let cid = items.first(where: { $0.name == "coid" })?.value
            if let cid = cid, let s = uniFirstINode(coid: cid) {
                selectINode(s)
            }
            return
        }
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

    private func uniFirstINode(coid: String) -> INodeScene? {
        iNodeScenes.first(where: { $0.coid == coid }) ?? iNodeScenes.first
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

// 连接/断开过渡横幅：进行中显示旋转图标 + 进度条，完成时弹簧弹出结果图标并自动淡出
struct TransitionBannerView: View {
    let phase: VPNController.TransitionPhase
    @State private var spinning = false
    @State private var appeared = false

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                iconView
                    .frame(width: 18, height: 18)
                Text(phase.text)
                    .font(.callout)
                    .foregroundColor(textColor)
                    .lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if isActive {
                ProgressView()
                    .progressViewStyle(.linear)
                    .tint(barColor)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(
            RoundedRectangle(cornerRadius: 7)
                .fill(backgroundColor)
        )
        .padding(.horizontal, 8)
        .padding(.top, 4)
        .onAppear {
            spinning = true
            if !isActive {
                withTransaction(Transaction(animation: nil)) { spinning = false }
                withAnimation(.spring(response: 0.38, dampingFraction: 0.58)) { spinning = true }
            }
        }
        .onChange(of: phase) {
            withTransaction(Transaction(animation: nil)) { spinning = false }
            startSpin()
        }
    }

    private var isActive: Bool {
        switch phase {
        case .connecting, .disconnecting: return true
        default: return false
        }
    }

    private var isSuccess: Bool {
        if case .succeeded = phase { return true }
        return false
    }

    private var isFailure: Bool {
        if case .failed = phase { return true }
        return false
    }

    private var isDisconnecting: Bool {
        if case .disconnecting = phase { return true }
        return false
    }

    private var iconColor: Color {
        if isSuccess { return .green }
        if isFailure { return .orange }
        if isDisconnecting { return .orange }
        return .accentColor
    }

    private var textColor: Color {
        if isFailure { return .orange }
        return .primary
    }

    private var barColor: Color {
        isDisconnecting ? .orange : .accentColor
    }

    private var backgroundColor: Color {
        if isSuccess { return Color.green.opacity(0.10) }
        if isFailure { return Color.orange.opacity(0.12) }
        if isDisconnecting { return Color.orange.opacity(0.10) }
        return Color.accentColor.opacity(0.10)
    }

    @ViewBuilder
    private var iconView: some View {
        if isActive {
            Image(systemName: "arrow.triangle.2.circlepath.circle.fill")
                .font(.system(size: 15))
                .foregroundColor(iconColor)
                .rotationEffect(.degrees(spinning ? 360 : 0))
        } else if isSuccess {
            Image(systemName: "checkmark.circle.fill")
                .font(.system(size: 15))
                .foregroundColor(iconColor)
                .scaleEffect(spinning ? 1.0 : 0.2)
        } else {
            Image(systemName: "exclamationmark.circle.fill")
                .font(.system(size: 15))
                .foregroundColor(iconColor)
                .scaleEffect(spinning ? 1.0 : 0.2)
        }
    }

    private func startSpin() {
        spinning = false
        if isActive {
            withAnimation(.linear(duration: 1.4).repeatForever(autoreverses: false)) {
                spinning = true
            }
        } else {
            withAnimation(.spring(response: 0.38, dampingFraction: 0.58)) {
                spinning = true
            }
        }
    }
}

struct MenuContentView: View {
    @ObservedObject var controller: VPNController

    func mark(_ active: Bool) -> String { active ? "● " : "○ " }

    var body: some View {
        if controller.phase != .idle {
            TransitionBannerView(phase: controller.phase)
                .transition(.opacity.combined(with: .move(edge: .top)))
            Divider()
        } else if let msg = controller.message {
            Text(msg)
                .transition(.opacity)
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
        Button("新增 iNode 连接…") { controller.openAddConnectionWindow(kind: "inode") }
            .disabled(controller.busy)
        Button("新增 UniVPN 连接…") { controller.openAddConnectionWindow(kind: "uni") }
            .disabled(controller.busy)
        Divider()
        Button("导入 UniVPN 配置备份…") { controller.importConfig() }
            .disabled(controller.busy)
        Button("导出 UniVPN 配置备份…") { controller.exportConfig() }
        Button("刷新状态") { controller.refreshManually() }
        Button("退出 VPN切换器") { controller.quitApp() }
    }
}

// MARK: - 悬浮过渡动画 HUD（NSPanel 内真实 NSWindow 渲染，动画以 60fps 持续播放）

final class NonKeyHUDPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

final class HUDModel: ObservableObject {
    @Published var phase: VPNController.TransitionPhase = .idle
}

struct HUDCardView: View {
    @ObservedObject var model: HUDModel
    @State private var angle: Double = 0
    @State private var pulse = false

    var body: some View {
        HStack(spacing: 14) {
            ZStack {
                if isActive {
                    // 旋转进度圆弧
                    Circle()
                        .stroke(Color.secondary.opacity(0.18), lineWidth: 4)
                        .frame(width: 34, height: 34)
                    Circle()
                        .trim(from: 0.12, to: 0.85)
                        .stroke(accentColor, style: StrokeStyle(lineWidth: 4, lineCap: .round))
                        .frame(width: 34, height: 34)
                        .rotationEffect(.degrees(angle))
                    Image(systemName: isDisconnecting ? "lock.open" : "lock.shield")
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(accentColor)
                } else {
                    Circle()
                        .fill(accentColor.opacity(0.16))
                        .frame(width: 36, height: 36)
                        .scaleEffect(pulse ? 1.0 : 0.5)
                    Image(systemName: isSuccess ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                        .font(.system(size: 28))
                        .foregroundColor(accentColor)
                        .scaleEffect(pulse ? 1.0 : 0.3)
                }
            }
            .frame(width: 38, height: 38)

            VStack(alignment: .leading, spacing: 5) {
                Text(titleText)
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundColor(.primary)
                    .lineLimit(1)
                Text(subtitleText)
                    .font(.system(size: 11.5))
                    .foregroundColor(.secondary)
                    .lineLimit(1)
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 14)
        .frame(width: 336, alignment: .leading)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(.ultraThickMaterial)
                .overlay(
                    RoundedRectangle(cornerRadius: 16, style: .continuous)
                        .stroke(Color.white.opacity(0.18), lineWidth: 1)
                )
        )
        .shadow(color: Color.black.opacity(0.22), radius: 18, x: 0, y: 8)
        .padding(10)
        .onAppear { syncAnimations() }
        .onChange(of: model.phase) { _ in syncAnimations() }
    }

    private var isActive: Bool {
        switch model.phase {
        case .connecting, .disconnecting: return true
        default: return false
        }
    }

    private var isDisconnecting: Bool {
        if case .disconnecting = model.phase { return true }
        return false
    }

    private var isSuccess: Bool {
        if case .succeeded = model.phase { return true }
        return false
    }

    private var accentColor: Color {
        if isSuccess { return .green }
        if case .failed = model.phase { return .orange }
        if isDisconnecting { return .orange }
        return Color(red: 0.2, green: 0.62, blue: 1.0)
    }

    private var titleText: String {
        switch model.phase {
        case .connecting(let s): return s.replacingOccurrences(of: "…", with: "")
        case .disconnecting(let s): return s.replacingOccurrences(of: "…", with: "")
        default: return model.phase.text
        }
    }

    private var subtitleText: String {
        switch model.phase {
        case .connecting: return "正在建立安全隧道，请稍候…"
        case .disconnecting: return "正在注销会话并清理虚拟网卡…"
        case .succeeded: return "连接状态已更新"
        case .failed: return "未完成操作，可展开菜单查看详情"
        case .idle: return ""
        }
    }

    private func syncAnimations() {
        withAnimation(.easeInOut(duration: 0.25)) { }
        if isActive {
            angle = 0
            withAnimation(.linear(duration: 0.95).repeatForever(autoreverses: false)) {
                angle = 360
            }
        } else {
            withTransaction(Transaction(animation: nil)) { pulse = false }
            withAnimation(.spring(response: 0.42, dampingFraction: 0.55)) {
                pulse = true
            }
        }
    }
}

final class TransitionHUDController {
    static let shared = TransitionHUDController()
    private var panel: NonKeyHUDPanel?
    private let model = HUDModel()
    private var hideWorkItem: DispatchWorkItem?
    private var closeGen: Int = 0

    func update(phase: VPNController.TransitionPhase) {
        hideWorkItem?.cancel()
        hideWorkItem = nil
        switch phase {
        case .idle:
            fadeOutAndClose(duration: 0.25)
        case .connecting, .disconnecting:
            model.phase = phase
            showPanel(initialSlide: true)
        case .succeeded, .failed:
            model.phase = phase
            showPanel(initialSlide: false)
            let item = DispatchWorkItem { [weak self] in
                self?.fadeOutAndClose(duration: 0.4)
            }
            hideWorkItem = item
            DispatchQueue.main.asyncAfter(deadline: .now() + 2.0, execute: item)
        }
    }

    private func ensurePanel() -> NonKeyHUDPanel {
        if let p = panel { return p }
        let p = NonKeyHUDPanel(contentRect: NSRect(x: 0, y: 0, width: 356, height: 86),
                              styleMask: [.borderless, .nonactivatingPanel],
                              backing: .buffered, defer: false)
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = false
        p.level = .floating
        p.ignoresMouseEvents = true
        p.hidesOnDeactivate = false
        p.becomesKeyOnlyIfNeeded = true
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        p.contentView = NSHostingView(rootView: HUDCardView(model: model))
        panel = p
        return p
    }

    private func targetFrame() -> NSRect {
        let screen = NSScreen.main ?? NSScreen.screens.first!
        let sf = screen.frame
        let visibleMaxY = screen.visibleFrame.maxY
        let w: CGFloat = 356, h: CGFloat = 86
        return NSRect(x: sf.maxX - w - 24, y: visibleMaxY - h - 12, width: w, height: h)
    }

    private func showPanel(initialSlide: Bool) {
        closeGen &+= 1
        let p = ensurePanel()
        let endFrame = targetFrame()
        if !p.isVisible || initialSlide {
            let startFrame = endFrame.offsetBy(dx: 0, dy: 14)
            p.setFrame(startFrame, display: true)
            p.alphaValue = 0
            p.orderFrontRegardless()
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.28
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                p.animator().setFrame(endFrame, display: true)
                p.animator().alphaValue = 1
            }
        } else {
            p.setFrame(endFrame, display: true)
            p.alphaValue = 1
        }
    }

    private func fadeOutAndClose(duration: TimeInterval) {
        guard let p = panel, p.isVisible else { return }
        let genAtClose = closeGen
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = duration
            p.animator().alphaValue = 0
        }, completionHandler: { [weak self, weak p] in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if self.closeGen == genAtClose {
                    p?.orderOut(nil)
                    p?.alphaValue = 1
                }
            }
        })
    }
}

// MARK: - 新增连接小窗口

typealias AddSubmitHandler = (_ kind: String, _ name: String, _ gateway: String, _ user: String, _ password: String, _ done: @escaping (Bool, String) -> Void) -> Void

final class AddConnectionWindowController {
    static let shared = AddConnectionWindowController()
    private var window: NSWindow?

    func show(kind: String, onSubmit: @escaping AddSubmitHandler) {
        if let w = window, w.isVisible {
            w.close()
        }
        let form = AddConnectionFormView(initialKind: kind, onSubmit: onSubmit) { [weak self] in
            self?.window?.close()
            self?.window = nil
        }
        let hosting = NSHostingController(rootView: form)
        let w = NSWindow(contentViewController: hosting)
        w.title = "新增 VPN 连接"
        w.styleMask = [.titled, .closable, .miniaturizable]
        w.isReleasedWhenClosed = false
        w.level = .floating
        w.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        w.center()
        window = w
        NSApp.activate(ignoringOtherApps: true)
        w.makeKeyAndOrderFront(nil)
    }
}

struct AddConnectionFormView: View {
    @State var kind: String
    @State var name: String = ""
    @State var gateway: String = ""
    @State var user: String = ""
    @State var password: String = ""
    @State var saving: Bool = false
    @State var errorText: String = ""
    let onSubmit: AddSubmitHandler
    let onClose: () -> Void

    init(initialKind: String, onSubmit: @escaping AddSubmitHandler, onClose: @escaping () -> Void) {
        _kind = State(initialValue: initialKind)
        self.onSubmit = onSubmit
        self.onClose = onClose
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("新增 VPN 连接").font(.headline)
            Picker("类型", selection: $kind) {
                Text("UniVPN（项目）").tag("uni")
                Text("iNode（场景）").tag("inode")
            }
            .pickerStyle(.segmented)
            .labelsHidden()

            Form {
                TextField("名称：", text: $name, prompt: Text(kind == "uni" ? "例如：新项目A" : "例如：新项目场景"))
                TextField("网关地址：", text: $gateway, prompt: Text(kind == "uni" ? "IP 或域名，默认端口 10443" : "IP 或域名，默认端口 10444"))
                TextField("用户名：", text: $user, prompt: Text("登录账号"))
                SecureField("密码：", text: $password, prompt: Text("登录密码（加密保存）"))
            }
            .formStyle(.grouped)
            .frame(minHeight: 180, maxHeight: 210)

            Text(kind == "uni"
                 ? "说明：密码由 UniVPN 内核官方加密接口写入 ProfileInfo，无需安装/启动官方界面；网关也可填 https://host:port。"
                 : "说明：密码调用 iNode 官方动态库加密写入新场景 .icnf，保存后立即出现在菜单列表中。")
                .font(.caption)
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            if !errorText.isEmpty {
                Text(errorText).font(.callout).foregroundColor(.red).fixedSize(horizontal: false, vertical: true)
            }

            HStack {
                Spacer()
                Button("取消") { onClose() }.keyboardShortcut(.cancelAction)
                Button(saving ? "保存中…" : "保存连接") { submit() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(saving || name.trimmingCharacters(in: .whitespaces).isEmpty || gateway.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 470)
    }

    private func submit() {
        errorText = ""
        saving = true
        let k = kind, n = name, g = gateway, u = user, p = password
        onSubmit(k, n, g, u, p) { ok, msg in
            DispatchQueue.main.async {
                self.saving = false
                password = ""
                if ok { self.onClose() } else { self.errorText = msg }
            }
        }
    }
}

@main
struct VPNSwitcherApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var controller = VPNController()

    var body: some Scene {
        MenuBarExtra {
            MenuContentView(controller: controller)
                .animation(.spring(response: 0.35, dampingFraction: 0.85), value: controller.phase)
        } label: {
            Image(systemName: controller.menuIcon)
                .symbolEffect(.pulse, options: .repeating, isActive: controller.isTransitioning)
                .contentTransition(.symbolEffect(.replace))
        }
        .menuBarExtraStyle(.menu)
    }
}
