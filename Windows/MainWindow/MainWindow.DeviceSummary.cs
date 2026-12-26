using System;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin;

public sealed partial class MainWindow
{
    private int ReadGuardThreshold() =>
        DeviceSummaryViewModel.ClampThreshold(
            DeviceGuardThresholdBox.Text,
            DeviceGuardThresholdBox.Value,
            _rt.Store.Settings.DeviceGuardThreshold);

    private void UpdateGuardSummarySettings()
    {
        if (!_uiReady || !_uiBuilt) return;
        _rt.Store.Settings.DeviceGuardEnabled = DeviceGuardSwitch.IsOn;
        _rt.Store.Settings.DeviceGuardThreshold = ReadGuardThreshold();
        RefreshDeviceSummary();
        ScheduleSave();
    }

    private void RefreshDeviceSummary()
    {
        if (!_uiBuilt) return;
        var settings = _rt.Store.Settings;
        DeviceSummary.Text = _deviceSummaryVm.Update(
            _rt.Devices.State,
            _rt.Devices.Devices.Count,
            settings.DeviceGuardEnabled,
            settings.DeviceGuardThreshold);
    }

    private static string DescribeDevices(DeviceListState state, int count, bool enabled, int threshold) =>
        DeviceSummaryViewModel.Describe(state, count, enabled, threshold);
}
