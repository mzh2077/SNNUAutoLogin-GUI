using System;
using Android.App;
using Android.Runtime;
using SnnuAndroid.Services;

namespace SnnuAndroid;

[Application]
public sealed class SnnuApplication : Application
{
    public SnnuApplication(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();
        var rt = new AndroidAppRuntime(this);
        rt.Start();
    }
}
