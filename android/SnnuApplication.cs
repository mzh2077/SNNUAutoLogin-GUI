using System;
using System.IO;
using Android.App;
using Android.Runtime;
using SnnuAndroid.Services;

namespace SnnuAndroid;

[Application]
public sealed class SnnuApplication : Application
{
    public static Exception? StartupException { get; private set; }

    public SnnuApplication(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();

        AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
        {
            RecordFatal("AndroidUnhandled", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                RecordFatal("DomainUnhandled", ex);
        };

        try
        {
            var rt = new AndroidAppRuntime(this);
            rt.Start();
        }
        catch (Exception ex)
        {
            StartupException = ex;
            RecordFatal("ApplicationOnCreate", ex);
        }
    }

    internal static void RecordFatal(string source, Exception ex)
    {
        try
        {
            if (AndroidAppRuntime.Current is { } rt)
            {
                rt.AddDiagnostic($"FATAL[{source}] {ex}");
                return;
            }

            string dir = Application.Context.FilesDir?.AbsolutePath ?? Path.GetTempPath();
            File.AppendAllText(
                Path.Combine(dir, "snnu_trace.txt"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] FATAL[{source}] {ex}\n");
        }
        catch
        {
        }
    }
}
