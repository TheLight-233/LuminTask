using Android.App;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace LuminThread.Benchmarks;

[Activity(Name = "org.luminthread.runtimebench.MatrixActivity", MainLauncher = true, Exported = true,
    ConfigurationChanges = global::Android.Content.PM.ConfigChanges.Orientation |
        global::Android.Content.PM.ConfigChanges.ScreenSize)]
public sealed class MatrixActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        var label = new TextView(this) { Text = "Launch the benchmark with run-device-matrix.ps1." };
        SetContentView(label);
        if (savedInstanceState == null && Intent?.GetStringExtra("matrix") is { } command)
        {
            string directory = GetExternalFilesDir(null)?.AbsolutePath
                ?? throw new IOException("External app storage is unavailable.");
            label.Text = DeviceRun.Start(command, directory, $"Android ARM64 CoreCLR JIT, {Build.Manufacturer} {Build.Model}, API {(int)Build.VERSION.SdkInt}",
                message => RunOnUiThread(() => label.Text = message));
        }
    }
}
