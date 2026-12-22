using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class BuildFixture
{
    public static void Windows()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("Room").AddComponent<Room>();
        new GameObject("Camera").AddComponent<Camera>();
        const string path = "Assets/Room.unity";
        if (!EditorSceneManager.SaveScene(scene, path)) throw new IOException("FixtureSceneSaveFailed");
        var result = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { path },
            target = BuildTarget.StandaloneWindows64,
            locationPathName = "Player/FixtureRoom.exe",
            options = BuildOptions.None
        });
        if (result.summary.result != BuildResult.Succeeded) throw new InvalidOperationException("FixtureBuildFailed");
    }
}
