// Project-defined MCP tools: an ordinary Editor script, no asmdef needed. Used by bridge/scripts/explore.mjs.
using System;
using System.ComponentModel;
using System.Linq;
using Kensei.UnityMcp;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KenseiSamples
{
    public static class SampleTools
    {
        [UnityTool("sample_echo", "Echo the text back, optionally repeated.")]
        public static string Echo([Description("Text to echo.")] string text, [Description("How many times.")] int times = 1) =>
            string.Join(" ", Enumerable.Repeat(text, Math.Max(1, times)));

        [UnityTool("sample_scene_stats", "Counts of the objects in the active scene, with its cameras.", ReadOnly = true)]
        public static object SceneStats()
        {
            var scene = SceneManager.GetActiveScene();
            var roots = scene.GetRootGameObjects();
            return new
            {
                scene = scene.name,
                path = scene.path,
                rootObjects = roots.Length,
                gameObjects = roots.Sum(r => r.GetComponentsInChildren<Transform>(true).Length),
                cameras = roots.SelectMany(r => r.GetComponentsInChildren<Camera>(true)).ToArray(),
            };
        }

        [UnityTool("sample_fail", "Always throws, to show how exceptions are reported.")]
        public static string Fail() => throw new InvalidOperationException("sample_fail always fails");

        [MenuItem("Tools/Kensei Samples/Log Hello")]
        static void LogHello() => Debug.Log("KenseiSamples: hello from the menu");
    }
}
