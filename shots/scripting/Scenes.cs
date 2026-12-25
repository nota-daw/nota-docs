// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.

using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Nota.App;
using Nota.Application;
using Nota.Application.Features;
using Nota.Application.Localization;
using Nota.Application.Samples;
using Nota.Engine;
using Nota.Application.Patches;
using Nota.Infrastructure;
using Nota.Presentation;
using Nota.Scripting;

namespace NotaDocsShots;

public sealed class Scenes
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly string _out;
    private readonly Redactor _redactor;
    private MainWindow? _main;

    public Scenes(string outDir, AppTheme theme)
    {
        _out = outDir;
        string data = Environment.GetEnvironmentVariable("NOTA_DATA_DIR")!;
        var settings = (ISettingsService)App.Services!.GetService(typeof(ISettingsService))!;
        settings.Current.SamplesFolder = Path.Combine(data, "Nota Samples");
        settings.Current.ProjectsFolder = Path.Combine(data, "Nota Projects");
        settings.Current.Theme = theme;
        settings.Current.CheckForUpdates = false;
        _redactor = new Redactor(data);
        var set = typeof(App).Assembly.GetType("Nota.App.NotaThemeService")!.GetMethod("Set")!;
        var param = set.GetParameters()[0].ParameterType;
        object arg = param == typeof(AppTheme)
            ? theme
            : Activator.CreateInstance(param, false, theme == AppTheme.Light ? "studio-light" : "studio-dark", "studio-dark", "studio-light")!;
        set.Invoke(null, new[] { arg });
    }

    public void Run(Shot shot)
    {
        switch (shot.Scene)
        {
            case "patch": Patch(shot); break;
            case "scripts": Scripts(shot); break;
            case "customeditor": CustomEditor(shot); break;
            case "devicecard": DeviceCard(shot); break;
            default: throw new ArgumentException($"Unknown scripting scene '{shot.Scene}'");
        }
    }

    private MainWindow Workspace()
    {
        if (_main is not null) return _main;
        var main = new MainWindow
        {
            DataContext = App.Services!.GetService(typeof(MainWindowViewModel)),
            Width = 1200, Height = 620,
        };
        Scale2(main);
        main.Show();
        Pump(20);
        return _main = main;
    }

    private void Scripts(Shot shot)
    {
        var main = Workspace();
        var scripts = (ScriptingService)App.Services!.GetService(typeof(ScriptingService))!;
        var item = scripts.Create("Tempo check", """
            const { bpm } = nota.get_transport();
            log("Current tempo:", bpm);
            """);
        try
        {
            Invoke(main, "ShowScripts");
            var panel = (Control)typeof(MainWindow).GetField("_scriptsPanel", Private)!.GetValue(main)!;
            Invoke(panel, "Focus", item);
            var run = (Task)panel.GetType().GetMethod("RunOrStopAsync", Private)!.Invoke(panel, null)!;
            for (int i = 0; !run.IsCompleted && i < 100; i++) Pump(1);
            if (!run.IsCompletedSuccessfully) throw new InvalidOperationException("The demo script did not finish", run.Exception);
            Save(main, shot.Id, main.FindControl<Control>("ScriptsSide"));
        }
        finally
        {
            Invoke(main, "HideScripts");
            scripts.Delete(item);
        }
    }

    private void CustomEditor(Shot shot)
    {
        Workspace();
        var custom = (CustomDevices)App.Services!.GetService(typeof(CustomDevices))!;
        var tracks = (TrackCollection)App.Services!.GetService(typeof(TrackCollection))!;
        var editing = (ICustomDeviceEditing)App.Services!.GetService(typeof(ICustomDeviceEditing))!;
        var track = tracks.AddAudio();
        track.Name = "Texture";
        int device = track.Devices.AddAudioEffectIndex(CustomDeviceKinds.Audio);
        try
        {
            var view = shot.Str("view");
            string source = view == "code" ? editing.StarterScript(device, 0) : TremoloPatch;
            var problems = editing.Apply(track.Id, device, source, false, 0);
            if (problems.Count > 0)
                throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.Text)));

            if (view == "library")
            {
                SavedDeviceLibrary(shot, track.Id, device);
                return;
            }

            var type = typeof(App).Assembly.GetType("Nota.App.CustomDevices.DeviceEditorWindow")!;
            type.GetMethod("Show", BindingFlags.Public | BindingFlags.Static)!.Invoke(null,
                new object?[] { editing, custom, tracks, track.Id, device, null, (Action)(() => { }), 0 });
            var windows = (IDictionary)type.GetField("Open", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var editor = windows.Values.Cast<Window>().Single();
            try
            {
                editor.Width = view == "code" ? 900 : 1240;
                editor.Height = view == "code" ? 480 : 670;
                Invoke(editor, "ShowView", view == "card" ? 2 : view == "patch" ? 1 : 0);
                Scale2(editor);
                Pump(20);
                if (view == "patch")
                {
                    var patch = type.GetField("_patchView", Private)!.GetValue(editor)!;
                    var board = patch.GetType().GetField("_board", Private)!.GetValue(patch)!;
                    Invoke(board, "Fit");
                    Invoke(board, "Select", "lfo");
                }
                Save(editor, shot.Id);
            }
            finally { editor.Close(); }
        }
        finally { track.Devices.RemoveAudioEffect(device); }
    }

    private void SavedDeviceLibrary(Shot shot, int trackId, int device)
    {
        var saved = (ISavedDevices)App.Services!.GetService(typeof(ISavedDevices))!;
        var item = saved.Save(trackId, device, 0) ?? throw new InvalidOperationException("The demo device was not saved");
        var browser = new BrowserView();
        var model = (BrowserViewModel)App.Services!.GetService(typeof(BrowserViewModel))!;
        var window = new Window { Content = browser, Width = 360, Height = 460 };
        try
        {
            browser.SetViewModel(model);
            Scale2(window);
            window.Show();
            Invoke(browser, "SelectTab", 1);
            var builtIn = model.Effects.First(row => row.IsGroup && row.Path == "1:BUILT-IN");
            model.ToggleSection(builtIn);
            Pump(20);
            if (!browser.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == item.Name && t.IsEffectivelyVisible))
                throw new InvalidOperationException($"The saved row '{item.Name}' did not render");
            Save(window, shot.Id);
            model.ToggleSection(builtIn);
        }
        finally
        {
            window.Close();
            saved.Delete(item.Id);
        }
    }

    /// <summary>The Patch editor (Nota specs/127 US5) on the "Alternate mute" tool patch: On bar
    /// start → bar mod 2 → If = 1 → mute or unmute a demo track. `script: true` opens Show as
    /// script; `select` picks a box by id.</summary>
    private void Patch(Shot shot)
    {
        Workspace();
        var svc = (Nota.Scripting.ScriptingService)App.Services!.GetService(typeof(Nota.Scripting.ScriptingService))!;
        foreach (var old in svc.Items.Where(i => i.Name == "Alternate mute").ToList()) svc.Delete(old);
        var tracks = (TrackCollection)App.Services!.GetService(typeof(TrackCollection))!;
        var keys = tracks.At(0) ?? tracks.AddInstrument();
        keys.Name = "Keys";
        int track = keys.Id;
        var doc = new PatchDocument("tool", "Alternate mute");
        doc.Description = "Mutes a track on every other bar";
        doc.AddBlock("event.bar", 12, 30, id: "bar");
        doc.AddBlock("logic.math", 186, 196, new System.Text.Json.Nodes.JsonObject { ["op"] = "mod", ["b"] = 2 }, "odd");
        doc.AddBlock("logic.if", 344, 30, new System.Text.Json.Nodes.JsonObject { ["op"] = "=", ["than"] = 1 }, "if");
        doc.AddBlock("value.track", 186, 340, new System.Text.Json.Nodes.JsonObject { ["value"] = track }, "trk");
        doc.AddBlock("op.set_track_mute", 524, 20, new System.Text.Json.Nodes.JsonObject { ["mute"] = true }, "on");
        doc.AddBlock("op.set_track_mute", 524, 220, new System.Text.Json.Nodes.JsonObject { ["mute"] = false }, "off");
        foreach (var (f, t) in new[] { ("bar.fired", "if.run"), ("bar.bar", "odd.a"), ("odd.out", "if.value"), ("if.yes", "on.run"), ("if.no", "off.run"), ("trk.out", "on.trackId"), ("trk.out", "off.trackId") })
            doc.AddWire(PatchWire.Parse(f, t)!);
        var item = svc.Create("Alternate mute", doc.ToJson(), Nota.Scripting.Model.ScriptKind.ToolPatch);
        var type = typeof(App).Assembly.GetTypes().First(t => t.Name == "PatchEditor");
        Func<string, string, string, Task<bool>> ask = (_, _, _) => Task.FromResult(true);
        var win = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { svc, item, ask }, null)!;
        if (shot.Bool("script")) type.GetMethod("ToggleScript", Private)!.Invoke(win, null);
        Scale2(win);
        win.Show();
        Pump(20);
        if (shot.Str("select") is string sel)
        {
            var board = type.GetField("_board", Private)!.GetValue(win)!;
            board.GetType().GetMethod("Select")!.Invoke(board, new object?[] { sel });
            Pump(5);
        }
        Save(win, shot.Id);
        win.Close();
        svc.Delete(item);
    }


    private void DeviceCard(Shot shot)
    {
        var engine = (Engine)App.Services!.GetService(typeof(Engine))!;
        var tracks = engine.Tracks;
        var factory = (IFactoryPresets)App.Services!.GetService(typeof(IFactoryPresets))!;
        var samples = (SampleProvenance)App.Services!.GetService(typeof(SampleProvenance))!;
        var kits = App.Services!.GetService(typeof(IDrumKits)) as IDrumKits;
        var catalog = App.Services!.GetService(typeof(IPluginCatalog)) as IPluginCatalog;
        var mosaic = App.Services!.GetService(typeof(IMosaicPacks)) as IMosaicPacks;

        engine.Reset();
        var data = Environment.GetEnvironmentVariable("NOTA_DATA_DIR")!;
        string synthWav = Path.Combine(data, "shot-synth.wav");
        string auxWav = Path.Combine(data, "shot-aux.wav");
        if (!File.Exists(synthWav)) WriteDemoWav(synthWav, isAux: false);
        if (!File.Exists(auxWav)) WriteDemoWav(auxWav, isAux: true);

        var track = tracks.AddAudio();
        track.Name = shot.Str("trackName") ?? "Bass";
        if (shot.Str("clip") is string clipKind)
            track.Clips.AddAudio(clipKind == "aux" ? auxWav : synthWav, 0);

        int fxKind = shot.Int("effect") ?? throw new ArgumentException("devicecard requires 'effect'");
        int deviceIndex = track.Devices.AddAudioEffectIndex(fxKind);

        if (shot.Str("sidechain") is string scKind)
        {
            var src = tracks.AddAudio();
            src.Name = shot.Str("sidechainName") ?? "Pad";
            src.Clips.AddAudio(scKind == "synth" ? synthWav : auxWav, 0);
            track.Devices.SetAudioEffectSidechainKey(deviceIndex, src.Id, SidechainKey.WholeTrack);
        }
        else if (shot.Str("midiKey") is string keyName)
        {
            var keyTrack = tracks.AddInstrument();
            keyTrack.Name = keyName;
            keyTrack.Devices.SetInstrument(6); // Nota Volt
            int midiClip = keyTrack.Clips.AddMidi(0, 16);
            var notes = new[]
            {
                new MidiNote(48, 0, 16, 0.85f), // C3
                new MidiNote(51, 0, 16, 0.80f), // D#3
                new MidiNote(55, 0, 16, 0.80f), // G3
                new MidiNote(58, 0, 16, 0.78f), // A#3
            };
            keyTrack.Clips.SetNotes(midiClip, notes);
            track.Devices.SetAudioEffectSidechainKey(deviceIndex, keyTrack.Id, SidechainKey.WholeTrack);
        }

        if (shot.Str("preset") is string preset)
        {
            // Use the card's preset action so its header shows the loaded name and modified mark.
            string name = factory.All().First(p => p.Id == preset).DisplayName;
            string warn = Nota.Application.Editing.PresetEdit.Apply(track, engine.Mixer, engine.History,
                PresetSurfaceKind.Effect, deviceIndex, preset, name,
                () => factory.ApplyInPlace(track, engine.History, samples, preset, deviceIndex));
            if (!string.IsNullOrEmpty(warn))
                throw new ArgumentException($"{warn} ({preset})");
        }
        if (shot.Str("set") is string sets)
        {
            foreach (var kv in sets.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var pv = kv.Split('=');
                int p = int.Parse(pv[0]);
                float v = float.Parse(pv[1], System.Globalization.CultureInfo.InvariantCulture);
                track.Devices.SetAudioEffectParameter(deviceIndex, p, v);
            }
        }

        var buf = new float[1024 * 2];
        engine.Transport.Seek(0);
        engine.Transport.Play();
        int nb = shot.Int("blocks") ?? 48;
        for (int k = 0; k < nb; k++) engine.RenderOffline(buf);

        var view = new DeviceChainView(tracks, factory, engine.Audio, catalog, kits, mosaic, engine.Midi, engine.Transport, engine.Mixer, engine.History, samples);
        var bg = Avalonia.Application.Current!.TryGetResource("Brush.BgApp", Avalonia.Application.Current.ActualThemeVariant, out var vBg) && vBg is ISolidColorBrush sb
            ? sb : Brushes.Black;
        var win = new Window { Width = 1100, Height = 360, Content = view, Background = bg };
        Scale2(win);
        win.Show();
        view.Show(track.Id);
        Pump(15);
        view.RefreshSynthLive();
        Pump(10);

        if (shot.Str("tab") is string tab)
        {
            foreach (var part in tab.Split('>', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                ClickText(win, part);
                view.RefreshSynthLive();
                Pump(10);
            }
        }

        int liveBlocks = shot.Int("live") ?? 0;
        for (int k = 0; k < liveBlocks; k++)
        {
            engine.RenderOffline(buf);
            view.RefreshSynthLive();
            Pump(1);
        }
        view.RefreshSynthLive();
        Pump(10);

        var chain = view.GetVisualDescendants().OfType<StackPanel>()
            .First(p => p.Orientation == Orientation.Horizontal && p.Children.Count > 0 && p.Bounds.Height > 120);
        var card = chain.Children[shot.Int("card") ?? 0];
        Save(win, shot.Id, card);
        engine.Transport.Stop();
        win.Close();
    }

    private static void ClickText(Visual win, string text)
    {
        int nth = 1, hash = text.LastIndexOf('#');
        if (hash > 0 && int.TryParse(text[(hash + 1)..], out int n) && n >= 1) { nth = n; text = text[..hash]; }
        var tb = win.GetVisualDescendants().OfType<TextBlock>().Where(x => x.Text == text && x.IsEffectivelyVisible).Skip(nth - 1).FirstOrDefault()
                 ?? throw new ArgumentException($"no '{text}' #{nth} on screen");
        if (tb.GetVisualAncestors().OfType<Button>().FirstOrDefault() is { } button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            return;
        }
        var host = (Control?)tb.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Cursor is not null) ?? tb;
        var ptr = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var mods = KeyModifiers.None;
        var props = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        host.RaiseEvent(new PointerPressedEventArgs(host, ptr, host, new Point(4, 4), 0, props, mods));
        var rel = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
        host.RaiseEvent(new PointerReleasedEventArgs(host, ptr, host, new Point(4, 4), 0, rel, mods, MouseButton.Left));
        Pump();
    }

    private static void WriteDemoWav(string path, bool isAux)
    {
        const int sr = 44100;
        const int seconds = 8;
        int frames = sr * seconds;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + frames * 4);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)2); // stereo
        bw.Write(sr);
        bw.Write(sr * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(frames * 4);

        double[] notes = isAux ? [196.0, 233.08, 293.66, 392.0] : [65.41, 130.81, 155.56, 196.0];
        var rng = new Random(isAux ? 42 : 7);
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double beat = t * 2.0;
            double sub = beat - Math.Floor(beat);
            double env = isAux
                ? Math.Exp(-sub * 7.5) * 0.65 + 0.35
                : 0.78 + 0.22 * Math.Sin(2 * Math.PI * 0.5 * t);
            double l = 0, r = 0;
            for (int k = 0; k < notes.Length; k++)
            {
                double f = notes[k] * (1.0 + 0.002 * (k - 1.5));
                for (int h = 1; h <= 10; h++)
                {
                    if (f * h > 16000) break;
                    double ph = 2 * Math.PI * f * h * t + k * 0.7;
                    double amp = 1.0 / (h * (isAux ? 0.9 : 1.05));
                    double pan = 0.5 + 0.3 * Math.Sin(k * 1.4);
                    double s = Math.Sin(ph) * amp;
                    l += s * (1.0 - pan);
                    r += s * pan;
                }
            }
            if (!isAux)
            {
                // Subtle growl grit for Color bass spectrum richness
                double n = (rng.NextDouble() * 2 - 1) * 0.04;
                l = Math.Tanh((l * 0.55 + n) * 1.4) * env * 0.65;
                r = Math.Tanh((r * 0.55 + n) * 1.4) * env * 0.65;
            }
            else
            {
                double hit = Math.Exp(-sub * 32.0) * (rng.NextDouble() * 2 - 1) * 0.18;
                l = Math.Clamp((l * 0.45 * env + hit) * 0.65, -0.95, 0.95);
                r = Math.Clamp((r * 0.45 * env + hit) * 0.65, -0.95, 0.95);
            }
            bw.Write((short)Math.Clamp(l * 32767, -32767, 32767));
            bw.Write((short)Math.Clamp(r * 32767, -32767, 32767));
        }
    }

    private void Save(Window window, string id, Control? crop = null)
    {
        _redactor.Apply(window);
        Pump();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered");
        string path = Path.Combine(_out, id + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (crop is null)
        {
            frame.Save(path, PngBitmapEncoderOptions.Default);
            return;
        }

        var origin = crop.TranslatePoint(default, window) ?? throw new InvalidOperationException("Crop is outside the window");
        var end = crop.TranslatePoint(new Point(crop.Bounds.Width, crop.Bounds.Height), window)!.Value;
        var rect = new SKRectI((int)origin.X, (int)origin.Y, (int)end.X, (int)end.Y);
        using var data = new MemoryStream();
        frame.Save(data, PngBitmapEncoderOptions.Default);
        data.Position = 0;
        using var bitmap = SKBitmap.Decode(data);
        rect.Intersect(new SKRectI(0, 0, bitmap.Width, bitmap.Height));
        using var cropped = new SKBitmap();
        if (!bitmap.ExtractSubset(cropped, rect)) throw new InvalidOperationException("Empty crop");
        using var output = File.Create(path);
        cropped.Encode(output, SKEncodedImageFormat.Png, 100);
    }

    private static void Scale2(Window win)
    {
        var content = win.Content as Control;
        win.Content = null;
        win.Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(2, 2), Child = content };
        // Double whichever dimension is fixed; SizeToContent grows the other with the content.
        if (win.SizeToContent is SizeToContent.Manual or SizeToContent.Height) win.Width *= 2;
        if (win.SizeToContent is SizeToContent.Manual or SizeToContent.Width) win.Height *= 2;
    }

    private static void Pump(int n = 10)
    {
        for (int i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
    }

    private static void Invoke(object target, string method, params object?[] args)
    {
        var m = target.GetType().GetMethods(Private | BindingFlags.Public)
            .FirstOrDefault(x => x.Name == method && x.GetParameters().Length == args.Length)
            ?? throw new MissingMethodException(target.GetType().Name, method);
        m.Invoke(target, args);
        Pump();
    }

    private const string TremoloPatch = """
        {
          "format": "nota.patch", "formatVersion": 1, "kind": "audioEffect",
          "meta": { "name": "Tremolo", "description": "" },
          "params": [
            { "id": "rate", "name": "Rate", "min": 0.1, "max": 20, "default": 4, "unit": "Hz" }
          ],
          "blocks": [
            { "id": "in", "type": "audio.in" },
            { "id": "p", "type": "param.out" },
            { "id": "lfo", "type": "formula", "inputs": ["x"], "outputs": ["out"],
              "formula": "let phase = 0\nphase = wrap(phase + x / sr, 1)\nout = 1 - 0.6 * (0.5 + 0.5 * sin(tau * phase))" },
            { "id": "g", "type": "audio.gain" },
            { "id": "out", "type": "audio.out" }
          ],
          "wires": [
            { "from": "in.out", "to": "g.in" },
            { "from": "p.rate", "to": "lfo.x" },
            { "from": "lfo.out", "to": "g.amount" },
            { "from": "g.out", "to": "out.in" }
          ],
          "layout": { "in": [20, 40], "p": [20, 165], "lfo": [245, 165], "g": [475, 55], "out": [690, 55] },
          "card": { "controls": [
            { "type": "section", "x": 8, "y": 8, "w": 176, "h": 192, "text": "LFO" },
            { "type": "knob", "x": 24, "y": 40, "param": "rate", "size": 44 }
          ] }
        }
        """;
}
