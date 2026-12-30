import Foundation

// 与 Mac/Agent/Protocol.cs、Linux/Client/AgentClient.cs 的 JSON 协议对应。
// 后台使用 System.Text.Json 的 Web 默认值：属性名 camelCase，枚举为字符串。

public struct AgentRequest: Encodable, Sendable {
    public var command: String
    public var settings: AppSettings?
    public var settingsVersion: String?
    public var ruleId: String?
    public var password: String?
    public var save: Bool?
    public var code: String?
    public var device: String?

    public init(command: String, settings: AppSettings? = nil, settingsVersion: String? = nil,
                ruleId: String? = nil, password: String? = nil, save: Bool? = nil,
                code: String? = nil, device: String? = nil) {
        self.command = command
        self.settings = settings
        self.settingsVersion = settingsVersion
        self.ruleId = ruleId
        self.password = password
        self.save = save
        self.code = code
        self.device = device
    }

    enum CodingKeys: String, CodingKey {
        case command, settings, settingsVersion, ruleId, password, save, code, device
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(command, forKey: .command)
        try container.encodeIfPresent(settings, forKey: .settings)
        try container.encodeIfPresent(settingsVersion, forKey: .settingsVersion)
        try container.encodeIfPresent(ruleId, forKey: .ruleId)
        try container.encodeIfPresent(password, forKey: .password)
        try container.encodeIfPresent(save, forKey: .save)
        try container.encodeIfPresent(code, forKey: .code)
        try container.encodeIfPresent(device, forKey: .device)
    }
}

public struct ConnectionRule: Codable, Identifiable, Sendable, Equatable {
    public var id: String
    public var matchType: String
    public var ssid: String
    public var account: String
    public var operatorValue: String
    public var enabled: Bool
    public var passwordRef: String

    // C# 属性名是 Operator，这里用 operatorValue 存，自定义 CodingKeys 对齐 JSON 字段 operator。
    enum CodingKeys: String, CodingKey {
        case id, matchType, ssid, account, operatorValue = "operator", enabled, passwordRef
    }

    public init(id: String, matchType: String = "Wired", ssid: String = "", account: String = "",
                operatorValue: String = "Mobile", enabled: Bool = true, passwordRef: String = "") {
        self.id = id
        self.matchType = matchType
        self.ssid = ssid
        self.account = account
        self.operatorValue = operatorValue
        self.enabled = enabled
        self.passwordRef = passwordRef
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decodeIfPresent(String.self, forKey: .id) ?? ""
        matchType = try c.decodeIfPresent(String.self, forKey: .matchType) ?? "Wired"
        ssid = try c.decodeIfPresent(String.self, forKey: .ssid) ?? ""
        account = try c.decodeIfPresent(String.self, forKey: .account) ?? ""
        operatorValue = try c.decodeIfPresent(String.self, forKey: .operatorValue) ?? "Mobile"
        enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
        passwordRef = try c.decodeIfPresent(String.self, forKey: .passwordRef) ?? ""
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(matchType, forKey: .matchType)
        try c.encode(ssid, forKey: .ssid)
        try c.encode(account, forKey: .account)
        try c.encode(operatorValue, forKey: .operatorValue)
        try c.encode(enabled, forKey: .enabled)
        try c.encode(passwordRef, forKey: .passwordRef)
    }
}

public struct AppSettings: Codable, Sendable, Equatable {
    public var account: String = ""
    public var operatorValue: String = "Mobile"
    public var autoStart: Bool = true
    public var autoReconnect: Bool = true
    public var unattendedRecoveryEnabled: Bool = false
    public var recoveryPauseUntilUnixSeconds: Int64 = 0
    public var minimizeToTray: Bool = true
    public var keepAliveOnLock: Bool = true
    public var checkIntervalSeconds: Int = 8
    public var reauthenticateIntervalHours: Int = 0
    public var deviceGuardEnabled: Bool = false
    public var deviceGuardThreshold: Int = 2
    public var deviceGuardProbeTarget: String = "www.snnu.edu.cn"
    public var deviceGuardExternalProbeTarget: String = "www.baidu.com"
    public var deviceGuardFallbackExternalProbeTargets: String = "https://connect.rom.miui.com/generate_204, https://connectivitycheck.platform.hicloud.com/generate_204"
    public var deviceGuardProbeUseProxyFallback: Bool = true
    public var deviceGuardProbeTimeoutSeconds: Int = 3
    public var wifiFailoverEnabled: Bool = false
    public var wifiFailoverRounds: Int = 3
    public var wifiFailoverCooldownMinutes: Int = 10
    public var wifiFailoverSettleTimeoutSeconds: Int = 45
    public var wifiFailoverKeepFallback: Bool = true
    public var defaultPort: Int = 8603
    public var connectionRules: [ConnectionRule] = []

