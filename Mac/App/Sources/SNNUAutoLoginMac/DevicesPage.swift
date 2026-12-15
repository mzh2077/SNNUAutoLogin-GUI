import SwiftUI
import SNNUAutoLoginKit

struct DevicesPage: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Form {
            Section {
                if model.devices.isEmpty {
                    Text(model.devicesMessage.isEmpty ? "点「刷新」获取在线设备" : model.devicesMessage)
                        .foregroundStyle(.secondary)
                } else {
                    ForEach(model.devices) { device in
                        deviceRow(device)
                        if device.id != model.devices.last?.id {
                            Divider()
                        }
                    }
                }
                if !model.devicesMessage.isEmpty && !model.devices.isEmpty {
                    Text(model.devicesMessage)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            } header: {
                HStack {
                    Text("在线设备")
                    Spacer()
                    Button("刷新") {
                        Task { await model.refreshDevices() }
                    }
                    .disabled(model.isBusy)
                }
            }

            Section("设备数守卫") {
                LabeledContent("状态", value: model.guardSummary)
                LabeledContent("在线设备数", value: guardCountText)
                ActionRow(
                    title: "立即按守卫处置",
                    subtitle: "设备数超阈值时主动踢掉多余在线设备",
                    buttonTitle: "重新认证",
                    disabled: model.isBusy
                ) {
                    Task { await model.guardReconnect() }
                }
                ActionRow(
                    title: "断开本机",
                    subtitle: "把当前这台机器从在线列表里摘掉",
                    buttonTitle: "断开本机",
                    role: .destructive,
                    disabled: model.isBusy
                ) {
                    Task { await model.disconnect() }
                }
            }
        }
        .formStyle(.grouped)
        .onAppear {
            if model.devicesDirty && !model.isBusy {
                Task { await model.refreshDevices() }
            }
        }
    }

    private var guardCountText: String {
        guard let guardStatus = model.status?.guardStatus else { return "—" }
        return "\(guardStatus.deviceCount) 台（阈值 \(guardStatus.threshold)）"
    }

    @ViewBuilder
    private func deviceRow(_ device: DeviceView) -> some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                Text(device.name.isEmpty ? "未知设备" : device.name)
                    .font(.body)
                Text(deviceSubtitle(device))
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            if device.isCurrent {
                Text("本机")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            } else if device.canForceOffline {
                Button("下线", role: .destructive) {
                    Task { await model.offlineDevice(device.id) }
                }
                .disabled(model.isBusy)
            }
        }
        .padding(.vertical, 2)
    }

    private func deviceSubtitle(_ device: DeviceView) -> String {
        var parts: [String] = []
        parts.append(device.ip.isEmpty ? "—" : device.ip)
        parts.append(device.mac.isEmpty ? "—" : device.mac)
        if !device.loginTime.isEmpty {
            parts.append("登录 \(device.loginTime)")
        }
        if !device.status.isEmpty {
            parts.append(device.status)
        }
        return parts.joined(separator: " · ")
    }
}
