using System;
using System.Collections.Generic;
using SNNUAutoLogin;
using SNNUAutoLogin.Services;
using Xunit;

namespace ViewModelTests;

public sealed class ViewModelUnitTests
{
    [Fact]
    public void LogsViewModel_DeduplicatesWithinTenMinutes_AndCapsAtMaxEvents()
    {
        var vm = new LogsViewModel();
        Assert.True(vm.IsEmpty);
        Assert.Equal("暂无", vm.BadgeText);

        var t0 = new DateTime(2026, 12, 26, 10, 0, 0);
        Assert.False(vm.RecordEvent("10:00:00", "内部巡检日志", t0));
        Assert.True(vm.IsEmpty);

        Assert.True(vm.RecordEvent("10:00:01", "登录成功：已在线", t0));
        Assert.True(vm.RecordEvent("10:05:00", "登录成功：再次确认", t0.AddMinutes(5)));
        Assert.Single(vm.Events);
        Assert.Equal(2, vm.Events[0].Count);
        Assert.Equal("重复 2 次", vm.Events[0].CountText);
        Assert.Equal("10:05:00", vm.Events[0].Time);
        Assert.Equal("1 条", vm.BadgeText);
        Assert.Contains("（×2）", vm.FormatEventLog());

        for (int i = 0; i < LogsViewModel.MaxEvents + 5; i++)
            vm.RecordEvent($"11:{i:00}:00", $"登录失败：原因 {i}", t0.AddHours(1).AddMinutes(i));

        Assert.Equal(LogsViewModel.MaxEvents, vm.Events.Count);
        vm.Clear();
        Assert.True(vm.IsEmpty);
        Assert.Equal("暂无", vm.BadgeText);
    }

    [Fact]
    public void DeviceSummaryViewModel_FormatsStatesAndClampsThreshold()
    {
        var vm = new DeviceSummaryViewModel();
        Assert.Equal("在线设备：尚未读取", vm.Update(DeviceListState.Idle, 0, false, 2));
        Assert.Equal("在线设备：正在读取…", vm.Update(DeviceListState.Loading, 0, false, 2));
        Assert.Equal("在线设备暂时读不到", vm.Update(DeviceListState.Failed, 0, false, 2));
        Assert.Equal("在线设备：当前没有设备", vm.Update(DeviceListState.Ready, 0, false, 2));
        Assert.Equal("当前 3 台设备在线", vm.Update(DeviceListState.Ready, 3, false, 2));
        Assert.Equal("当前 3 台设备在线 · 守卫阈值 2 台", vm.Update(DeviceListState.Ready, 3, true, 2));

        Assert.Equal(1, DeviceSummaryViewModel.ClampThreshold("0", 5, 2));
        Assert.Equal(50, DeviceSummaryViewModel.ClampThreshold("99", 5, 2));
        Assert.Equal(7, DeviceSummaryViewModel.ClampThreshold("", 7.2, 2));
        Assert.Equal(2, DeviceSummaryViewModel.ClampThreshold("abc", double.NaN, 2));
    }

    [Fact]
    public void CaptchaViewModel_TracksVisibilityAndCanSubmit()
    {
        var vm = new CaptchaViewModel();
        Assert.False(vm.IsVisible);
        Assert.False(vm.CanSubmit);

        vm.ShowChallenge("  请输入图中字符  ");
        Assert.True(vm.IsVisible);
        Assert.Equal("请输入图中字符", vm.Hint);
        Assert.False(vm.CanSubmit);

        vm.Input = "ab12";
        Assert.True(vm.CanSubmit);

        vm.IsSubmitting = true;
        Assert.False(vm.CanSubmit);

        vm.Reset();
        Assert.False(vm.IsVisible);
        Assert.Equal("", vm.Input);
        Assert.False(vm.CanSubmit);
    }

    private static readonly string[] ExpectedMovedRuleIds = ["r2", "r1", "r3"];

    [Fact]
    public void RulesViewModel_MovesRulesSafelyWithinBounds()
    {
        var rules = new List<ConnectionRule>
        {
            new() { Id = "r1", Account = "a1" },
            new() { Id = "r2", Account = "a2" },
            new() { Id = "r3", Account = "a3" }
        };

        Assert.False(RulesViewModel.MoveRule(rules, 0, -1));
        Assert.False(RulesViewModel.MoveRule(rules, 2, 1));
        Assert.True(RulesViewModel.MoveRule(rules, 1, -1));
        Assert.Equal(ExpectedMovedRuleIds, new[] { rules[0].Id, rules[1].Id, rules[2].Id });
        Assert.Contains("回落", RulesViewModel.DescribeFallbackHint(true));
        Assert.Contains("尚未添加", RulesViewModel.DescribeFallbackHint(false));
    }
}
