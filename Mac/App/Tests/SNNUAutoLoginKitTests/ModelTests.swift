import XCTest
@testable import SNNUAutoLoginKit

final class ModelTests: XCTestCase {
    func testRequestOmitsUnsetOptionalFields() throws {
        let data = try JSONEncoder().encode(AgentRequest(command: "status"))
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        XCTAssertEqual(object["command"] as? String, "status")
        XCTAssertNil(object["settingsVersion"])
        XCTAssertNil(object["settings"])
        XCTAssertNil(object["save"])
    }

    func testSaveSettingsRequestKeepsCamelCaseFields() throws {
        var settings = AppSettings()
        settings.account = "demo"
        settings.operatorValue = "Telecom"
        let rule = ConnectionRule(id: "11111111-1111-1111-1111-111111111111",
                                  matchType: "WirelessSsid", ssid: "SNNU", account: "demo",
                                  operatorValue: "Unicom", enabled: true, passwordRef: "")
        settings.connectionRules = [rule]
        let data = try JSONEncoder().encode(AgentRequest(
            command: "save-settings", settings: settings, settingsVersion: "abc"))
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        XCTAssertEqual(object["settingsVersion"] as? String, "abc")
        let encodedSettings = try XCTUnwrap(object["settings"] as? [String: Any])
        XCTAssertEqual(encodedSettings["operator"] as? String, "Telecom")
        XCTAssertEqual(encodedSettings["checkIntervalSeconds"] as? Int, 8)
        let rules = try XCTUnwrap(encodedSettings["connectionRules"] as? [[String: Any]])
        XCTAssertEqual(rules.first?["operator"] as? String, "Unicom")
        XCTAssertEqual(rules.first?["matchType"] as? String, "WirelessSsid")
    }

    func testDecodeStatusReplyFromBackend() throws {
        let json = """
        {
          "success": true,
          "message": "设置已保存",
          "settingsVersion": "9a4f1d2c-3f6a-4b8c-9d1e-0a1b2c3d4e5f",
          "settings": {
            "account": "demo",
            "operator": "Mobile",
            "autoStart": false,
            "autoReconnect": true,
            "checkIntervalSeconds": 12,
            "deviceGuardEnabled": true,
            "deviceGuardThreshold": 3,
            "deviceGuardProbeTarget": "www.snnu.edu.cn",
            "deviceGuardExternalProbeTarget": "www.baidu.com",
            "deviceGuardProbeTimeoutSeconds": 4,
            "connectionRules": [
              {"id": "r1", "matchType": "Wired", "ssid": "", "account": "demo",
               "operator": "Campus", "enabled": true, "passwordRef": "r1",
               "credentialKey": "r1"}
            ]
          },
          "status": {
            "state": "CaptchaRequired",
            "detail": "门户要求输入验证码",
            "effectiveRule": "SNNU",
            "network": {"kind": "Wireless", "ssid": "SNNU", "ssidReliable": true,
                        "interfaceDescription": "Wi-Fi (en0)", "at": "2026-11-16T19:00:00"},
            "networkVersion": 3,
            "port": 8603,
            "guard": {"state": "Idle", "deviceCount": 3, "threshold": 2,
                      "statisticPort": 8603, "lastMessage": "在线设备 3 台",
                      "lastProbeOk": true, "lastProbeAt": "2026-11-16T19:02:10"},
            "awaitingCaptcha": true,
            "canAuthenticate": true,
            "credentialStatus": "密码可用"
          }
        }
        """
        let reply = try JSONDecoder().decode(AgentReply.self, from: Data(json.utf8))
        XCTAssertTrue(reply.success)
        XCTAssertEqual(reply.message, "设置已保存")
        XCTAssertEqual(reply.settingsVersion, "9a4f1d2c-3f6a-4b8c-9d1e-0a1b2c3d4e5f")
        XCTAssertEqual(reply.settings?.checkIntervalSeconds, 12)
        XCTAssertEqual(reply.settings?.connectionRules.first?.operatorValue, "Campus")
        XCTAssertEqual(reply.status?.state, "CaptchaRequired")
        XCTAssertEqual(reply.status?.network.ssid, "SNNU")
        XCTAssertEqual(reply.status?.guardStatus.deviceCount, 3)
        XCTAssertEqual(reply.status?.guardStatus.lastProbeOk, true)
        XCTAssertEqual(reply.status?.awaitingCaptcha, true)
    }

    func testDecodeMinimalStatusUsesDefaults() throws {
        let reply = try JSONDecoder().decode(AgentReply.self, from: Data(#"{"success":false}"#.utf8))
        XCTAssertFalse(reply.success)
        XCTAssertEqual(reply.message, "")
        XCTAssertNil(reply.status)
        let status = try JSONDecoder().decode(AgentStatus.self, from: Data(#"{"state":"Online"}"#.utf8))
        XCTAssertEqual(status.state, "Online")
        XCTAssertEqual(status.network.kind, "Unknown")
        XCTAssertEqual(status.guardStatus.state, "Disabled")
    }
}
