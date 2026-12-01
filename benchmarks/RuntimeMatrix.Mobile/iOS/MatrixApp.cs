using System.Diagnostics.CodeAnalysis;
using Foundation;
using UIKit;

namespace LuminThread.Benchmarks;

internal static class MatrixApp
{
    internal static string? Command { get; private set; }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(MatrixSceneDelegate))]
    private static void Main(string[] args)
    {
        int index = Array.IndexOf(args, "--matrix");
        if (index >= 0 && index + 1 < args.Length) Command = args[index + 1];
        UIApplication.Main(args, null, typeof(MatrixAppDelegate));
    }
}

[Register("MatrixAppDelegate")]
public sealed class MatrixAppDelegate : UIApplicationDelegate
{
}

[Register("MatrixSceneDelegate")]
public sealed class MatrixSceneDelegate : UIWindowSceneDelegate
{
    private static int s_started;
    public override UIWindow? Window { get; set; }

    public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions)
    {
        if (scene is not UIWindowScene windowScene) return;
        var view = new UIViewController();
        Window = new UIWindow(windowScene) { RootViewController = view };
        Window.MakeKeyAndVisible();
        UIApplication.SharedApplication.IdleTimerDisabled = true;
        var label = new UILabel(view.View!.Bounds)
        {
            TextAlignment = UITextAlignment.Center,
            AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
            Text = "Launch with run-device-matrix.ps1"
        };
        view.View.AddSubview(label);
        if (MatrixApp.Command is { } command && Interlocked.Exchange(ref s_started, 1) == 0)
            label.Text = DeviceRun.Start(command, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                $"iOS ARM64 CoreCLR, {UIDevice.CurrentDevice.SystemVersion}",
                message => BeginInvokeOnMainThread(() => label.Text = message));
    }
}
