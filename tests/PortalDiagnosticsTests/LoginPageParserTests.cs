using SNNUAutoLogin.Services;
using Xunit;

namespace PortalDiagnosticsTests;

public sealed class LoginPageParserTests
{
    private static readonly Uri BaseUri = new("http://202.117.144.205:8603/snnuportal/login");

    [Fact]
    public void ParseLoginPage_ExtractsJspFormHiddenFieldsAndCheckcodeImage()
    {
        var page = PortalClient.ParseLoginPage("""
            <html><body>
            <form name="login" action="/snnuportal/login" method="post">
              <input type="hidden" name="wlanuserip" value="10.138.47.56">
              <input type="hidden" name="nasip" value="202.117.144.205">
              <input type="text" name="account" value="">
              <input type="password" name="password" value="">
              <input type="text" name="checkcode" maxlength="4">
              <img src="checkcode.jsp?r=0.123" onclick="this.src='checkcode.jsp?r='+Math.random()">
            </form></body></html>
            """, BaseUri);

        Assert.Equal("http://202.117.144.205:8603/snnuportal/login", page.FormAction);
        Assert.True(page.HasPasswordField);
        Assert.Equal("checkcode", page.CaptchaField);
        Assert.Equal("http://202.117.144.205:8603/snnuportal/checkcode.jsp?r=0.123", page.CaptchaImageUrl);
        Assert.Equal(2, page.Hidden.Count);
    }

    [Fact]
    public void ParseLoginPage_HandlesRelativeActionSingleQuotesAndRandcode()
    {
        var page = PortalClient.ParseLoginPage("""
            <form id='f' action='login.jsp?wlanuserip=10.1.2.3'>
              <input type=hidden name=nasname value='snnu-nas-01'>
              <input name=user type=text>
              <input name=pwd type=password>
              <input name=randcode>
              <img id='cap' src='/snnuportal/image/randcode?t=998'>
            </form>
            """, BaseUri);

        Assert.Equal("http://202.117.144.205:8603/snnuportal/login.jsp?wlanuserip=10.1.2.3", page.FormAction);
        Assert.True(page.HasPasswordField);
        Assert.Equal("randcode", page.CaptchaField);
        Assert.Equal("http://202.117.144.205:8603/snnuportal/image/randcode?t=998", page.CaptchaImageUrl);
    }

    [Fact]
    public void ParseLoginPage_DoesNotFalsePositiveCaptchaWhenAbsent()
    {
        var page = PortalClient.ParseLoginPage("""
            <form action="http://202.117.144.205:8603/snnuportal/login" method="post">
              <input type="hidden" name="wlanacname" value="AC-01">
              <input type="text" name="account">
              <input type="password" name="password">
            </form>
            """, BaseUri);

        Assert.Equal("http://202.117.144.205:8603/snnuportal/login", page.FormAction);
        Assert.True(page.HasPasswordField);
        Assert.Null(page.CaptchaField);
        Assert.Null(page.CaptchaImageUrl);
    }
}
