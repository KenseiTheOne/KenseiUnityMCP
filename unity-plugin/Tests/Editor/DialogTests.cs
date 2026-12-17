using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Kensei.UnityMcp.Dialogs;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kensei.UnityMcp.Tests
{
    public class ModalDialogTests
    {
        [Test]
        public void AnAlertHasNoWindowTitleSoItsFirstTextIsTheTitle()
        {
            var dialog = ModalDialog.FromWindow("", new[] { "Scene(s) Have Been Modified", "Do you want to save?", "Assets/Main.unity" },
                new[] { "Save", "Don't Save", "Cancel" });
            Assert.That(dialog.Title, Is.EqualTo("Scene(s) Have Been Modified"));
            Assert.That(dialog.Message, Is.EqualTo("Do you want to save?\nAssets/Main.unity"));
            Assert.That(dialog.Buttons, Is.EqualTo(new[] { "Save", "Don't Save", "Cancel" }));
        }

        [Test]
        public void ATitledWindowKeepsItsTitleAndDropsTheTextThatRepeatsIt()
        {
            var dialog = ModalDialog.FromWindow("Build Profiles", new[] { "Build Profiles", "", null }, new[] { "", null, "  " });
            Assert.That(dialog.Title, Is.EqualTo("Build Profiles"));
            Assert.That(dialog.Message, Is.Empty);
            Assert.That(dialog.Buttons, Is.Empty);
        }

        [Test]
        public void NullsReadAsEmpty()
        {
            var dialog = ModalDialog.FromWindow(null, null, null);
            Assert.That(dialog.Title, Is.Empty);
            Assert.That(dialog.Message, Is.Empty);
            Assert.That(dialog.Buttons, Is.Empty);
        }

        [Test]
        public void LongTextsAreCut()
        {
            var dialog = ModalDialog.FromWindow("T", new[] { new string('x', 5000) }, new[] { "OK" });
            Assert.That(dialog.Message.Length, Is.EqualTo(2001));
            Assert.That(dialog.Message, Does.EndWith("…"));
        }

        [Test]
        public void DescribesOnOneLine()
        {
            Assert.That(new ModalDialog("Title", "Line one.\nLine two.", new[] { "Yes", "No" }).Describe(),
                Is.EqualTo("\"Title\" — Line one. Line two. [Yes | No]"));
            Assert.That(new ModalDialog("Window", "", null).Describe(), Is.EqualTo("\"Window\" (no buttons that can be pressed)"));
        }

        [Test]
        public void SerializesTitleMessageAndButtons()
        {
            var json = new ModalDialog("T", "M", new[] { "A", "B" }).ToJson();
            Assert.That(json.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("{\"title\":\"T\",\"message\":\"M\",\"buttons\":[\"A\",\"B\"]}"));
        }

        [Test]
        public void MatchesOnlyTheSameTitleMessageAndButtons()
        {
            var dialog = new ModalDialog("T", "M", new[] { "A", "B" });
            Assert.That(dialog.Matches(new ModalDialog("T", "M", new[] { "A", "B" })), Is.True);
            Assert.That(dialog.Matches(new ModalDialog("T", "M", new[] { "B", "A" })), Is.False);
            Assert.That(dialog.Matches(new ModalDialog("T", "other", new[] { "A", "B" })), Is.False);
            Assert.That(dialog.Matches(new ModalDialog("other", "M", new[] { "A", "B" })), Is.False);
            Assert.That(dialog.Matches(null), Is.False);
        }

        static readonly ModalDialog Save = new ModalDialog("Save?", "", new[] { "Save", "Don't Save", "Cancel" });

        [TestCase("Save", 0)]
        [TestCase("  cancel ", 2)]
        [TestCase("DON'T SAVE", 1)]
        public void FindsAButtonByLabelIgnoringCaseAndSpaces(string label, int expected)
        {
            Assert.That(Save.FindButton(label, null, out var error), Is.EqualTo(expected));
            Assert.That(error, Is.Null);
        }

        [Test]
        public void FindsAButtonByOneBasedIndex()
        {
            Assert.That(Save.FindButton(null, 1, out _), Is.EqualTo(0));
            Assert.That(Save.FindButton(null, 3, out _), Is.EqualTo(2));
            Assert.That(Save.FindButton(null, 0, out var low), Is.EqualTo(-1));
            StringAssert.Contains("index 0 is out of range", low);
            Assert.That(Save.FindButton(null, 4, out var high), Is.EqualTo(-1));
            StringAssert.Contains("3 button(s): Save | Don't Save | Cancel", high);
        }

        [Test]
        public void AnUnknownLabelListsTheButtons()
        {
            Assert.That(Save.FindButton("Yes", null, out var error), Is.EqualTo(-1));
            Assert.That(error, Is.EqualTo("the dialog \"Save?\" has no button \"Yes\"; its buttons: Save | Don't Save | Cancel"));
        }

        [Test]
        public void APrefixOfALabelDoesNotMatch()
        {
            Assert.That(Save.FindButton("Sav", null, out _), Is.EqualTo(-1));
            Assert.That(Save.FindButton("Don't", null, out _), Is.EqualTo(-1));
        }

        [Test]
        public void TwoButtonsWithOneLabelNeedAnIndex()
        {
            var dialog = new ModalDialog("T", "", new[] { "OK", "ok" });
            Assert.That(dialog.FindButton("OK", null, out var error), Is.EqualTo(-1));
            StringAssert.Contains("2 buttons labelled \"OK\"", error);
            Assert.That(dialog.FindButton(null, 2, out _), Is.EqualTo(1));
        }

        [Test]
        public void NeedsExactlyOneOfLabelAndIndex()
        {
            Assert.That(Save.FindButton(null, null, out var neither), Is.EqualTo(-1));
            StringAssert.Contains("either 'button'", neither);
            Assert.That(Save.FindButton("Save", 1, out var both), Is.EqualTo(-1));
            StringAssert.Contains("either 'button'", both);
        }

        [Test]
        public void ADialogWithoutButtonsCannotBeAnswered()
        {
            Assert.That(new ModalDialog("Picker", "", null).FindButton("Cancel", null, out var error), Is.EqualTo(-1));
            StringAssert.Contains("has no buttons that can be pressed", error);
        }

        [TestCase("&Yes", "Yes")]
        [TestCase("O&K", "OK")]
        [TestCase("Don't Save", "Don't Save")]
        [TestCase("&Save & Quit", "Save & Quit")]
        [TestCase("Save & Quit", "Save & Quit")]
        [TestCase("&", "&")]
        [TestCase("", "")]
        [TestCase(null, "")]
        public void WindowsButtonLabelsLoseTheirShortcutMarker(string label, string expected)
        {
            Assert.That(WindowsDialogs.StripMnemonic(label), Is.EqualTo(expected));
        }
    }

    public class DialogServiceTests
    {
        sealed class FakeBackend : IDialogBackend
        {
            public readonly Queue<DialogProbe> Probes = new Queue<DialogProbe>();
            /// <summary>Returned once <see cref="Probes"/> runs out.</summary>
            public DialogProbe Default = DialogProbe.Answered(null);
            public PressResult PressResult = new PressResult(PressOutcome.Pressed);
            public int ProbeCount;
            public readonly List<(ModalDialog Dialog, int Button)> Presses = new List<(ModalDialog, int)>();
            public Action OnPress;

            public DialogProbe Probe(int timeoutMs)
            {
                ProbeCount++;
                return Probes.Count > 0 ? Probes.Dequeue() : Default;
            }

            public PressResult Press(ModalDialog expected, int buttonIndex, int timeoutMs)
            {
                Presses.Add((expected, buttonIndex));
                OnPress?.Invoke();
                return PressResult;
            }
        }

        static readonly ModalDialog Save = new ModalDialog("Save?", "Unsaved changes.", new[] { "Save", "Don't Save", "Cancel" });
        static readonly ModalDialog Other = new ModalDialog("Sure?", "", new[] { "Yes", "No" });

        static DialogProbe Open(params ModalDialog[] dialogs) => DialogProbe.Answered(dialogs);

        FakeBackend _backend;
        long _updates;
        DialogService _service;

        [SetUp]
        public void SetUp()
        {
            _backend = new FakeBackend();
            _updates = 100;
            _service = new DialogService(_backend, () => _updates, closeWaitMs: 150);
        }

        JObject Ping(long msSinceUpdate)
        {
            var ping = new JObject { ["msSinceUpdate"] = msSinceUpdate };
            _service.Describe(ping, msSinceUpdate);
            return ping;
        }

        static string Code(JObject response) => (string)response["error"]?["code"];
        static string Message(JObject response) => (string)response["error"]?["message"];

        [Test]
        public void AnUpdatingMainThreadIsNotLookedAt()
        {
            var ping = Ping(DialogService.ProbeAfterMs - 1);
            Assert.That(_backend.ProbeCount, Is.Zero);
            Assert.That(ping.ContainsKey("dialogs"), Is.False);
            Assert.That(ping.ContainsKey("dialogProbe"), Is.False);
        }

        [Test]
        public void AStalledMainThreadGetsItsDialogsListed()
        {
            _backend.Default = Open(Save, Other);
            var ping = Ping(DialogService.ProbeAfterMs);
            Assert.That(ping["dialogs"].ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo(
                "[{\"title\":\"Save?\",\"message\":\"Unsaved changes.\",\"buttons\":[\"Save\",\"Don't Save\",\"Cancel\"]}," +
                "{\"title\":\"Sure?\",\"message\":\"\",\"buttons\":[\"Yes\",\"No\"]}]"));
            Assert.That(ping.ContainsKey("dialogProbe"), Is.False);
        }

        [Test]
        public void ALookThatFindsNothingSaysSoWithAnEmptyList()
        {
            var ping = Ping(5000);
            Assert.That(ping["dialogs"], Is.InstanceOf<JArray>());
            Assert.That((JArray)ping["dialogs"], Is.Empty);
        }

        [Test]
        public void ABusyMainThreadIsReportedAsUnanswered()
        {
            _backend.Default = DialogProbe.Unanswered;
            var ping = Ping(5000);
            Assert.That((string)ping["dialogProbe"], Is.EqualTo("unanswered"));
            Assert.That(ping.ContainsKey("dialogs"), Is.False);
        }

        [Test]
        public void AnUnsupportedOrFailedLookAddsNothing()
        {
            _backend.Probes.Enqueue(DialogProbe.Unsupported);
            Assert.That(Ping(5000).Count, Is.EqualTo(1));
            _service = new DialogService(_backend, () => _updates);
            _backend.Probes.Enqueue(DialogProbe.Failed("AXError -25208"));
            Assert.That(Ping(5000).Count, Is.EqualTo(1));
        }

        [Test]
        public void PingsInQuickSuccessionShareOneLook()
        {
            _backend.Default = Open(Save);
            Ping(5000);
            var second = Ping(5000);
            Assert.That(_backend.ProbeCount, Is.EqualTo(1));
            Assert.That(((JArray)second["dialogs"]).Count, Is.EqualTo(1));
        }

        [Test]
        public void AnswerPressesTheButtonFoundByLabelAndReportsTheDialogClosed()
        {
            _backend.Probes.Enqueue(Open(Save));
            _backend.OnPress = () => _updates++; // the main thread runs again
            var response = _service.Answer("7", new JObject { ["button"] = "cancel", ["title"] = "save?" });

            Assert.That((bool)response["ok"], Is.True, response.ToString());
            Assert.That((string)response["id"], Is.EqualTo("7"));
            Assert.That(response["result"].ToString(Newtonsoft.Json.Formatting.None),
                Is.EqualTo("{\"pressed\":\"Cancel\",\"title\":\"Save?\",\"closed\":true,\"dialogs\":[]}"));
            Assert.That(_backend.Presses.Single().Button, Is.EqualTo(2));
            Assert.That(_backend.Presses.Single().Dialog, Is.SameAs(Save));
        }

        [Test]
        public void AnswerByIndexReportsTheDialogThatOpensNext()
        {
            _backend.Probes.Enqueue(Open(Save));
            _backend.Probes.Enqueue(Open(Other));
            var response = _service.Answer("1", new JObject { ["index"] = 2 });

            Assert.That((string)response["result"]["pressed"], Is.EqualTo("Don't Save"));
            Assert.That((bool)response["result"]["closed"], Is.True);
            Assert.That((string)response["result"]["dialogs"][0]["title"], Is.EqualTo("Sure?"));
        }

        [Test]
        public void AMainThreadThatRunsCodeAfterThePressCountsAsClosed()
        {
            _backend.Probes.Enqueue(Open(Save));
            _backend.Probes.Enqueue(DialogProbe.Unanswered);
            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That((bool)response["result"]["closed"], Is.True);
            Assert.That((JArray)response["result"]["dialogs"], Is.Empty);
        }

        [Test]
        public void ADialogThatStaysOpenIsReportedAsNotClosed()
        {
            _backend.Default = Open(Save);
            var clock = Stopwatch.StartNew();
            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That((bool)response["ok"], Is.True);
            Assert.That((bool)response["result"]["closed"], Is.False);
            Assert.That((string)response["result"]["dialogs"][0]["title"], Is.EqualTo("Save?"));
            Assert.That(clock.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(140).And.LessThan(5000));
        }

        [Test]
        public void AFailedLookAfterThePressIsRepeatedInsteadOfCountingAsClosed()
        {
            _backend.Probes.Enqueue(Open(Save));
            _backend.Probes.Enqueue(DialogProbe.Failed(MacDialogs.StillLooking));
            _backend.Probes.Enqueue(DialogProbe.Failed(MacDialogs.StillLooking));
            _backend.Probes.Enqueue(Open(Other));
            _service = new DialogService(_backend, () => _updates, closeWaitMs: 10_000);
            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That((bool)response["result"]["closed"], Is.True);
            Assert.That((string)response["result"]["dialogs"][0]["title"], Is.EqualTo("Sure?"));
            Assert.That(_backend.ProbeCount, Is.EqualTo(4));
        }

        [Test]
        public void ADialogNobodyCouldSeeClosingIsReportedAsNotClosed()
        {
            _backend.Probes.Enqueue(Open(Save));
            _backend.Default = DialogProbe.Failed(MacDialogs.StillLooking);
            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That((bool)response["ok"], Is.True);
            Assert.That((bool)response["result"]["closed"], Is.False);
            Assert.That((JArray)response["result"]["dialogs"], Is.Empty);
            Assert.That(_backend.ProbeCount, Is.GreaterThan(2), "it kept looking until the wait ran out");
        }

        [Test]
        public void ALookThatIsStillRunningSaysNothingInAPingAndRefusesAnAnswer()
        {
            _backend.Default = DialogProbe.Failed(MacDialogs.StillLooking);
            var ping = Ping(5000);
            Assert.That(ping.ContainsKey("dialogs"), Is.False, "not 'no dialog found'");
            Assert.That(ping.ContainsKey("dialogProbe"), Is.False, "not 'the main thread runs code'");

            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That(Code(response), Is.EqualTo("dialog_failed"));
            StringAssert.Contains(MacDialogs.StillLooking, Message(response));
            Assert.That(_backend.Presses, Is.Empty);
        }

        [Test]
        public void APressTheMainThreadTookButDidNotReportIsJudgedByTheDialog()
        {
            _backend.Probes.Enqueue(Open(Save));
            _backend.PressResult = new PressResult(PressOutcome.Unknown);
            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That((bool)response["result"]["closed"], Is.True); // the next look finds no dialog
        }

        [Test]
        public void AnswerRefusesAnotherDialogThanTheOneNamed()
        {
            _backend.Default = Open(Save);
            var response = _service.Answer("1", new JObject { ["button"] = "Save", ["title"] = "Quit?" });
            Assert.That(Code(response), Is.EqualTo("dialog_changed"));
            StringAssert.Contains("is not \"Quit?\" but \"Save?\"", Message(response));
            Assert.That(_backend.Presses, Is.Empty);
        }

        [Test]
        public void AnswerListsTheButtonsWhenTheLabelIsUnknown()
        {
            _backend.Default = Open(Save);
            var response = _service.Answer("1", new JObject { ["button"] = "Yes" });
            Assert.That(Code(response), Is.EqualTo("button_not_found"));
            StringAssert.Contains("its buttons: Save | Don't Save | Cancel; nothing was pressed", Message(response));
            Assert.That(_backend.Presses, Is.Empty);
        }

        [Test]
        public void AnswerOnlyActsOnTheFrontmostDialog()
        {
            _backend.Default = Open(Other, Save);
            Assert.That(Code(_service.Answer("1", new JObject { ["button"] = "Save" })), Is.EqualTo("button_not_found"));
        }

        [Test]
        public void AnswerSaysWhenThereIsNothingToAnswer()
        {
            Assert.That(Code(_service.Answer("1", new JObject { ["button"] = "OK" })), Is.EqualTo("no_dialog"));

            _backend.Default = DialogProbe.Unanswered;
            var busy = _service.Answer("1", new JObject { ["button"] = "OK" });
            Assert.That(Code(busy), Is.EqualTo("no_dialog"));
            StringAssert.Contains("running code", Message(busy));

            _backend.Default = DialogProbe.Unsupported;
            Assert.That(Code(_service.Answer("1", new JObject { ["button"] = "OK" })), Is.EqualTo("dialog_unsupported"));

            _backend.Default = DialogProbe.Failed("AXError -25208");
            var failed = _service.Answer("1", new JObject { ["button"] = "OK" });
            Assert.That(Code(failed), Is.EqualTo("dialog_failed"));
            StringAssert.Contains("AXError -25208", Message(failed));
            Assert.That(_backend.Presses, Is.Empty);
        }

        [TestCase("Changed", "dialog_changed")]
        [TestCase("Unanswered", "no_dialog")]
        [TestCase("Unsupported", "dialog_unsupported")]
        [TestCase("Failed", "dialog_failed")]
        public void AnswerReportsAPressThatDidNotHappen(string outcomeName, string code)
        {
            var outcome = (PressOutcome)Enum.Parse(typeof(PressOutcome), outcomeName);
            _backend.Default = Open(Save);
            _backend.PressResult = new PressResult(outcome, outcome == PressOutcome.Failed ? "the press failed (AXError -25200)" : null);
            var response = _service.Answer("1", new JObject { ["button"] = "Save" });
            Assert.That((bool)response["ok"], Is.False);
            Assert.That(Code(response), Is.EqualTo(code));
        }

        [Test]
        public void AnswerRejectsMalformedParams()
        {
            _backend.Default = Open(Save);
            foreach (var bad in new[]
                     {
                         new JObject(),
                         new JObject { ["button"] = "Save", ["index"] = 1 },
                         new JObject { ["button"] = 3 },
                         new JObject { ["index"] = "1" },
                         new JObject { ["index"] = 1.5 },
                         new JObject { ["button"] = "Save", ["title"] = 4 },
                         new JObject { ["title"] = "Save?" },
                     })
            {
                var response = _service.Answer("1", bad);
                Assert.That(Code(response), Is.EqualTo("invalid_params"), bad.ToString(Newtonsoft.Json.Formatting.None));
            }
            Assert.That(_service.Answer("1", null)["ok"].Value<bool>(), Is.False);
            Assert.That(_backend.ProbeCount, Is.Zero);
            Assert.That(_backend.Presses, Is.Empty);
        }

        [Test]
        public void AnAnswerMakesTheNextPingLookAgain()
        {
            _backend.Default = Open(Save);
            Ping(5000);
            _backend.OnPress = () => _updates++;
            _service.Answer("1", new JObject { ["button"] = "Save" });
            var before = _backend.ProbeCount;
            Ping(5000);
            Assert.That(_backend.ProbeCount, Is.EqualTo(before + 1));
        }
    }

    /// <summary>What decides, on macOS, whether a modal window is a message box and what a request's ending means.</summary>
    public class MacDialogsLogicTests
    {
        [Test]
        public void AnAlertIsBuiltFromAnIconTextsAndButtons()
        {
            // The direct children of a real Editor alert, as Accessibility listed them.
            Assert.That(MacDialogs.IsBuiltLikeAMessageBox(new[] { "AXImage", "AXStaticText", "AXStaticText", "AXButton", "AXButton", "AXButton" }), Is.True);
            Assert.That(MacDialogs.IsBuiltLikeAMessageBox(new[] { "AXImage", "AXStaticText", "AXCheckBox", "AXButton" }), Is.True, "an opt-out box");
            // A modal Editor window: its title text and its close, zoom and minimize buttons (which have no titles).
            Assert.That(MacDialogs.IsBuiltLikeAMessageBox(new[] { "AXButton", "AXButton", "AXButton", "AXStaticText" }), Is.True);
            Assert.That(MacDialogs.IsBuiltLikeAMessageBox(new string[0]), Is.True);
        }

        // A file picker as a real Editor showed it: its content could not be read (it lives in a system service).
        [TestCase("|AXButton")]
        // The same picker read by a process that may look into it, and other forms.
        [TestCase("AXSplitGroup|AXButton|AXButton")]
        [TestCase("AXStaticText|AXTextField|AXButton|AXButton")]
        [TestCase("AXStaticText|AXGroup|AXButton")]
        [TestCase("AXStaticText|AXScrollArea|AXButton")]
        [TestCase("AXStaticText|AXPopUpButton|AXButton")]
        [TestCase("AXStaticText|AXMenuButton|AXButton")]
        [TestCase("axbutton")]
        public void AnyOtherChildMakesItSomethingElse(string roles)
        {
            Assert.That(MacDialogs.IsBuiltLikeAMessageBox(roles.Split('|')), Is.False);
        }

        [Test]
        public void AChildWithoutARoleMakesItSomethingElse()
        {
            Assert.That(MacDialogs.IsBuiltLikeAMessageBox(new[] { "AXStaticText", null, "AXButton" }), Is.False);
        }

        [Test]
        public void OnlyARequestTheMainThreadNeverTookMeansItRunsCode()
        {
            var served = DialogProbe.Answered(new[] { new ModalDialog("T", "", new[] { "OK" }) });
            Assert.That(MacDialogs.ProbeFor(MacDialogs.JobEnd.Done, served), Is.SameAs(served));
            Assert.That(MacDialogs.ProbeFor(MacDialogs.JobEnd.NotStarted, null).Outcome, Is.EqualTo(ProbeOutcome.Unanswered));
            Assert.That(MacDialogs.ProbeFor(MacDialogs.JobEnd.NotInstalled, null).Outcome, Is.EqualTo(ProbeOutcome.Unsupported));

            var stillRunning = MacDialogs.ProbeFor(MacDialogs.JobEnd.Started, null);
            Assert.That(stillRunning.Outcome, Is.EqualTo(ProbeOutcome.Failed), "neither 'no dialog' nor 'runs code'");
            Assert.That(stillRunning.Error, Is.EqualTo(MacDialogs.StillLooking));
            Assert.That(stillRunning.Dialogs, Is.Empty);

            Assert.That(MacDialogs.ProbeFor(MacDialogs.JobEnd.Done, null).Outcome, Is.EqualTo(ProbeOutcome.Failed));
        }

        [Test]
        public void APressTheMainThreadTookAndDidNotFinishIsUnknown()
        {
            var served = new PressResult(PressOutcome.Pressed);
            Assert.That(MacDialogs.PressFor(MacDialogs.JobEnd.Done, served).Outcome, Is.EqualTo(PressOutcome.Pressed));
            Assert.That(MacDialogs.PressFor(MacDialogs.JobEnd.Started, default).Outcome, Is.EqualTo(PressOutcome.Unknown));
            Assert.That(MacDialogs.PressFor(MacDialogs.JobEnd.NotStarted, default).Outcome, Is.EqualTo(PressOutcome.Unanswered));
            Assert.That(MacDialogs.PressFor(MacDialogs.JobEnd.NotInstalled, default).Outcome, Is.EqualTo(PressOutcome.Unsupported));
        }
    }

    /// <summary>The decisions of the Windows backend that need no window. The Win32 calls themselves have never run.</summary>
    public class WindowsDialogsLogicTests
    {
        const uint Pid = 4242;
        const uint MainThread = 7;

        static WindowsDialogs.WindowFacts Modal() => new WindowsDialogs.WindowFacts
        {
            ProcessId = Pid, ThreadId = MainThread, Visible = true, Enabled = true, HasOwner = true, OwnerEnabled = false,
        };

        [Test]
        public void AModalWindowIsEnabledWhileItsOwnerIsDisabled()
        {
            Assert.That(WindowsDialogs.HoldsMainThread(Modal(), Pid, MainThread), Is.True);
        }

        [Test]
        public void OtherWindowsDoNotHoldTheMainThread()
        {
            var otherProcess = Modal(); otherProcess.ProcessId = Pid + 1;
            var otherThread = Modal(); otherThread.ThreadId = MainThread + 1; // a message box or a helper window of another thread
            var hidden = Modal(); hidden.Visible = false;
            var disabled = Modal(); disabled.Enabled = false; // a window under the modal one
            var progress = Modal(); progress.HasOwner = false; // a progress window has no owner
            var utility = Modal(); utility.OwnerEnabled = true; // a floating window over a working main window
            foreach (var window in new[] { otherProcess, otherThread, hidden, disabled, progress, utility })
                Assert.That(WindowsDialogs.HoldsMainThread(window, Pid, MainThread), Is.False);
        }

        const long PushButton = 0x50010000L, DefaultButton = 0x50010001L, CheckBox = 0x50010003L, GroupBox = 0x50000007L;
        const long ReadOnlyEdit = 0x50200804L, EditableEdit = 0x50010080L;

        [TestCase("Static", 0x50000000L, "Text")]
        [TestCase("STATIC", 0x50000003L, "Text")]
        [TestCase("Edit", ReadOnlyEdit, "Text")]
        [TestCase("Edit", EditableEdit, "Foreign")]
        [TestCase("Button", PushButton, "PushButton")]
        [TestCase("button", DefaultButton, "PushButton")]
        [TestCase("Button", CheckBox, "OtherButton")]
        [TestCase("Button", GroupBox, "OtherButton")]
        [TestCase("SysListView32", 0x50000000L, "Foreign")]
        [TestCase("ComboBoxEx32", 0x50000000L, "Foreign")]
        [TestCase("DirectUIHWND", 0x50000000L, "Foreign")]
        [TestCase("", 0L, "Foreign")]
        public void ControlsAreTextsButtonsOrForeign(string className, long style, string expected)
        {
            Assert.That(WindowsDialogs.Classify(className, style).ToString(), Is.EqualTo(expected));
        }

        [Test]
        public void ButtonsAreOfferedOnlyForADialogThatHoldsNothingButTextsAndButtons()
        {
            var messageBox = new[] { WindowsDialogs.ControlKind.Text, WindowsDialogs.ControlKind.Text, WindowsDialogs.ControlKind.PushButton, WindowsDialogs.ControlKind.OtherButton };
            Assert.That(WindowsDialogs.OffersButtons("#32770", messageBox), Is.True);
            Assert.That(WindowsDialogs.OffersButtons("#32770", new WindowsDialogs.ControlKind[0]), Is.True);

            // A file picker is a dialog too, with push buttons, but it holds other controls.
            var picker = messageBox.Concat(new[] { WindowsDialogs.ControlKind.Foreign });
            Assert.That(WindowsDialogs.OffersButtons("#32770", picker), Is.False);
            // A modal Editor window, or any window of another class, even with buttons in it.
            Assert.That(WindowsDialogs.OffersButtons("UnityContainerWndClass", messageBox), Is.False);
            Assert.That(WindowsDialogs.OffersButtons("", messageBox), Is.False);
            Assert.That(WindowsDialogs.OffersButtons(null, messageBox), Is.False);
        }

        [Test]
        public void OneLookHasOneDeadlineForAllItsWaits()
        {
            Assert.That(new WindowsDialogs.Deadline(0).Next(200), Is.Zero);
            Assert.That(new WindowsDialogs.Deadline(-5).Next(200), Is.Zero);
            Assert.That(new WindowsDialogs.Deadline(50).Next(200), Is.InRange(1, 50));
            Assert.That(new WindowsDialogs.Deadline(10_000).Next(200), Is.EqualTo(200));

            var deadline = new WindowsDialogs.Deadline(30);
            System.Threading.Thread.Sleep(60);
            Assert.That(deadline.Next(200), Is.Zero, "nothing more is asked of the main thread once the time is up");
        }
    }

    /// <summary>
    /// The native half on macOS, without a dialog: the run loop source is installed, served by the main thread, and
    /// gone after uninstall. Reading a real dialog and pressing its button needs an interactive Editor.
    /// </summary>
    public class MacDialogsTests
    {
        bool _wasInstalled;

        [SetUp]
        public void SetUp() => _wasInstalled = MacDialogs.Installed;

        [TearDown]
        public void TearDown()
        {
            if (Application.platform != RuntimePlatform.OSXEditor) return;
            // Leave the Editor as it was: an interactive one keeps its detection, a batch-mode one has none.
            if (_wasInstalled) MacDialogs.Install();
            else MacDialogs.Uninstall();
        }

        [Test]
        [UnityPlatform(RuntimePlatform.OSXEditor)]
        public void TheMainThreadServesALookRequestedFromAnotherThread()
        {
            Assert.That(MacDialogs.Install(), Is.True);
            Assert.That(MacDialogs.Install(), Is.True, "installing twice is fine");

            var look = Task.Run(() => new MacDialogs().Probe(5000));
            var clock = Stopwatch.StartNew();
            while (!look.IsCompleted && clock.ElapsedMilliseconds < 6000) MacDialogs.RunMainLoopOnce(0.02);

            Assert.That(look.IsCompleted, Is.True);
            // A batch-mode Editor may refuse Accessibility altogether (Failed); either way the main thread answered.
            Assert.That(look.Result.Outcome, Is.EqualTo(ProbeOutcome.Answered).Or.EqualTo(ProbeOutcome.Failed), look.Result.Error);
            // No modal dialog is open while tests run.
            Assert.That(look.Result.Dialogs, Is.Empty);
        }

        [Test]
        [UnityPlatform(RuntimePlatform.OSXEditor)]
        public void ALookIsUnansweredWhileTheMainThreadDoesNotRunItsLoop()
        {
            Assert.That(MacDialogs.Install(), Is.True);
            // This thread is the main thread and it is busy waiting right here, like a long import would keep it.
            var look = Task.Run(() => new MacDialogs().Probe(150));
            Assert.That(look.Wait(5000), Is.True);
            Assert.That(look.Result.Outcome, Is.EqualTo(ProbeOutcome.Unanswered));

            // The abandoned request does nothing when the loop runs later, and the next look is served as usual.
            MacDialogs.RunMainLoopOnce(0.02);
            var next = Task.Run(() => new MacDialogs().Probe(5000));
            var clock = Stopwatch.StartNew();
            while (!next.IsCompleted && clock.ElapsedMilliseconds < 6000) MacDialogs.RunMainLoopOnce(0.02);
            Assert.That(next.Result.Outcome, Is.Not.EqualTo(ProbeOutcome.Unanswered));
        }

        [Test]
        [UnityPlatform(RuntimePlatform.OSXEditor)]
        public void NothingIsAskedOnceUninstalled()
        {
            Assert.That(MacDialogs.Install(), Is.True);
            MacDialogs.Uninstall();
            MacDialogs.Uninstall(); // twice is fine
            Assert.That(MacDialogs.Installed, Is.False);
            Assert.That(new MacDialogs().Probe(100).Outcome, Is.EqualTo(ProbeOutcome.Unsupported));
            Assert.That(new MacDialogs().Press(new ModalDialog("T", "", new[] { "OK" }), 0, 100).Outcome, Is.EqualTo(PressOutcome.Unsupported));
        }
    }
}
