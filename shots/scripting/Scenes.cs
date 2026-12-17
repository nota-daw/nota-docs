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
using Nota.App;
using Nota.Application;
using Nota.Application.Features;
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
        FeatureFlags.Override(FeatureFlags.Scripting, true);
    }

    public void Run(Shot shot)
    {
        switch (shot.Scene)
        {
            case "patch": Patch(shot); break;
            case "scripts": Scripts(shot); break;
            case "customeditor": CustomEditor(shot); break;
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
