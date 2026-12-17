using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>The real <see cref="ITestRunnerFacade"/>: TestRunnerApi (some of it internal in Test Framework 1.6) and the Editor.</summary>
    internal sealed class EditorTestRunner : ITestRunnerFacade
    {
        const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        // Delegates, not MethodInfo.Invoke: the poller asks every Editor update, and Invoke allocates (boxing, args).
        static readonly Func<bool> IsRunActiveCall =
            Bind<Func<bool>>(typeof(TestRunnerApi).GetMethod("IsRunActive", AnyStatic, null, Type.EmptyTypes, null));

        static readonly Func<string, bool> IsRunningCall =
            Bind<Func<string, bool>>(typeof(TestRunnerApi).GetMethod("IsRunning", AnyStatic, null, new[] { typeof(string) }, null));

        static readonly PropertyInfo RunPlayModeAsEditModeProperty =
            typeof(PlayerSettings).GetProperty("runPlayModeTestAsEditModeTest", AnyStatic);

        // Kept by CallbacksHolder until the domain reloads; registered again by the next domain.
        static bool _callbacksRegistered;

        public string Execute(TestMode mode, Filter[] filters)
        {
            // CancelTestRun is static, so the instance is only needed to start the run.
            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            try
            {
                // Never runSynchronously: in PlayMode it waits for a Play Mode that only starts on a later frame.
                return api.Execute(new ExecutionSettings(filters));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(api);
            }
        }

        public bool CancelTestRun(string guid) => !string.IsNullOrEmpty(guid) && TestRunnerApi.CancelTestRun(guid);

        public bool? IsRunActive()
        {
            if (IsRunActiveCall == null) return null;
            try { return IsRunActiveCall(); }
            catch (Exception) { return null; }
        }

        public bool? IsRunning(string guid)
        {
            if (IsRunningCall == null || string.IsNullOrEmpty(guid)) return null;
            try { return IsRunningCall(guid); }
            catch (Exception) { return null; }
        }

        /// <summary>A delegate over a static internal method, or null when the method is missing or has another signature.</summary>
        static T Bind<T>(MethodInfo method) where T : Delegate
        {
            if (method == null) return null;
            try { return (T)Delegate.CreateDelegate(typeof(T), method, false); }
            catch (Exception) { return null; }
        }

        const BindingFlags AnyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.FlattenHierarchy;

        // Test Framework internals (1.6), looked up once per domain: OtherRunActive runs on every test callback.
        static readonly Type JobDataHolderType =
            typeof(TestRunnerApi).Assembly.GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobDataHolder");

        static readonly PropertyInfo JobDataHolderInstance = JobDataHolderType?.GetProperty("instance", AnyMember);
        static readonly FieldInfo TestRunsField = JobDataHolderType?.GetField("TestRuns", AnyMember);

        static readonly Type TestJobDataType =
            typeof(TestRunnerApi).Assembly.GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobData");

        static readonly FieldInfo IsRunningField = TestJobDataType?.GetField("isRunning", AnyMember);
        static readonly FieldInfo GuidField = TestJobDataType?.GetField("guid", AnyMember);

        /// <summary>Test Framework internals (1.6): TestJobDataHolder.instance, or null.</summary>
        static object JobDataHolder() => JobDataHolderInstance?.GetValue(null);

        /// <summary>Test Framework internals (1.6): TestJobDataHolder.instance.GetRunner(guid).GetData().editModeRunner.</summary>
        public object EditModeRunnerOf(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            try
            {
                var holder = JobDataHolder();
                var runner = holder?.GetType().GetMethod("GetRunner", AnyMember)?.Invoke(holder, new object[] { guid });
                var data = runner?.GetType().GetMethod("GetData", AnyMember)?.Invoke(runner, null);
                return data?.GetType().GetField("editModeRunner", AnyMember)?.GetValue(data);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Test Framework internals (1.6): a running entry of TestJobDataHolder.instance.TestRuns with another guid.</summary>
        public bool? OtherRunActive(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            try
            {
                if (TestRunsField == null || IsRunningField == null || GuidField == null) return null;
                if (!(TestRunsField.GetValue(JobDataHolder()) is System.Collections.IList runs)) return null;
                // An indexed loop: foreach over a non-generic IList boxes an enumerator per callback.
                for (var i = 0; i < runs.Count; i++)
                {
                    var data = runs[i];
                    if (!TestJobDataType.IsInstanceOfType(data)) continue;
                    if (IsRunningField.GetValue(data) is true && GuidField.GetValue(data) as string != guid) return true;
                }
                return false;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public void DisposeEditModeRunner(object runner)
        {
            if (!(runner is UnityEngine.Object obj) || obj == null) return; // already destroyed by a normal finish
            try { (runner as IDisposable)?.Dispose(); }
            catch (Exception) { /* best effort */ }
        }

        public bool IsPlaying => EditorApplication.isPlayingOrWillChangePlaymode;
        public bool IsPaused => EditorApplication.isPaused;
        public bool IsCompiling => EditorApplication.isCompiling;
        public bool ScriptCompilationFailed => EditorUtility.scriptCompilationFailed;

        public string PlayModeStartScene
        {
            get
            {
                var scene = EditorSceneManager.playModeStartScene;
                if (scene == null) return null;
                var path = AssetDatabase.GetAssetPath(scene);
                return string.IsNullOrEmpty(path) ? scene.name : path;
            }
        }
        public int Epoch => SessionState.GetInt(Plugin.EpochKey, 0);

        public string CheckScenes()
        {
            var scenes = new List<(string path, bool dirty)>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                scenes.Add((scene.path, scene.isDirty));
            }
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return RunTestsTool.DecideDirtyScenes(scenes, stage != null && PrefabTools.IsDirty(stage) ? stage.assetPath : null);
        }

        public IReadOnlyList<string> LeftoverBootstrapScenes()
        {
            try
            {
                return Directory.GetFiles(Application.dataPath, "InitTestScene*.unity", SearchOption.TopDirectoryOnly)
                    .Select(f => "Assets/" + Path.GetFileName(f))
                    .ToList();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        public bool? PlayModeRunsAsEditMode
        {
            get
            {
                try { return RunPlayModeAsEditModeProperty?.GetValue(null) as bool?; }
                catch (Exception) { return null; }
            }
        }

        public bool IsTestName(string fullName) => TestNames.IsTestMethod(fullName, AppDomain.CurrentDomain.GetAssemblies());

        public void RegisterCallbacks()
        {
            if (_callbacksRegistered) return;
            _callbacksRegistered = true;
            // Static and unconditional, as the Test Framework's own command-line runner does: a registration is lost
            // with the domain (CallbacksHolder is not serialized), and a per-run registration would pile up duplicates.
            TestRunnerApi.RegisterTestCallback(new Callbacks());
        }

        /// <summary>
        /// The tests a run will run: RunStarted gets the tree pruned by the run's filter, but its TestCaseCount is
        /// NUnit's unfiltered count (the whole assembly), so the leaves that are left are counted instead.
        /// </summary>
        internal static int CountLeaves(ITestAdaptor test)
        {
            if (test == null) return 0;
            if (!test.HasChildren) return test.IsSuite ? 0 : 1;
            var count = 0;
            foreach (var child in test.Children) count += CountLeaves(child);
            return count;
        }

        /// <summary>Forwards to <see cref="TestJobs.Current"/>, which ignores runs that are not its active job.</summary>
        sealed class Callbacks : IErrorCallbacks
        {
            public void RunStarted(ITestAdaptor testsToRun) => TestJobs.Current?.OnRunStarted(CountLeaves(testsToRun));

            public void RunFinished(ITestResultAdaptor result) => TestJobs.Current?.OnRunFinished(() => TestReport.FromResult(result));

            public void TestStarted(ITestAdaptor test) { }

            public void TestFinished(ITestResultAdaptor result)
            {
                if (!result.HasChildren && !result.Test.IsSuite) TestJobs.Current?.OnTestFinished();
            }

            public void OnError(string message) => TestJobs.Current?.OnError(message);
        }
    }
}