    enum CodingKeys: String, CodingKey {
        case account, operatorValue = "operator", autoStart, autoReconnect, unattendedRecoveryEnabled, recoveryPauseUntilUnixSeconds, minimizeToTray,
             keepAliveOnLock, checkIntervalSeconds, reauthenticateIntervalHours,
             deviceGuardEnabled, deviceGuardThreshold, deviceGuardProbeTarget,
             deviceGuardExternalProbeTarget, deviceGuardFallbackExternalProbeTargets,
             deviceGuardProbeUseProxyFallback, deviceGuardProbeTimeoutSeconds,
             wifiFailoverEnabled, wifiFailoverRounds, wifiFailoverCooldownMinutes,
             wifiFailoverSettleTimeoutSeconds, wifiFailoverKeepFallback, defaultPort,
             connectionRules
    }

    public init() {}

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        account = try c.decodeIfPresent(String.self, forKey: .account) ?? ""
        operatorValue = try c.decodeIfPresent(String.self, forKey: .operatorValue) ?? "Mobile"
        autoStart = try c.decodeIfPresent(Bool.self, forKey: .autoStart) ?? true
        autoReconnect = try c.decodeIfPresent(Bool.self, forKey: .autoReconnect) ?? true
        unattendedRecoveryEnabled = try c.decodeIfPresent(Bool.self, forKey: .unattendedRecoveryEnabled) ?? false
        recoveryPauseUntilUnixSeconds = try c.decodeIfPresent(Int64.self, forKey: .recoveryPauseUntilUnixSeconds) ?? 0
        minimizeToTray = try c.decodeIfPresent(Bool.self, forKey: .minimizeToTray) ?? true
        keepAliveOnLock = try c.decodeIfPresent(Bool.self, forKey: .keepAliveOnLock) ?? true
        checkIntervalSeconds = try c.decodeIfPresent(Int.self, forKey: .checkIntervalSeconds) ?? 8
        reauthenticateIntervalHours = try c.decodeIfPresent(Int.self, forKey: .reauthenticateIntervalHours) ?? 0
        deviceGuardEnabled = try c.decodeIfPresent(Bool.self, forKey: .deviceGuardEnabled) ?? false
        deviceGuardThreshold = try c.decodeIfPresent(Int.self, forKey: .deviceGuardThreshold) ?? 2
        deviceGuardProbeTarget = try c.decodeIfPresent(String.self, forKey: .deviceGuardProbeTarget)
            ?? "www.snnu.edu.cn"
        deviceGuardExternalProbeTarget = try c.decodeIfPresent(String.self, forKey: .deviceGuardExternalProbeTarget)
            ?? "www.baidu.com"
        deviceGuardFallbackExternalProbeTargets = try c.decodeIfPresent(String.self, forKey: .deviceGuardFallbackExternalProbeTargets)
            ?? "https://connect.rom.miui.com/generate_204, https://connectivitycheck.platform.hicloud.com/generate_204"
        deviceGuardProbeUseProxyFallback = try c.decodeIfPresent(Bool.self, forKey: .deviceGuardProbeUseProxyFallback) ?? true
        deviceGuardProbeTimeoutSeconds = try c.decodeIfPresent(Int.self, forKey: .deviceGuardProbeTimeoutSeconds) ?? 3
        wifiFailoverEnabled = try c.decodeIfPresent(Bool.self, forKey: .wifiFailoverEnabled) ?? false
        wifiFailoverRounds = try c.decodeIfPresent(Int.self, forKey: .wifiFailoverRounds) ?? 3
        wifiFailoverCooldownMinutes = try c.decodeIfPresent(Int.self, forKey: .wifiFailoverCooldownMinutes) ?? 10
        wifiFailoverSettleTimeoutSeconds = try c.decodeIfPresent(Int.self, forKey: .wifiFailoverSettleTimeoutSeconds) ?? 45
        wifiFailoverKeepFallback = try c.decodeIfPresent(Bool.self, forKey: .wifiFailoverKeepFallback) ?? true
        defaultPort = try c.decodeIfPresent(Int.self, forKey: .defaultPort) ?? 8603
        connectionRules = try c.decodeIfPresent([ConnectionRule].self, forKey: .connectionRules) ?? []
    }
}

