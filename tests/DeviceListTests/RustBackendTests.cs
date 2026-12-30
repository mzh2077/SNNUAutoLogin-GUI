using System;
using SNNUAutoLogin.Services;
using Xunit;

namespace DeviceListTests;

// 确认 Rust 后端（snnu_core.dll）已经真正加载并能覆盖各个导出函数。
// 这些用例只在 Windows 测试项目里跑（Core 在 Windows 构建时才会 cargo 编译原生库）。
public sealed class RustBackendTests
{
    [Fact]
    public void Native_Rust_Backend_Is_Loaded()
    {
        Assert.True(BackendInfo.RustAvailable, $"snnu_core 未加载，active={BackendInfo.Active}");
        Assert.Equal("rust", BackendInfo.Active);
        Assert.False(string.IsNullOrWhiteSpace(BackendInfo.RustVersion));
    }

    [Fact]
    public void Device_List_Functions_Go_Through_Rust()
    {
        const string html = """
            <table><tbody id="ec_table_body">
            <tr>
              <td>10.0.0.2</td><td>aa:bb:cc:dd:ee:ff</td><td>2026-12-01 10:00:00</td>
              <td>手机</td><td>宿舍</td><td><input onclick="dm('YT-SID')"/></td>
            </tr>
            </tbody></table>
            """;

        Assert.True(RustBackend.TryParseDeviceList(html, "10.0.0.2", out var devices));
        var device = Assert.Single(devices);
        Assert.Equal("10.0.0.2", device.Ip);
        Assert.Equal("YT-SID", device.SessionId);
        Assert.True(device.IsCurrent);

        Assert.True(RustBackend.TryBuildForceOfflineUrl("http://host/zili/a.php?x=1", "YT-SID", out var forceUrl));
        Assert.Equal("http://host/zili/a.php?type=dm&sessionid=YT-SID&x=1", forceUrl);

        Assert.True(RustBackend.TryBuildDisconnectUrl("http://host:8603/snnuportal/", out var logoffUrl));
        Assert.Equal("http://host:8603/snnuportal/logoff", logoffUrl);
    }

    [Fact]
    public void Portal_Parsing_Functions_Go_Through_Rust()
    {
        const string loginHtml = """
            <form action="/snnuportal/login" method="post">
              <input type="hidden" name="nasip" value="202.117.144.205">
              <input type="text" name="account">
              <input type="password" name="password">
              <input type="text" name="checkcode">
              <img src="checkcode.jsp?r=1">
            </form>
            """;

        Assert.True(RustBackend.TryParseLoginPage(
            loginHtml, new Uri("http://202.117.144.205:8603/snnuportal/login"), out var page));
        Assert.Equal("http://202.117.144.205:8603/snnuportal/login", page.FormAction);
        Assert.True(page.HasPasswordField);
        Assert.Equal("checkcode", page.CaptchaField);
        Assert.Equal("http://202.117.144.205:8603/snnuportal/checkcode.jsp?r=1", page.CaptchaImageUrl);
        Assert.Equal("202.117.144.205", page.Hidden["nasip"]);

        const string statusHtml = """
            <iframe src="http://202.117.144.205:80/zili/auth_my_state.php?vloginid=1"></iframe>
            <div>当前登录账号：42662134@mobile</div>
            <div>当前IP：10.138.21.131</div>
            <div>登录时间：2026-12-30 18:25:46</div>
            """;

        Assert.True(RustBackend.TryExtractDeviceFrameUrl(statusHtml, out var frame));
        Assert.Equal("http://202.117.144.205:80/zili/auth_my_state.php?vloginid=1", frame);

        Assert.True(RustBackend.TryExtractOnlineFields(statusHtml, out var fields));
        Assert.Equal("42662134@mobile", fields.Account);
        Assert.Equal("10.138.21.131", fields.Ip);
        Assert.Equal("2026-12-30 18:25:46", fields.Time);

        Assert.True(RustBackend.TryExtractError("<script>alert('密码错误，请重新输入')</script>", out var error));
        Assert.Equal("密码错误，请重新输入", error);
    }

    [Fact]
    public void Rule_Validation_Goes_Through_Rust()
    {
        var wired = new ConnectionRule
        {
            Id = "w1", MatchType = ConnectionMatchType.Wired, Account = "a", Operator = Operator.Mobile
        };
        Assert.True(RustBackend.TryValidateRule(wired, Array.Empty<ConnectionRule>(), out var error));
        Assert.Equal("", error);
        Assert.Null(ConnectionRuleSet.Validate(wired, Array.Empty<ConnectionRule>()));

        var wired2 = new ConnectionRule
        {
            Id = "w2", MatchType = ConnectionMatchType.Wired, Account = "b", Operator = Operator.Mobile
        };
        Assert.True(RustBackend.TryValidateRule(wired2, new[] { wired }, out error));
        Assert.Equal("有线只能配置一条规则", error);
        Assert.Equal("有线只能配置一条规则", ConnectionRuleSet.Validate(wired2, new[] { wired }));

        var ssid = new ConnectionRule
        {
            Id = "s1", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "SNNU", Account = "a", Operator = Operator.Mobile
        };
        var ssidDup = new ConnectionRule
        {
            Id = "s2", MatchType = ConnectionMatchType.WirelessSsid, Ssid = "snnu", Account = "b", Operator = Operator.Mobile
        };
        Assert.True(RustBackend.TryValidateRule(ssidDup, new[] { ssid }, out error));
        Assert.Equal("SSID「snnu」已经有一条规则了", error);
    }
}
