import Foundation
import AppKit
import SNNUAutoLoginKit

enum Page: String, CaseIterable, Hashable {
    case connection, rules, devices, settings

    var title: String {
        switch self {
        case .connection: return "连接"
        case .rules: return "规则"
        case .devices: return "设备"
        case .settings: return "设置"
        }
    }

    var symbol: String {
        switch self {
        case .connection: return "wifi"
        case .rules: return "list.bullet"
        case .devices: return "desktopcomputer"
        case .settings: return "gearshape"
        }
    }
}

@MainActor
final class AppModel: ObservableObject {
    @Published var status: AgentStatus?
    @Published var connected = false
    @Published var banner: String?
    @Published var toast: String?
    @Published var pending = 0
    @Published var selectedPage: Page? = .connection
    @Published var devicesDirty = true

    @Published var settings: AppSettings?
    @Published var settingsVersion = ""
    @Published var devices: [DeviceView] = []
    @Published var devicesMessage = ""
    @Published var captchaImage: NSImage?

    // 设置页表单
    @Published var account = ""
    @Published var operatorValue = "Mobile"
    @Published var passwordInput = ""
    @Published var savePassword = true
    @Published var autoStart = false
    @Published var autoReconnect = false
    @Published var unattendedRecoveryEnabled = false
    @Published var recoveryPauseUntilUnixSeconds: Int64 = 0
    @Published var checkInterval = 8
    @Published var guardEnabled = false
    @Published var guardThreshold = 2
    @Published var guardTarget = ""
    @Published var guardExternalTarget = ""
    @Published var guardFallbackExternalTargets = ""
    @Published var guardProbeUseProxyFallback = true
    @Published var guardTimeout = 3
    @Published var wifiFailoverEnabled = false
    @Published var wifiFailoverRounds = 3
    @Published var wifiFailoverCooldownMinutes = 10
    @Published var wifiFailoverSettleTimeoutSeconds = 45
    @Published var wifiFailoverKeepFallback = true

    // 规则编辑
    @Published var rules: [ConnectionRule] = []
    @Published var selectedRuleId: String?
    @Published var ruleMatchType = "Wired"
    @Published var ruleSsid = ""
    @Published var ruleAccount = ""
    @Published var ruleOperator = "Campus"
    @Published var ruleEnabled = true
    @Published var rulePassword = ""

    // 验证码
    @Published var captchaInput = ""

    private var pollTask: Task<Void, Never>?
    private var toastTask: Task<Void, Never>?
    private var captchaAsked = false
    private var bannerIsTransport = false

    // MARK: - 生命周期

    deinit {
        pollTask?.cancel()
        toastTask?.cancel()
    }