public struct NetworkInfo: Codable, Sendable {
    public var interfaceDescription: String
    public var ssid: String
    public var kind: String
    public var ssidReliable: Bool
    public var ssidAccessDenied: Bool
    public var at: String?

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        interfaceDescription = try c.decodeIfPresent(String.self, forKey: .interfaceDescription) ?? ""
        ssid = try c.decodeIfPresent(String.self, forKey: .ssid) ?? ""
        kind = try c.decodeIfPresent(String.self, forKey: .kind) ?? "Unknown"
        ssidReliable = try c.decodeIfPresent(Bool.self, forKey: .ssidReliable) ?? false
        ssidAccessDenied = try c.decodeIfPresent(Bool.self, forKey: .ssidAccessDenied) ?? false
        at = try c.decodeIfPresent(String.self, forKey: .at)
    }
}

public struct GuardStatus: Codable, Sendable {
    public var state: String
    public var deviceCount: Int
    public var threshold: Int
    public var statisticPort: Int
    public var lastProbeAt: String?
    public var lastProbeOk: Bool?
    public var lastMessage: String
    public var nextAllowedAt: String?
    public var busy: Bool

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        state = try c.decodeIfPresent(String.self, forKey: .state) ?? "Disabled"
        deviceCount = try c.decodeIfPresent(Int.self, forKey: .deviceCount) ?? 0
        threshold = try c.decodeIfPresent(Int.self, forKey: .threshold) ?? 2
        statisticPort = try c.decodeIfPresent(Int.self, forKey: .statisticPort) ?? 8603
        lastProbeAt = try c.decodeIfPresent(String.self, forKey: .lastProbeAt)
        lastProbeOk = try c.decodeIfPresent(Bool.self, forKey: .lastProbeOk)
        lastMessage = try c.decodeIfPresent(String.self, forKey: .lastMessage) ?? ""
        nextAllowedAt = try c.decodeIfPresent(String.self, forKey: .nextAllowedAt)
        busy = try c.decodeIfPresent(Bool.self, forKey: .busy) ?? false
    }
}

public struct AgentStatus: Codable, Sendable {
    public var state: String
    public var detail: String
    public var effectiveRule: String
    public var network: NetworkInfo
    public var networkVersion: Int
    public var port: Int
    public var guardStatus: GuardStatus
    public var awaitingCaptcha: Bool
    public var canAuthenticate: Bool
    public var credentialStatus: String
    public var healthDetail: String?

    enum CodingKeys: String, CodingKey {
        case state, detail, effectiveRule, network, networkVersion, port
        case guardStatus = "guard"
        case awaitingCaptcha, canAuthenticate, credentialStatus, healthDetail
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        state = try c.decodeIfPresent(String.self, forKey: .state) ?? "Idle"
        detail = try c.decodeIfPresent(String.self, forKey: .detail) ?? ""
        effectiveRule = try c.decodeIfPresent(String.self, forKey: .effectiveRule) ?? "默认账号"
        network = try c.decodeIfPresent(NetworkInfo.self, forKey: .network) ?? NetworkInfo.empty
        networkVersion = try c.decodeIfPresent(Int.self, forKey: .networkVersion) ?? 0
        port = try c.decodeIfPresent(Int.self, forKey: .port) ?? 8603
        guardStatus = try c.decodeIfPresent(GuardStatus.self, forKey: .guardStatus) ?? GuardStatus.empty
        awaitingCaptcha = try c.decodeIfPresent(Bool.self, forKey: .awaitingCaptcha) ?? false
        canAuthenticate = try c.decodeIfPresent(Bool.self, forKey: .canAuthenticate) ?? true
        credentialStatus = try c.decodeIfPresent(String.self, forKey: .credentialStatus) ?? ""
        healthDetail = try c.decodeIfPresent(String.self, forKey: .healthDetail)
    }
}

