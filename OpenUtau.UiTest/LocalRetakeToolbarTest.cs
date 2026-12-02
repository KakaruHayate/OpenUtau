using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.Api;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// The piano roll toolbar's tri-state local retake button: it cycles the level and
    /// collapses the acoustic level to variance for a voicebank without inpainting.
    /// </summary>
    public class LocalRetakeToolbarTest {
        class DsSinger : USinger {
            readonly bool supportsInpaint;
            public DsSinger(bool supportsInpaint) {
                this.supportsInpaint = supportsInpaint;
                found = true;
                loaded = true;
            }
            public override string Id => nameof(LocalRetakeToolbarTest);
            public override string Name => nameof(LocalRetakeToolbarTest);
            public override USingerType SingerType => USingerType.DiffSinger;
            public override bool SupportsAcousticInpaint => supportsInpaint;
            public override IList<string> SearchTerms { get; } = new List<string>();
            public override IList<USubbank> Subbanks { get; } = new List<USubbank>();
        }

        // One phoneme on each note, so the piano roll draws notes rather than errors.
        class OnePhonemePhonemizer : Phonemizer {
            public override void SetSinger(USinger singer) { }
            public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevs) =>
                new Result { phonemes = new[] { new Phoneme { phoneme = notes[0].lyric } } };
        }

        static void Click(Window window, Control target) {
            var center = target.TranslatePoint(
                new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            HeadlessUi.Flush();
        }

        static void SaveScreenshot(Window window, string name) {
            // Move the pointer off the button so the screenshot shows its normal state.
            window.MouseMove(new Point(20, 760));
            HeadlessUi.Flush();
            HeadlessUi.SaveScreenshot(window, nameof(LocalRetakeToolbarTest) + "-" + name);
        }

        /// <summary>The platform command modifier, matching PianoRoll's cmdKey.</summary>
        static RawInputModifiers CmdModifier =>
            OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

        /// <summary>The tooltip is the translated text plus the platform-specific shortcut hint.</summary>
        static string ExpectedTooltip(Window window, string key) {
            string shortcut = OperatingSystem.IsMacOS() ? "Cmd+L" : "Ctrl+L";
            string hint = string.Format(
                window.FindResource("pianoroll.toggle.localretake.hint") as string ?? "{0}", shortcut);
            return $"{window.FindResource(key) as string} {hint}";
        }

        /// <summary>
        /// The level cycles with the two-key Ctrl+L (Cmd+L on macOS); the older
        /// Ctrl+Shift+L combination keeps working as an alias.
        /// </summary>
        [Fact]
        public void CtrlLCyclesTheLevelAndCtrlShiftLStillWorks() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var document = DocManager.Inst;
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Errors.Clear();
                var preRender = Preferences.Default.PreRender;
                var previousLevel = Preferences.Default.DiffSingerLocalRetakeLevel;
                Preferences.Default.PreRender = false;
                Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.Off;
                var project = document.Project;
                project.tracks[0].Singer = new DsSinger(true);
                project.tracks[0].Phonemizer = new OnePhonemePhonemizer();
                project.tracks[0].RendererSettings.renderer = Renderers.DIFFSINGER;
                project.tracks[0].RendererSettings.Renderer = new DiffSingerRenderer();
                var model = new PianoRollViewModel();
                var pianoRoll = new PianoRoll(model);
                model.PlaybackViewModel = new PlaybackViewModel();
                var window = new Window { Width = 1600, Height = 800, Content = pianoRoll };
                try {
                    window.Show();
                    pianoRoll.InitializePianoRollWindowAsync();
                    var part = new UVoicePart { trackNo = 0, position = 0, Duration = 1920 };
                    part.notes.Add(project.CreateNote(60, 0, 480));
                    document.ExecuteCmd(new AddPartCommand(project, part));
                    document.ExecuteCmd(new LoadPartNotification(part, project, 0));
                    pianoRoll.AttachExpressions();
                    HeadlessUi.Flush();
                    HeadlessUi.Errors.Clear();

                    var notesVm = model.NotesViewModel;
                    Assert.True(notesVm.IsDiffSinger);
                    Assert.Equal((int)DiffSingerLocalRetake.Off, notesVm.LocalRetakeLevel);

                    pianoRoll.Focus();
                    window.KeyPress(Key.L, CmdModifier, PhysicalKey.L, "l");
                    HeadlessUi.Flush();
                    Assert.Equal((int)DiffSingerLocalRetake.Variance, notesVm.LocalRetakeLevel);

                    window.KeyPress(Key.L, CmdModifier | RawInputModifiers.Shift,
                        PhysicalKey.L, "l");
                    HeadlessUi.Flush();
                    Assert.Equal((int)DiffSingerLocalRetake.VarianceAndAcoustic, notesVm.LocalRetakeLevel);

                    Assert.Empty(HeadlessUi.Errors.Snapshot());
                } finally {
                    HeadlessUi.Flush();
                    window.Close();
                    Preferences.Default.DiffSingerLocalRetakeLevel = previousLevel;
                    Preferences.Default.PreRender = preRender;
                    document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                }
            });
        }

        [Fact]
        public void CyclesThreeLevelsAndCollapsesThemWithoutInpainting() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                var document = DocManager.Inst;
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Errors.Clear();
                var preRender = Preferences.Default.PreRender;
                var previousLevel = Preferences.Default.DiffSingerLocalRetakeLevel;
                Preferences.Default.PreRender = false;
                Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.Off;
                var project = document.Project;
                project.tracks[0].Singer = new DsSinger(true);
                project.tracks[0].Phonemizer = new OnePhonemePhonemizer();
                project.tracks[0].RendererSettings.renderer = Renderers.DIFFSINGER;
                project.tracks[0].RendererSettings.Renderer = new DiffSingerRenderer();
                var model = new PianoRollViewModel();
                var pianoRoll = new PianoRoll(model);
                model.PlaybackViewModel = new PlaybackViewModel();
                var window = new Window { Width = 1600, Height = 800, Content = pianoRoll };
                try {
                    window.Show();
                    pianoRoll.InitializePianoRollWindowAsync();
                    var part = new UVoicePart { trackNo = 0, position = 0, Duration = 1920 };
                    part.notes.Add(project.CreateNote(60, 0, 480));
                    document.ExecuteCmd(new AddPartCommand(project, part));
                    document.ExecuteCmd(new LoadPartNotification(part, project, 0));
                    pianoRoll.AttachExpressions();
                    var notesVm = model.NotesViewModel;
                    HeadlessUi.Flush();
                    // Opening the piano roll outside the main window reports binding noise; only
                    // what the button does from here on counts.
                    HeadlessUi.Errors.Clear();

                    var button = window.GetVisualDescendants().OfType<Button>()
                        .SingleOrDefault(b => b.Name == "LocalRetakeButton");
                    Assert.NotNull(button);
                    Assert.True(button!.IsEffectivelyVisible, "The local retake button is hidden");
                    Assert.Equal(ExpectedTooltip(window, "pianoroll.toggle.localretake.off"),
                        ToolTip.GetTip(button) as string);

                    // Inpainting voicebank: off -> variance -> acoustic -> off.
                    Assert.True(notesVm.LocalRetakeOff);
                    Assert.False(notesVm.LocalRetakeVariance);
                    Assert.False(notesVm.LocalRetakeAcoustic);
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.Variance, notesVm.LocalRetakeLevel);
                    Assert.True(notesVm.LocalRetakeVariance);
                    Assert.Equal((int)DiffSingerLocalRetake.Variance,
                        Preferences.Default.DiffSingerLocalRetakeLevel);
                    SaveScreenshot(window, "variance");
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.VarianceAndAcoustic, notesVm.LocalRetakeLevel);
                    Assert.True(notesVm.LocalRetakeAcoustic);
                    SaveScreenshot(window, "acoustic");
                    Assert.Equal(ExpectedTooltip(window, "pianoroll.toggle.localretake.acoustic"),
                        notesVm.LocalRetakeToolTip);
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.Off, notesVm.LocalRetakeLevel);

                    // A voicebank without inpainting: acoustic is still a distinct stop,
                    // it just behaves like variance only, which the tooltip explains.
                    notesVm.SetLocalRetakeLevel((int)DiffSingerLocalRetake.VarianceAndAcoustic);
                    project.tracks[0].Singer = new DsSinger(false);
                    document.ExecuteCmd(new LoadPartNotification(part, project, 0));
                    HeadlessUi.Flush();
                    Assert.True(notesVm.IsDiffSinger);
                    Assert.False(notesVm.InpaintSupported);
                    Assert.True(notesVm.LocalRetakeAcoustic);
                    Assert.False(notesVm.LocalRetakeVariance);
                    Assert.Equal(ExpectedTooltip(window, "pianoroll.toggle.localretake.unsupported"),
                        notesVm.LocalRetakeToolTip);
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.Off, notesVm.LocalRetakeLevel);
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.Variance, notesVm.LocalRetakeLevel);
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.VarianceAndAcoustic, notesVm.LocalRetakeLevel);
                    Assert.True(notesVm.LocalRetakeAcoustic);
                    Click(window, button);
                    Assert.Equal((int)DiffSingerLocalRetake.Off, notesVm.LocalRetakeLevel);

                    SaveScreenshot(window, "off");
                    Assert.Empty(HeadlessUi.Errors.Snapshot());
                } finally {
                    HeadlessUi.Flush();
                    window.Close();
                    Preferences.Default.DiffSingerLocalRetakeLevel = previousLevel;
                    Preferences.Default.PreRender = preRender;
                    document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                }
            });
        }
    }
}