    func start() {
        guard pollTask == nil else { return }
        pollTask = Task { [weak self] in
            if let self {
                await self.bootstrap()
            }
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 3_000_000_000)
                if Task.isCancelled { break }
                guard let self else { break }
                await self.poll()
            }
        }
    }

    private func bootstrap() async {
        if await requestSettings(announce: false) == false {
            AgentLauncher.launchIfNeeded()
            try? await Task.sleep(nanoseconds: 600_000_000)
            _ = await requestSettings(announce: false)
        }
    }

    private func poll() async {
        guard pending == 0 else { return }
        guard let reply = await send(AgentRequest(command: "status")) else { return }
        applyStatus(reply.status)
        if settings == nil {
            _ = await requestSettings(announce: false)
        }
    }

    @discardableResult
    private func send(_ request: AgentRequest) async -> AgentReply? {
        do {
            let reply = try await AgentClient.shared.send(request)
            connected = true
            if bannerIsTransport {
                banner = nil
                bannerIsTransport = false
            }
            return reply
        } catch {
            connected = false
            banner = error.localizedDescription
            bannerIsTransport = true
            return nil
        }
    }

    var isBusy: Bool { pending > 0 }

    func dismissBanner() {
        banner = nil
        bannerIsTransport = false
    }

    // MARK: - 设置加载与渲染

    @discardableResult
    private func requestSettings(announce: Bool) async -> Bool {
        guard let reply = await send(AgentRequest(command: "settings")) else { return false }
        guard let saved = reply.settings else {
            banner = reply.message.isEmpty ? "后台没有返回设置。" : reply.message
            bannerIsTransport = false
            return false
        }
        settings = saved
        settingsVersion = reply.settingsVersion ?? ""
        fillSettings(saved)
        applyStatus(reply.status)
        if announce { showToast("设置已重新加载") }
        return true
    }

    private func fillSettings(_ saved: AppSettings) {
        account = saved.account
        operatorValue = saved.operatorValue
        autoStart = saved.autoStart
        autoReconnect = saved.autoReconnect
        unattendedRecoveryEnabled = saved.unattendedRecoveryEnabled
        recoveryPauseUntilUnixSeconds = saved.recoveryPauseUntilUnixSeconds
        checkInterval = saved.checkIntervalSeconds
        guardEnabled = saved.deviceGuardEnabled
        guardThreshold = saved.deviceGuardThreshold
        guardTarget = saved.deviceGuardProbeTarget
        guardExternalTarget = saved.deviceGuardExternalProbeTarget
        guardFallbackExternalTargets = saved.deviceGuardFallbackExternalProbeTargets
        guardProbeUseProxyFallback = saved.deviceGuardProbeUseProxyFallback
        guardTimeout = saved.deviceGuardProbeTimeoutSeconds
        wifiFailoverEnabled = saved.wifiFailoverEnabled
        wifiFailoverRounds = saved.wifiFailoverRounds
        wifiFailoverCooldownMinutes = saved.wifiFailoverCooldownMinutes
        wifiFailoverSettleTimeoutSeconds = saved.wifiFailoverSettleTimeoutSeconds
        wifiFailoverKeepFallback = saved.wifiFailoverKeepFallback
        rules = saved.connectionRules
        if let selected = selectedRuleId, let rule = rules.first(where: { $0.id == selected }) {
            fillRule(rule)
        } else {
            selectedRuleId = nil
            fillRule(nil)
        }
    }

    private func applyStatus(_ newStatus: AgentStatus?) {
        guard let newStatus else { return }
        let previous = status?.networkVersion
        status = newStatus
        if let previous, previous != newStatus.networkVersion {
            devices = []
            devicesMessage = ""
            devicesDirty = true
            captchaImage = nil
            captchaAsked = false
        }
        if newStatus.awaitingCaptcha {
            if captchaImage == nil && !captchaAsked {
                captchaAsked = true
                Task { await self.loadCaptcha(refresh: false) }
            }
        } else {
            captchaAsked = false
            captchaImage = nil
            captchaInput = ""
        }
    }

    private func showToast(_ message: String) {
        guard !message.isEmpty else { return }
        toast = message
        toastTask?.cancel()
        toastTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 4_000_000_000)
            if Task.isCancelled { return }
            guard let self else { return }
            if self.toast == message { self.toast = nil }
        }
    }

    // MARK: - 状态展示辅助

    var stateLabel: String {
        OptionLabels.label(OptionLabels.stateLabels, status?.state)
    }

    var stateColor: NSColor {
        switch status?.state {
        case "Online": return .systemGreen
        case "Offline", "Failed": return .systemRed
        case "Checking", "Connecting", "CaptchaRequired": return .systemOrange
        default: return .secondaryLabelColor
        }
    }

    var networkSummary: String {
        guard let network = status?.network else { return "—" }
        var parts = [OptionLabels.label(OptionLabels.kindLabels, network.kind)]
        if !network.ssid.isEmpty {
            parts.append(network.ssid)
        } else if network.kind == "Wireless" {
            parts.append("SSID 未取到")
        }
        if !network.interfaceDescription.isEmpty {
            parts.append(network.interfaceDescription)
        }
        return parts.joined(separator: " · ")
    }

    var effectiveRuleSummary: String {
        guard let status else { return "—" }
        let rule = status.effectiveRule.isEmpty ? "默认账号" : status.effectiveRule
        return "\(rule) · 端口 \(status.port)"
    }

    var guardSummary: String {
        guard let guardStatus = status?.guardStatus else { return "未启用" }
        return guardStatus.lastMessage.isEmpty ? OptionLabels.label(OptionLabels.guardLabels, guardStatus.state)
            : guardStatus.lastMessage
    }

    var menuBarSymbol: String {
        switch status?.state {
        case "Online": return "wifi"
        case "Checking", "Connecting": return "wifi.exclamationmark"
        case "CaptchaRequired": return "lock.fill"
        default: return "wifi.slash"
        }
    }

    var menuBarTitle: String {
        guard let status else { return "后台未连接" }
        let detail = status.detail.isEmpty ? "" : "：\(status.detail)"
        return "\(stateLabel)\(detail)"
    }

    // MARK: - 连接页操作

    private func runCommand(_ command: String, done: String) async {
        pending += 1
        defer { pending -= 1 }
        guard let reply = await send(AgentRequest(command: command)) else { return }
        applyStatus(reply.status)
        if reply.success {
            banner = nil
            bannerIsTransport = false
            showToast(reply.message.isEmpty ? done : reply.message)
        } else {
            banner = reply.message.isEmpty ? "操作失败" : reply.message
            bannerIsTransport = false
        }
    }

    func disconnect() async {
        await runCommand("disconnect", done: "已断开本机")
        devices = []
        devicesDirty = true
    }

    func probe() async {
        await runCommand("probe", done: "探测完成")
    }

    func unlock() async {
        await runCommand("unlock", done: "已重新读取钥匙串")
    }

    func guardReconnect() async {
        await runCommand("guard-reconnect", done: "已重新认证")
    }

    func login() async {
        if accountDirty() {
            let saved = await saveAccount()
            if !saved { return }
        }
        await performLogin()
    }

    private func performLogin() async {
        pending += 1
        defer { pending -= 1 }
        guard let reply = await send(AgentRequest(command: "login")) else { return }
        applyStatus(reply.status)
        if reply.success {
            banner = nil
            bannerIsTransport = false
            showToast(reply.message.isEmpty ? "已登录" : reply.message)
        } else if reply.status?.awaitingCaptcha == true {
            banner = nil
            bannerIsTransport = false
            showToast(reply.message.isEmpty ? "请输入验证码" : reply.message)
        } else {
            banner = reply.message.isEmpty ? "登录失败" : reply.message
            bannerIsTransport = false
        }
    }

    private func accountDirty() -> Bool {
        guard let saved = settings else { return false }
        return account.trimmingCharacters(in: .whitespacesAndNewlines) != saved.account
            || operatorValue != saved.operatorValue
            || !passwordInput.isEmpty
    }

    // MARK: - 验证码

    func loadCaptcha(refresh: Bool) async {
        if refresh { pending += 1 }
        defer { if refresh { pending -= 1 } }
        let command = refresh ? "captcha-refresh" : "captcha"
        guard let reply = await send(AgentRequest(command: command)) else {
            captchaAsked = false
            return
        }
        applyStatus(reply.status)
        if let base64 = reply.captcha, let data = Data(base64Encoded: base64), let image = NSImage(data: data) {
            captchaImage = image
        } else {
            captchaAsked = false
            if !reply.success {
                showToast(reply.message.isEmpty ? "没有可用的验证码" : reply.message)
            }
        }
        if refresh { captchaInput = "" }
    }

    func submitCaptcha() async {
        let code = captchaInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !code.isEmpty else {
            showToast("先输入验证码")
            return
        }
        pending += 1
        defer { pending -= 1 }
        guard let reply = await send(AgentRequest(command: "captcha-submit", code: code)) else { return }
        applyStatus(reply.status)
        showToast(reply.message.isEmpty ? (reply.success ? "验证码已提交" : "验证码不正确") : reply.message)
        captchaInput = ""
        if status?.awaitingCaptcha == true {
            await loadCaptcha(refresh: false)
        }
    }

    // MARK: - 保存设置

    @discardableResult
    private func submitSettings(mutate: (inout AppSettings) -> Void, done: String,
                                extra: ((AppSettings) -> AgentRequest?)? = nil,
                                after: (() -> Void)? = nil) async -> Bool {
        guard var copy = settings else {
            showToast("还没连上后台，先等状态刷新出来")
            return false
        }
        mutate(&copy)
        let version = settingsVersion

        pending += 1
        defer { pending -= 1 }
        guard let reply = await send(AgentRequest(
            command: "save-settings", settings: copy, settingsVersion: version)) else { return false }
        applyStatus(reply.status)

        if !reply.success {
            let message = reply.message.isEmpty ? "保存失败" : reply.message
            banner = message
            bannerIsTransport = false
            if message.contains("重新加载") {
                _ = await requestSettings(announce: false)
            }
            return false
        }

        if let updatedVersion = reply.settingsVersion, !updatedVersion.isEmpty {
            settingsVersion = updatedVersion
        }
        if let saved = reply.settings {
            settings = saved
        }

        var followMessage = ""
        if let extra, let next = extra(copy) {
            guard let follow = await send(next) else { return false }
            applyStatus(follow.status)
            if !follow.success {
                banner = follow.message.isEmpty ? "保存失败" : follow.message
                bannerIsTransport = false
                return false
            }
            followMessage = follow.message
        }

        banner = nil
        bannerIsTransport = false
        after?()
        showToast(followMessage.isEmpty ? done : followMessage)
        _ = await requestSettings(announce: false)
        return true
    }

    @discardableResult
    func saveAccount() async -> Bool {
        let trimmed = account.trimmingCharacters(in: .whitespacesAndNewlines)
        let op = operatorValue
        let secret = passwordInput
        let save = savePassword
        let success = await submitSettings(mutate: { settings in
            settings.account = trimmed
            settings.operatorValue = op
        }, done: "账号设置已保存", extra: { _ in
            if secret.isEmpty {
                return nil
            }
            return AgentRequest(command: "password", password: secret, save: save)
        }, after: {
            self.passwordInput = ""
        })
        return success
    }

    func saveAutomation() async {
        let start = autoStart
        let reconnect = autoReconnect
        let unattendedRecovery = unattendedRecoveryEnabled
        let pauseUntil = recoveryPauseUntilUnixSeconds
        let interval = min(120, max(4, checkInterval))
        _ = await submitSettings(mutate: { settings in
            settings.autoStart = start
            settings.autoReconnect = reconnect
            settings.unattendedRecoveryEnabled = unattendedRecovery
            settings.recoveryPauseUntilUnixSeconds = pauseUntil
            settings.checkIntervalSeconds = interval
        }, done: "自动化设置已保存")
    }

    func saveGuard() async {
        let enabled = guardEnabled
        let threshold = min(50, max(1, guardThreshold))
        let target = guardTarget.trimmingCharacters(in: .whitespacesAndNewlines)
        let external = guardExternalTarget.trimmingCharacters(in: .whitespacesAndNewlines)
        let fallbackTargets = guardFallbackExternalTargets.trimmingCharacters(in: .whitespacesAndNewlines)
        let proxyFallback = guardProbeUseProxyFallback
        let timeout = min(30, max(1, guardTimeout))
        let failoverEnabled = wifiFailoverEnabled
        let failoverRounds = min(10, max(2, wifiFailoverRounds))
        let failoverCooldown = min(60, max(1, wifiFailoverCooldownMinutes))
        let failoverSettle = min(120, max(15, wifiFailoverSettleTimeoutSeconds))
        let failoverKeep = wifiFailoverKeepFallback
        _ = await submitSettings(mutate: { settings in
            settings.deviceGuardEnabled = enabled
            settings.deviceGuardThreshold = threshold
            settings.deviceGuardProbeTarget = target
            settings.deviceGuardExternalProbeTarget = external
            settings.deviceGuardFallbackExternalProbeTargets = fallbackTargets
            settings.deviceGuardProbeUseProxyFallback = proxyFallback
            settings.deviceGuardProbeTimeoutSeconds = timeout
            settings.wifiFailoverEnabled = failoverEnabled
            settings.wifiFailoverRounds = failoverRounds
            settings.wifiFailoverCooldownMinutes = failoverCooldown
            settings.wifiFailoverSettleTimeoutSeconds = failoverSettle
            settings.wifiFailoverKeepFallback = failoverKeep
        }, done: "守卫设置已保存")
    }

    // MARK: - 连接规则

    func newRule() {
        selectedRuleId = nil
        fillRule(nil)
    }

    func selectRule(_ id: String) {
        selectedRuleId = id
        if let rule = rules.first(where: { $0.id == id }) {
            fillRule(rule)
        }
    }

    private func fillRule(_ rule: ConnectionRule?) {
        ruleMatchType = rule?.matchType ?? "Wired"
        ruleSsid = rule?.ssid ?? ""
        ruleAccount = rule?.account ?? ""
        ruleOperator = rule?.operatorValue ?? "Campus"
        ruleEnabled = rule?.enabled ?? true
        rulePassword = ""
    }

    func saveRule() async {
        let match = ruleMatchType
        let ssid = ruleSsid.trimmingCharacters(in: .whitespacesAndNewlines)
        let ruleAccountText = ruleAccount.trimmingCharacters(in: .whitespacesAndNewlines)
        let op = ruleOperator
        let enabled = ruleEnabled
        let secret = rulePassword
        let saveSecret = savePassword
        let editingId = selectedRuleId

        if match == "WirelessSsid" && ssid.isEmpty {
            showToast("指定 Wi-Fi 时名称不能为空")
            return
        }

        var targetId = editingId ?? ""
        let success = await submitSettings(mutate: { settings in
            var list = settings.connectionRules
            if let editingId, let index = list.firstIndex(where: { $0.id == editingId }) {
                var rule = list[index]
                rule.matchType = match
                rule.ssid = match == "WirelessSsid" ? ssid : ""
                rule.account = ruleAccountText
                rule.operatorValue = op
                rule.enabled = enabled
                rule.passwordRef = rule.id
                list[index] = rule
                targetId = rule.id
            } else {
                let rule = ConnectionRule(
                    id: UUID().uuidString.lowercased(),
                    matchType: match,
                    ssid: match == "WirelessSsid" ? ssid : "",
                    account: ruleAccountText,
                    operatorValue: op,
                    enabled: enabled,
                    passwordRef: "")
                var created = rule
                created.passwordRef = created.id
                list.append(created)
                targetId = created.id
            }
            settings.connectionRules = list
        }, done: "规则已保存", extra: { _ in
            if secret.isEmpty || targetId.isEmpty {
                return nil
            }
            return AgentRequest(command: "password", ruleId: targetId, password: secret, save: saveSecret)
        }, after: {
            self.rulePassword = ""
            if !targetId.isEmpty {
                self.selectedRuleId = targetId
            }
        })
        _ = success
    }

    func deleteRule() async {
        guard let editingId = selectedRuleId,
              rules.contains(where: { $0.id == editingId }) else {
            showToast("先在上面的列表里选一条规则")
            return
        }
        _ = await submitSettings(mutate: { settings in
            settings.connectionRules.removeAll { $0.id == editingId }
        }, done: "规则已删除", after: {
            self.selectedRuleId = nil
            self.fillRule(nil)
        })
    }

    // MARK: - 设备

    func refreshDevices() async {
        pending += 1
        defer { pending -= 1 }
        guard let reply = await send(AgentRequest(command: "devices")) else { return }
        applyStatus(reply.status)
        devices = reply.devices ?? []
        devicesDirty = false
        if reply.success {
            devicesMessage = ""
            banner = nil
            bannerIsTransport = false
        } else {
            devicesMessage = reply.message.isEmpty ? "设备列表可能不是最新的" : reply.message
            banner = devicesMessage
            bannerIsTransport = false
        }
    }

    func offlineDevice(_ token: String) async {
        pending += 1
        defer { pending -= 1 }
        guard let reply = await send(AgentRequest(command: "device-offline", device: token)) else { return }
        applyStatus(reply.status)
        if reply.success {
            banner = nil
            bannerIsTransport = false
            showToast("已把该设备下线")
        } else {
            banner = reply.message.isEmpty ? "下线失败，先刷新列表" : reply.message
            bannerIsTransport = false
        }
        devices = reply.devices ?? devices
    }
}
