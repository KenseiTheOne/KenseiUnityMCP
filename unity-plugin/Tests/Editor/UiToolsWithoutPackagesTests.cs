using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// uGUI and the Input System are optional for a host project. Each test here is compiled for the configuration it
    /// describes, so a run in a project without a package proves that the plugin builds there and says what is missing.
    /// </summary>
    public class UiToolsWithoutPackagesTests
    {
#if !KENSEI_MCP_UGUI
        [Test]
        public void GetUiSaysThatUguiIsNotInstalled()
        {
            var task = UiToolInvoker.Invoke("get_ui", new JObject { ["audit"] = true });
            Assert.That(task.IsCompleted && !task.IsFaulted, Is.True, task.Exception?.ToString());
            var text = UiToolInvoker.Text(task.Result);
            Assert.That(text, Does.Contain("uGUI canvases are not read: uGUI (com.unity.ugui) is not installed in this project."));
            Assert.That(text, Does.Contain("0 elements, 0 interactable"));
        }
#endif

#if !KENSEI_MCP_INPUT_SYSTEM
        [Test]
        public void InputSystemPathIsRefusedWithoutThePackage()
        {
            Assert.That(() => InputSession.Acquire(InputVia.InputSystem, PointerDevice.Touch),
                Throws.TypeOf<ToolException>().With.Message.Contains("the Input System package (com.unity.inputsystem) is not installed in this project. Use via=uiEvents"));
            try
            {
                Assert.That(InputSession.Acquire(InputVia.Auto, PointerDevice.Touch), Is.TypeOf<UiEventsBackend>(), "auto falls back to UI events");
            }
            finally
            {
                InputSession.Release();
            }
        }
#endif

        [Test]
        public void UiEventsPathIsAlwaysThere()
        {
            try
            {
                var backend = InputSession.Acquire(InputVia.UiEvents, PointerDevice.Touch);
                Assert.That(backend, Is.TypeOf<UiEventsBackend>());
                Assert.That(backend.Name, Does.Contain("reaches UI handlers only"));
                // Nothing on screen takes it: a result, not an exception.
                Assert.That(backend.PointerDown(1, new UnityEngine.Vector2(-50, -50)), Is.Null);
                Assert.That(backend.PointerUp(1, new UnityEngine.Vector2(-50, -50)), Is.Null);
            }
            finally
            {
                InputSession.Release();
            }
        }
    }
}
