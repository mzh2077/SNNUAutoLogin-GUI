import SwiftUI
import SNNUAutoLoginKit

struct RulesPage: View {
    @EnvironmentObject private var model: AppModel

    private var ssidDisabled: Bool {
        model.ruleMatchType != "WirelessSsid"
    }

    var body: some View {
        Form {
            Section {
                if model.rules.isEmpty {
                    Text("还没有规则，没有规则时所有接入方式都走默认账号")
                        .foregroundStyle(.secondary)
                } else {
                    ForEach(model.rules) { rule in
                        ruleRow(rule)
                        if rule.id != model.rules.last?.id {
                            Divider()
                        }
                    }
                }
            } header: {
                HStack {
                    Text("连接规则")
                    Spacer()
                    Button("新建") {
                        model.newRule()
                    }
                }
            } footer: {
                Text("命中规则就用规则里的账号与出口；都没命中时走「设置」里的默认账号。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            Section("编辑规则") {
                Picker("匹配方式", selection: $model.ruleMatchType) {
                    ForEach(OptionLabels.matchTypes, id: \.self) { value in
                        Text(OptionLabels.label(OptionLabels.matchLabels, value)).tag(value)
                    }
                }
                TextField("Wi-Fi 名称", text: $model.ruleSsid)
                    .disabled(ssidDisabled)
                TextField("账号", text: $model.ruleAccount)
                Picker("运营商出口", selection: $model.ruleOperator) {
                    ForEach(OptionLabels.operators, id: \.self) { value in
                        Text(OptionLabels.label(OptionLabels.operatorLabels, value)).tag(value)
                    }
                }
                SecureField("密码（留空表示不改）", text: $model.rulePassword)
                Toggle("启用这条规则", isOn: $model.ruleEnabled)
                HStack {
                    Button("删除", role: .destructive) {
                        Task { await model.deleteRule() }
                    }
                    .disabled(model.selectedRuleId == nil || model.isBusy)
                    Spacer()
                    Button("保存") {
                        Task { await model.saveRule() }
                    }
                    .disabled(model.isBusy)
                }
            }
        }
        .formStyle(.grouped)
    }

    private func ruleRow(_ rule: ConnectionRule) -> some View {
        Button {
            model.selectRule(rule.id)
        } label: {
            HStack(alignment: .center, spacing: 10) {
                VStack(alignment: .leading, spacing: 3) {
                    Text(OptionLabels.label(OptionLabels.matchLabels, rule.matchType))
                    Text(ruleSubtitle(rule))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                if model.selectedRuleId == rule.id {
                    Image(systemName: "checkmark")
                        .foregroundStyle(Color.accentColor)
                }
            }
            .contentShape(Rectangle())
            .padding(.vertical, 4)
        }
        .buttonStyle(.plain)
    }

    private func ruleSubtitle(_ rule: ConnectionRule) -> String {
        var parts: [String] = []
        if rule.matchType == "WirelessSsid", !rule.ssid.isEmpty {
            parts.append(rule.ssid)
        }
        parts.append(rule.account.isEmpty ? "默认账号" : rule.account)
        parts.append(OptionLabels.label(OptionLabels.operatorLabels, rule.operatorValue))
        if !rule.enabled {
            parts.append("已停用")
        }
        return parts.joined(separator: " · ")
    }
}
