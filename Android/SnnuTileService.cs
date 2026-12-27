using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Android.Graphics.Drawables;
using Android.Service.QuickSettings;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

[Service(Exported = true, Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
    Label = "@string/tile_label", Icon = "@drawable/ic_stat_snnu")]
#pragma warning disable CA1861 // Attribute 参数必须是编译期常量数组，无法引用 static readonly 字段
[IntentFilter(new[] { "android.service.quicksettings.action.QS_TILE" })]
#pragma warning restore CA1861
[MetaData("android.service.quicksettings.ACTIVE_TILE", Value = "true")]
[SupportedOSPlatform("android24.0")]
public sealed class SnnuTileService : TileService
{
    private SnnuRuntime? _runtime;

    public override void OnStartListening()
    {
        base.OnStartListening();
        _runtime ??= SnnuRuntime.Get(this);
        UpdateTile();
    }

    public override void OnClick()
    {
        base.OnClick();
        _runtime ??= SnnuRuntime.Get(this);
        try
        {
            var intent = new Intent(this, typeof(MonitorService));
            intent.SetAction(MonitorService.ActionReconnect);
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                StartForegroundService(intent);
            else
                StartService(intent);
        }
        catch (Exception)
        {
            _runtime.Start();
            _runtime.ResumeBackground();
            _runtime.Coordinator.RequestReauthenticate();
        }
        UpdateTile();
    }

    private void UpdateTile()
    {
        var tile = QsTile;
        if (tile is null) return;
        bool online = _runtime?.Coordinator.State == ConnState.Online;
        tile.Label = GetString(online ? Resource.String.tile_label_connected : Resource.String.tile_label_disconnected);
        tile.State = online ? TileState.Active : TileState.Inactive;
        tile.Icon = Icon.CreateWithResource(this, Resource.Drawable.ic_stat_snnu);
        tile.UpdateTile();
    }
}