public struct DeviceView: Codable, Identifiable, Sendable {
    public var id: String
    public var name: String
    public var ip: String
    public var mac: String
    public var loginTime: String
    public var isCurrent: Bool
    public var canForceOffline: Bool
    public var status: String

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decodeIfPresent(String.self, forKey: .id) ?? ""
        name = try c.decodeIfPresent(String.self, forKey: .name) ?? ""
        ip = try c.decodeIfPresent(String.self, forKey: .ip) ?? ""
        mac = try c.decodeIfPresent(String.self, forKey: .mac) ?? ""
        loginTime = try c.decodeIfPresent(String.self, forKey: .loginTime) ?? ""
        isCurrent = try c.decodeIfPresent(Bool.self, forKey: .isCurrent) ?? false
        canForceOffline = try c.decodeIfPresent(Bool.self, forKey: .canForceOffline) ?? false
        status = try c.decodeIfPresent(String.self, forKey: .status) ?? ""
    }
}

public struct ProbeResult: Codable, Sendable {
    public var success: Bool
    public var latencyMs: Int
    public var detail: String
    public var transport: String?

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        success = try c.decodeIfPresent(Bool.self, forKey: .success) ?? false
        latencyMs = try c.decodeIfPresent(Int.self, forKey: .latencyMs) ?? 0
        detail = try c.decodeIfPresent(String.self, forKey: .detail) ?? ""
        transport = try c.decodeIfPresent(String.self, forKey: .transport)
    }
}

public struct AgentReply: Codable, Sendable {
    public var success: Bool
    public var message: String
    public var status: AgentStatus?
    public var settings: AppSettings?
    public var settingsVersion: String?
    public var devices: [DeviceView]?
    public var captcha: String?
    public var probe: ProbeResult?

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        success = try c.decodeIfPresent(Bool.self, forKey: .success) ?? false
        message = try c.decodeIfPresent(String.self, forKey: .message) ?? ""
        status = try c.decodeIfPresent(AgentStatus.self, forKey: .status)
        settings = try c.decodeIfPresent(AppSettings.self, forKey: .settings)
        settingsVersion = try c.decodeIfPresent(String.self, forKey: .settingsVersion)
        devices = try c.decodeIfPresent([DeviceView].self, forKey: .devices)
        captcha = try c.decodeIfPresent(String.self, forKey: .captcha)
        probe = try c.decodeIfPresent(ProbeResult.self, forKey: .probe)
    }
}

public extension NetworkInfo {
    static let empty = try! JSONDecoder().decode(NetworkInfo.self, from: Data("{}".utf8))
}

public extension GuardStatus {
    static let empty = try! JSONDecoder().decode(GuardStatus.self, from: Data("{}".utf8))
}

// 界面用的选项与中文标签，和 Linux 桌面端保持一致。
public enum OptionLabels {
    public static let operators = ["Campus", "Mobile", "Unicom", "Telecom"]
    public static let operatorLabels = ["Campus": "校园网", "Mobile": "移动", "Unicom": "联通", "Telecom": "电信"]
    public static let matchTypes = ["Wired", "WirelessAny", "WirelessSsid"]
    public static let matchLabels = ["Wired": "有线", "WirelessAny": "无线（任意）", "WirelessSsid": "无线（指定名称）"]
    public static let stateLabels: [String: String] = [
        "Idle": "待命", "Checking": "正在检查", "Online": "已连接", "Offline": "未连接",
        "Connecting": "正在登录", "Failed": "登录失败", "CaptchaRequired": "等待验证码"
    ]
    public static let kindLabels = ["Wired": "有线", "Wireless": "无线", "Unknown": "接入方式未知"]
    public static let guardLabels: [String: String] = [
        "Disabled": "未启用", "Idle": "待命", "Probing": "正在探测",
        "Disposing": "正在断开", "Reauthenticating": "正在重新认证",
        "Cooldown": "冷却中", "Stopped": "已停止自动处置"
    ]

    public static func label(_ map: [String: String], _ key: String?) -> String {
        guard let key, !key.isEmpty else { return "—" }
        return map[key] ?? key
    }
}
