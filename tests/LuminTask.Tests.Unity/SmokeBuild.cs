using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class SmokeBuild
{
    public static void Run()
    {
        var arguments = Environment.GetCommandLineArgs();
        int outputIndex = Array.IndexOf(arguments, "-luminPlayer");
        if (outputIndex < 0 || outputIndex == arguments.Length - 1)
            throw new ArgumentException("Pass -luminPlayer followed by the executable path.");

        Build(BuildTarget.StandaloneWindows64, arguments[outputIndex + 1]);
    }

    public static void RunLinux() => Build(BuildTarget.StandaloneLinux64, DefaultOutput("LuminTaskSmoke"));

    public static void RunWebGL() => Build(BuildTarget.WebGL, DefaultOutput("webgl"));

    private static string DefaultOutput(string name) =>
        Path.Combine(Directory.GetParent(Application.dataPath).FullName, "build", name);

    private static void Build(BuildTarget target, string output)
    {
        CheckTaskMonitor();
        var buildTarget = target == BuildTarget.WebGL ? NamedBuildTarget.WebGL : NamedBuildTarget.Standalone;
        if (target == BuildTarget.WebGL)
            PlayerSettings.WebGL.compressionFormat = WebGLCompressionFormat.Disabled;
        else
            PlayerSettings.SetScriptingBackend(buildTarget, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetManagedStrippingLevel(buildTarget, ManagedStrippingLevel.High);
        PlayerSettings.SetIl2CppCodeGeneration(buildTarget, Il2CppCodeGeneration.OptimizeSize);
        PlayerSettings.SetIl2CppCompilerConfiguration(buildTarget, Il2CppCompilerConfiguration.Release);
        PlayerSettings.SetApiCompatibilityLevel(buildTarget, ApiCompatibilityLevel.NET_Standard);
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        new GameObject("LuminTask smoke").AddComponent<SmokeEntry>();
        const string scenePath = "Assets/LuminSmoke.unity";
        EditorSceneManager.SaveScene(scene, scenePath);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { scenePath },
            locationPathName = output,
            target = target
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Unity player build failed: " + report.summary.result);
    }

    private static void CheckTaskMonitor()
    {
        if (!EditorApplication.ExecuteMenuItem("Window/LuminTask/Task Monitor"))
            throw new InvalidOperationException("The packaged LuminTask monitor menu is unavailable.");
        foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
        {
            if (window.GetType().FullName != "LuminThread.Unity.LuminTaskMonitorWindow") continue;
            window.Close();
            Debug.Log("LUMIN_UNITY_MONITOR_PASS");
            return;
        }
        throw new InvalidOperationException("The packaged LuminTask monitor window did not open.");
    }
}
