import SwiftUI
import SNNUAutoLoginKit

struct SettingsPage: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Form {
            Section("默认账号") {
                TextField("学号", text: $model.account)
                Picker("运营商出口", selection: $model.operatorValue) {
                    ForEach(OptionLabels.operators, id: \.self) { value in
                        Text(OptionLabels.label(OptionLabels.operatorLabels, value)).tag(value)
                    }
                }
                SecureField("密码（留空表示不改）", text: $model.passwordInput)
                Toggle("保存到系统钥匙串", isOn: $model.savePassword)
                HStack {
                    Spacer()
                    Button("保存账号设置") {
                        Task { await model.saveAccount() }
                    }
                    .disabled(model.isBusy)
                }
            }

            Section("自动化") {
                Toggle("用户登录后自动启动", isOn: $model.autoStart)
                Toggle("断线自动重连", isOn: $model.autoReconnect)
                Toggle("无人值守外网恢复", isOn: $model.unattendedRecoveryEnabled)
                Toggle("暂停自动恢复（1小时）", isOn: Binding(
                    get: { model.recoveryPauseUntilUnixSeconds > Int64(Date().timeIntervalSince1970) },
                    set: { model.recoveryPauseUntilUnixSeconds = $0 ? Int64(Date().timeIntervalSince1970) + 3600 : 0 }
                ))
                Stepper("巡检间隔（秒）：\(model.checkInterval)", value: $model.checkInterval, in: 4...120)
                HStack {
                    Spacer()
                    Button("保存自动化设置") {
                        Task { await model.saveAutomation() }
                    }
                    .disabled(model.isBusy)
                }
            }

            Section("设备数守卫") {
                Toggle("启用设备数守卫", isOn: $model.guardEnabled)
                Stepper("在线设备数阈值：\(model.guardThreshold)", value: $model.guardThreshold, in: 1...50)
                TextField("校内探测地址", text: $model.guardTarget)
                TextField("校外探测地址", text: $model.guardExternalTarget)
                TextField("备用外网地址（逗号分隔，留空关闭）", text: $model.guardFallbackExternalTargets)
                Toggle("公网探测允许代理兜底", isOn: $model.guardProbeUseProxyFallback)
                Stepper("探测超时（秒）：\(model.guardTimeout)", value: $model.guardTimeout, in: 1...30)
                Toggle("断网自动换 Wi-Fi", isOn: $model.wifiFailoverEnabled)
                if model.wifiFailoverEnabled {
                    Stepper("连续不可达轮数：\(model.wifiFailoverRounds)", value: $model.wifiFailoverRounds, in: 2...10)
                    Stepper("全失败冷却（分钟）：\(model.wifiFailoverCooldownMinutes)", value: $model.wifiFailoverCooldownMinutes, in: 1...60)
                    Stepper("单次认证等待（秒）：\(model.wifiFailoverSettleTimeoutSeconds)", value: $model.wifiFailoverSettleTimeoutSeconds, in: 15...120)
                    Toggle("恢复后保持当前 Wi-Fi 不回切", isOn: $model.wifiFailoverKeepFallback)
                }
                HStack {
                    Spacer()
                    Button("保存守卫设置") {
                        Task { await model.saveGuard() }
                    }
                    .disabled(model.isBusy)
                }
            }
        }
        .formStyle(.grouped)
    }
}
