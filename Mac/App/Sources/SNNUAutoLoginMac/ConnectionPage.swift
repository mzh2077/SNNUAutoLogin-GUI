import SwiftUI
import SNNUAutoLoginKit

struct ConnectionPage: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Form {
            Section("当前状态") {
                HStack(alignment: .firstTextBaseline, spacing: 10) {
                    Circle()
                        .fill(Color(nsColor: model.stateColor))
                        .frame(width: 10, height: 10)
                    VStack(alignment: .leading, spacing: 3) {
                        Text(model.stateLabel)
                            .font(.headline)
                        Text(model.status?.detail.isEmpty == false ? (model.status?.detail ?? "—") : "—")
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                    }
                }
                if let health = model.status?.healthDetail, !health.isEmpty {
                    LabeledContent("网络健康", value: health)
                }
                LabeledContent("接入方式", value: model.networkSummary)
                LabeledContent("生效规则", value: model.effectiveRuleSummary)
                LabeledContent("凭据", value: model.status?.credentialStatus.isEmpty == false ? (model.status?.credentialStatus ?? "—") : "—")
            }

            Section("操作") {
                ActionRow(
                    title: "立即登录",
                    subtitle: "用「设置」里的账号与出口重新认证一次",
                    buttonTitle: "登录",
                    disabled: !(model.status?.canAuthenticate ?? true) || model.isBusy
                ) {
                    Task { await model.login() }
                }
                ActionRow(
                    title: "断开本机",
                    subtitle: "断开后是否重连取决于「断线自动重连」",
                    buttonTitle: "断开",
                    disabled: model.isBusy
                ) {
                    Task { await model.disconnect() }
                }
                ActionRow(
                    title: "探测一次",
                    subtitle: "立刻测试校内与校外探测地址是否可达",
                    buttonTitle: "检测",
                    disabled: model.isBusy
                ) {
                    Task { await model.probe() }
                }
                ActionRow(
                    title: "重新读取钥匙串",
                    subtitle: "钥匙串解锁后用它把保存的密码读进来",
                    buttonTitle: "重试",
                    disabled: model.isBusy
                ) {
                    Task { await model.unlock() }
                }
            }

            if model.status?.awaitingCaptcha == true {
                Section("验证码") {
                    HStack(spacing: 12) {
                        if let image = model.captchaImage {
                            Image(nsImage: image)
                                .resizable()
                                .interpolation(.none)
                                .scaledToFit()
                                .frame(width: 132, height: 44)
                                .background(Color.primary.opacity(0.04), in: RoundedRectangle(cornerRadius: 6))
                        } else {
                            ProgressView()
                                .controlSize(.small)
                                .frame(width: 132, height: 44)
                        }
                        TextField("输入验证码", text: $model.captchaInput)
                            .frame(maxWidth: 180)
                            .onSubmit {
                                Task { await model.submitCaptcha() }
                            }
                        Button("提交") {
                            Task { await model.submitCaptcha() }
                        }
                        .disabled(model.isBusy)
                    }
                    ActionRow(
                        title: "看不清？",
                        subtitle: "换一张会把旧图作废，需要重新输入",
                        buttonTitle: "换一张",
                        disabled: model.isBusy
                    ) {
                        Task { await model.loadCaptcha(refresh: true) }
                    }
                }
            }
        }
        .formStyle(.grouped)
    }
}
