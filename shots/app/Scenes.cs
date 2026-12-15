using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nota.App;
using Nota.Application;
using Nota.Application.Input;
using Nota.Application.Localization;
using Nota.Infrastructure;
using Nota.Presentation;
using SkiaSharp;

namespace NotaDocsShots;

/// <summary>
/// Every scene the manifest can ask for. A scene builds a window, renders it at 2× and saves
/// the whole frame or a cropped control. Args come from the manifest entry's `args`.
///
///   device    instrument | effect | midi (kind id), preset, tab, card (index in the chain), wt1 / wt2 (a demo sample as Aurora's wavetable),
///             live (blocks played with the card open), set ("param=value,…" before the audio runs), blocks,
///             clip (a demo sample on an effect's track), sidechain + sidechainName (a demo sample on
///             a second track routed as the effect's key),
///             chainInstrument (an Instrument Rack's chain 1 instrument), trackName, window (click this text — a
///             chain device's "Open" — and shoot the device window it opens), strata (a scripted take on a Strata
///             looper; strataMute mutes its layer 1)
///   main      view (arrangement | session | modular), select (track name), clip (track name,
///             + clipIndex, audio: true for an audio clip) to open in the clip editor, with ("Track:clipIndex,…" —
///             more MIDI clips selected with it, so they open together), automation, tab (browser tab index),
///             expand (a folder in that tab) + pick (a row to select, which the preview player takes), detailHeight, element, width, height,
///             fold (the selected track's audio effects to fold into strips, by chain index, e.g. "0,2"; "i" = the instrument)
///             rows (every track row at this height in px; standard is 64)
///   palette   the command palette (⌘⇧P) over the main window: view, select (track), card (index of
///             an audio effect to select in Devices), query, down (rows to move), mods (alt | cmd | shift),
///             origin (devices: the Devices panel had the focus), crop (true: just the palette card)
///   mixer     width, height, group, fold, compact, select, routes
///             cue ("Track,Track": a pretend 4-output device with Cue on 3/4 and the click to Cue, these
///             demo tracks in Cue), mute (a demo track to mute), cueMissing (the device shrinks to 2
///             outputs after, so the Cue pair is missing)
///             update (available | downloading | ready: a newer release in the status bar, element: StatusBar)
///   prefs     id (the page id: Audio, Outputs, Inputs, MCP, Appearance, Language, Editing …; or
///             page, its index in the sidebar, for older apps), tab (a switch on the page),
///             height, cue (as mixer: Output pairs on a pretend 4-output device),
///             check (Updates: run a check against the local feed first), update (as main),
///             themes (Appearance: user themes from shots/app/themes in the themes folder, one broken),
///             scrollTo (a text on the page: scroll its page so that text sits near the top)
///   connect   the Connect phone popup, with Nota Remote switched on
///   start · about · whatsnew · export · unsaved
/// </summary>
public sealed class Scenes
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly string _out;
    private readonly AppTheme _theme;
    private readonly IAudioEngine _engine;
    private readonly FactoryPresetCatalog _presets = new();
    private readonly Demo _demo;
    private readonly Redactor _redactor;

    public Scenes(string outDir, AppTheme theme)
    {
        _out = outDir;
        _theme = theme;
        _engine = (IAudioEngine)App.Services!.GetService(typeof(IAudioEngine))!;
        var settings = (ISettingsService)App.Services!.GetService(typeof(ISettingsService))!;
        var data = Environment.GetEnvironmentVariable("NOTA_DATA_DIR")!;
        // The sample and project folders default to the real ~/Music and ~/Documents, which
        // NOTA_DATA_DIR doesn't cover — point them into the scratch folder.
        settings.Current.SamplesFolder = Path.Combine(data, "Nota Samples");
        settings.Current.ProjectsFolder = Path.Combine(data, "Nota Projects");
        settings.Current.Theme = theme;
        SetTheme(theme);
        _redactor = new Redactor(data);
        RenameDevices();
        _demo = new Demo(_engine, Path.Combine(data, "demo"));
        _demo.WriteSamples(settings.Current.SamplesFolder);

        // Self-update (#58): the shots never ask GitHub. Automatic checks are off, and a check a
        // scene runs reads a local release feed that says this very version is the latest.
        if (typeof(Settings).GetProperty("CheckForUpdates") is { } auto) auto.SetValue(settings.Current, false);
        _feed = Path.Combine(data, "release.json");
        File.WriteAllText(_feed, $"{{\"tag_name\": \"v{AppInfo.Version}\", \"html_url\": \"https://github.com/nota-daw/nota/releases\", \"assets\": []}}");
        Environment.SetEnvironmentVariable("NOTA_UPDATE_API", _feed);
    }

    private readonly string _feed;

    // Wear the theme for this pass. Before the Studio colour themes NotaThemeService.Set took
    // an AppTheme; since then it takes an AppearanceChoice — one single theme, here Studio Dark
    // or Studio Light. Reflection keeps the harness building against either.
    // The Master row's lane (specs/099): `masterLane: tempo` draws a ritardando into a jump on
    // the master Tempo lane and shows it in a taller Master row. Any other shot clears it again,
    // so the demo plays at its own tempo.
    private double? _masterRowDefault;
    private void MasterLaneScene(Shot shot, ArrangementView tl)
    {
        int master = _engine.MasterTrackId;
        for (int i = _engine.AutomationLaneCount(master) - 1; i >= 0; i--) _engine.RemoveAutomationLane(master, i);
        _masterRowDefault ??= (double)typeof(ArrangementView).GetField("_masterHeight", Private)!.GetValue(tl)!;
        void MasterRow(double h)
        {
            Invoke(tl, "SetFooterHeightsRaw", Array.Empty<int>().AsEnumerable(), true, h);
            Invoke(tl, "RelayoutFooter");
        }
        var masterVm = typeof(ArrangementView).GetField("_masterVm", Private)!.GetValue(tl)!;
        if (shot.Str("masterLane") != "tempo")
        {
            MasterRow(_masterRowDefault.Value);
            Invoke(tl, "ReloadTempo");
            Invoke(tl, "BuildTempoWarpCaches");
            typeof(ArrangementView).GetMethod("SetAutoTarget", Private)!.Invoke(tl, new object[] { masterVm, AutomationTarget.Volume, -1, -1 });
            return;
        }
        double bpm = _engine.Bpm;
        int lane = _engine.AddAutomationLane(master, AutomationTarget.Tempo, -1, -1);
        _engine.SetAutomationPoints(master, lane, new[]
        {
            new AutomationPoint(0, (float)bpm, 0), new AutomationPoint(16, (float)bpm, -0.6f),
            new AutomationPoint(32, (float)(bpm - 24), 0), new AutomationPoint(32, (float)(bpm + 10), 0),
        });
        typeof(ArrangementView).GetMethod("SetAutoTarget", Private)!.Invoke(tl, new object[] { masterVm, AutomationTarget.Tempo, -1, -1 });
        Invoke(tl, "ReloadTempo");            // the time axis follows the drawn tempo
        Invoke(tl, "BuildTempoWarpCaches");
        MasterRow(150);
        Pump(10);
    }

    private static void SetTheme(AppTheme theme)
    {
        var set = typeof(App).Assembly.GetType("Nota.App.NotaThemeService")!.GetMethod("Set")!;
        var param = set.GetParameters()[0].ParameterType;
        object arg = param == typeof(AppTheme)
            ? theme
            : Activator.CreateInstance(param, false, theme == AppTheme.Light ? "studio-light" : "studio-dark", "studio-dark", "studio-light")!;
        set.Invoke(null, new[] { arg });
    }

    public void Run(Shot shot)
    {
        // Session grid orientation (Nota specs/108): `sessionGrid: "across"` turns the grid for
        // one shot; every other shot sees the default, so a turned shot never leaks into the next.
        if (App.Services!.GetService(typeof(ISettingsService)) is ISettingsService gridSettings)
        {
            string grid = shot.Str("sessionGrid") ?? "down";
            if (gridSettings.Current.SessionGrid != grid) { gridSettings.Current.SessionGrid = grid; gridSettings.Save(); Pump(5); }
        }
        switch (shot.Scene)
        {
            case "device": Device(shot); break;
            case "main": Main(shot); break;
            case "palette": Palette(shot); break;
            case "assistant": Assistant(shot); break;
            case "mixer": Mixer(shot); break;
            case "prefs": Prefs(shot); break;
            case "start": Start(shot); break;
            case "about": Simple(shot, new AboutWindow()); break;
            case "patch": Patch(shot); break;
            case "whatsnew": WhatsNew(shot); break;
            case "export": Simple(shot, new ExportWindow(128, 32, 124)); break;
            case "connect": Connect(shot); break;
            case "controllersetup": ControllerSetup(shot); break;
            case "controllermapping": ControllerMapping(shot); break;
            case "unsaved":
                // The texts the app shows when quitting with unsaved edits (MainWindow.Recovery.cs).
                Simple(shot, new SaveChangesWindow(Loc.T("main.recovery.unsaved_changes"),
                    Loc.T("main.recovery.do_you_really_want_to"), "Night Drive",
                    Loc.F("main.recovery.unsaved_changes_n", "12\u2009min")));
                break;
            default: throw new ArgumentException($"unknown scene '{shot.Scene}'");
        }
    }

    // ── scenes ─────────────────────────────────────────────────────────────────────────

    private void Device(Shot shot)
    {
        _engine.Reset();
        int track;
        int deviceIndex = -1;
        if (shot.Int("effect") is int fx)
        {
            track = _engine.AddAudioTrack();
            if (shot.Str("clip") is string clip) _engine.AddAudioClip(track, _demo.Sample(clip), 0);
            deviceIndex = _engine.AddBuiltinDevice(track, fx);
            // A keyed effect (a vocoder's modulator, a compressor's key): another track with a sample.
            if (shot.Str("sidechain") is string key)
            {
                int src = _engine.AddAudioTrack();
                _engine.AddAudioClip(src, _demo.Sample(key), 0);
                _engine.SetTrackName(src, shot.Str("sidechainName") ?? "Lead vox");
                _engine.SetDeviceSidechainSource(track, deviceIndex, src);
            }
        }
        else if (shot.Int("instrument") == 4)
        {
            // Drum Rack: loaded with a factory kit (or the kit named in `kit`) so the pads are filled.
            var kits = Kits;
            var kit = shot.Str("kit") ?? kits.All()[0].Id;
            track = kits.CreateTrack(_engine, kit, out _);
            if (track <= 0) throw new InvalidOperationException($"drum kit '{kit}' did not load");
        }
        else if (shot.Int("instrument") == 3)
        {
            track = _engine.AddInstrumentRackTrack();
            if (shot.Int("chainInstrument") is int ck && _engine.RackAddChain(track, ck) < 0)   // a new rack has no chains
                throw new InvalidOperationException($"chain instrument {ck} did not load");
            if (shot.Str("trackName") is string tn) _engine.SetTrackName(track, tn);
        }
        else
        {
            track = _engine.AddInstrumentTrack();
            int kind = shot.Int("instrument") ?? 0;
            _engine.SetTrackBuiltinInstrument(track, kind);
            if (kind == 1)
            {
                _engine.SetTrackSamplerSample(track, _demo.Sample("pad"), 60);
                if (shot.Bool("samplerSlice") && _engine.TryGetSamplerInfo(track, out var sampler) &&
                    _engine.TryGetSampleInfo(sampler.SampleId, out var source))
                {
                    var program = SamplerSliceProgram.Default with
                    {
                        Enabled = true,
                        Playback = SamplerPlayback.Sync,
                        Bpm = 120,
                        Cuts = Enumerable.Range(1, 8).Select(i => new SamplerCut(i * source.Frames / 9, i % 3 == 0)).ToArray(),
                    };
                    _engine.SetInstrumentStateUndoable(track, program.Encode());
                }
            }
            if (kind == 10) _engine.SetTrackGrainSample(track, _demo.Sample("pad"), 60);
            if (shot.Int("midi") is int midi) deviceIndex = _engine.AddMidiEffect(track, midi);
        }
        // `rack: demo` fills a rack with chains, zones, devices and macros (frames 1a–1f of the
        // "Nota Racks" design), so its card shows what the rack does.
        if (shot.Str("rack") == "demo") FurnishRack(track, deviceIndex, shot.Int("instrument") == 3 ? 3 : shot.Int("effect") ?? shot.Int("midi") ?? -1);
        if (shot.Str("preset") is string preset)
        {
            // An effect preset loads onto its device, an instrument preset onto the track's
            // instrument (index -1); a MIDI-effect preset adds its device.
            var result = shot.Int("midi") is null
                ? _presets.ApplyInPlace(_engine, preset, track, deviceIndex)
                : _presets.Apply(_engine, preset, track);
            if (!string.IsNullOrEmpty(result) && result.StartsWith("Unknown")) throw new ArgumentException($"{result} ({preset})");
            // A Nota Mosaic preset carries its multisample; load it the way PresetService does and
            // wait for the samples, so the zone map has something to draw.
            if (_presets.Document(preset) is { MosaicSource.Length: > 0 } mdoc
                && Nota.Infrastructure.Mosaic.MosaicSourceLibrary.Program(mdoc.MosaicSource) is { } prog)
            {
                prog.Name = mdoc.DisplayName.Length > 0 ? mdoc.DisplayName : prog.Name;
                _engine.MosaicSetProgram(track, prog.Serialize());
                for (int w = 0; w < 400; w++)
                {
                    if (_engine.TryGetMosaicStatus(track, out var st) && st.FilesTotal > 0 && st.FilesDone >= st.FilesTotal) break;
                    Thread.Sleep(50);
                }
            }
        }
        // `wt1` / `wt2`: a demo sample imported as Aurora Osc 1 / Osc 2's wavetable (nota
        // specs/053). Called by reflection so the harness still builds against an app without it.
        foreach (var (key, osc) in new[] { ("wt1", 0), ("wt2", 1) })
            if (shot.Str(key) is string wt)
            {
                var et = _engine.GetType();
                var build = et.GetMethod("AuroraTableBuild") ?? throw new InvalidOperationException("this Nota has no wavetable import");
                var a = new object?[] { _demo.Sample(wt), null };
                if ((int)build.Invoke(_engine, a)! != 0) throw new InvalidOperationException($"wavetable '{wt}' did not build");
                et.GetMethod("AuroraSetTable")!.Invoke(_engine, new object[] { track, osc, a[1]!, false });
                et.GetMethod("AuroraTableFree")!.Invoke(_engine, new[] { a[1]! });
            }
        // A little audio through the device so meters, spectra and envelopes have something to draw.
        _engine.Play();
        var buf = new float[1024 * 2];
        // `set`: "param=value,…" normalised device params before the audio runs.
        if (shot.Str("set") is string sets)
            foreach (var kv in sets.Split(','))
            {
                var pv = kv.Split('=');
                _engine.DeviceSetParam(track, deviceIndex, int.Parse(pv[0]), float.Parse(pv[1], System.Globalization.CultureInfo.InvariantCulture));
            }
        for (int k = 0, nb = shot.Int("blocks") ?? 40; k < nb; k++) _engine.RenderOffline(buf, 1024);
        _engine.StopTransport();
        // `strata`: a take on a looper (Quantize Off while it records) — two bars on the first
        // pass, a full overdub, then halfway through a third pass, so one layer is still recording.
        // `strataMute` mutes layer 1; layer 2 sits at −3.5 dB.
        if (shot.Str("strata") is not null)
        {
            void Blocks(int n) { for (int k = 0; k < n; k++) _engine.RenderOffline(buf, 1024); }
            // Strata applies a command at its next step (the first pass waits for the song's bar),
            // so render until the looper's scope shows no command pending (S_Pending in the card).
            var sc = new float[64];
            void Settle()
            {
                for (int k = 0; k < 400; k++)
                {
                    int n = _engine.DeviceScope(track, deviceIndex, sc, sc.Length);
                    if (n > 33 && sc[33] < 0) return;
                    _engine.RenderOffline(buf, 1024);
                }
                throw new InvalidOperationException("Strata never applied the command");
            }
            _engine.DeviceSetParam(track, deviceIndex, 3, 0f);
            _engine.Seek(0); _engine.Play();
            _engine.DeviceAction(track, deviceIndex, 0, 0, 0); Settle(); Blocks(160);   // Record: the first pass, just short of two bars
            _engine.DeviceAction(track, deviceIndex, 2, 0, 0); Settle(); Blocks(2);   // Play: close the loop (at the song's next bar)
            _engine.Seek(0); _engine.DeviceAction(track, deviceIndex, 1, 0, 0); Settle(); Blocks(174);   // Overdub: layer 2
            _engine.Seek(0); _engine.DeviceAction(track, deviceIndex, 1, 0, 0); Settle(); Blocks(80);    // Overdub: layer 3, half way
            if (shot.Str("strataMute") is not null) _engine.DeviceAction(track, deviceIndex, 6, 0, 1f);
            _engine.DeviceAction(track, deviceIndex, 7, 1, -3.5f);
            _engine.DeviceSetParam(track, deviceIndex, 3, 1f);
            Blocks(4);
        }

        var view = new DeviceChainView(_engine, _presets, null, Kits);
        // An instrument preset names itself in the card's picker, as when the app applies it.
        if (shot.Str("preset") is string ip && deviceIndex < 0 && _presets.Document(ip) is { } idoc)
        {
            var remember = typeof(DeviceChainView).GetMethod("RememberPreset", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var instrumentChain = Enum.Parse(remember.GetParameters()[1].ParameterType, "Instrument");
            remember.Invoke(view, new object[] { track, instrumentChain, -1, idoc.DisplayName, ip });
        }
        var win = Host(view, 1100, 360);
        win.Show();
        view.Show(track);
        Pump();
        view.RefreshSynthLive();
        Pump();
        // `tab` clicks one control by its text, or a chain of them: "L>Filter". When the text shows
        // more than once, "Mod#2" picks the second (in the window's visual order).
        if (shot.Str("tab") is string tab)
            foreach (var part in tab.Split('>', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                ClickText(win, part);
                view.RefreshSynthLive();
                Pump();
            }
        view.RefreshSynthLive();
        Pump();
        // `live`: keep the song playing with the card open, so views that read audio while they
        // are shown (Lens) have something to draw; the transport stops after the shot.
        bool live = shot.Int("live") is int lv && lv > 0;
        if (live)
        {
            _engine.Play();
            for (int k = 0; k < shot.Int("live"); k++) { _engine.RenderOffline(buf, 1024); view.RefreshSynthLive(); Pump(1); }
        }
        if (shot.Str("window") is string open)
        {
            // Pop a device out (a rack chain's GUI button) and shoot its device window.
            ClickText(win, open);
            Pump(20);
            var dw = win.OwnedWindows.LastOrDefault() ?? throw new InvalidOperationException($"'{open}' opened no window");
            Scale2(dw);
            Pump(20);
            Save(dw, shot.Id);
            dw.Close();
            win.Close();
            return;
        }
        var chain = view.GetVisualDescendants().OfType<StackPanel>().First(p => p.Orientation == Orientation.Horizontal && p.Children.Count > 0 && p.Bounds.Height > 200);
        var card = chain.Children[shot.Int("card") ?? 0];
        Save(win, shot.Id, card);
        if (live) _engine.StopTransport();
        win.Close();
    }

    private void FurnishRack(int t, int di, int kind)
    {
        var e = _engine;
        switch (kind)
        {
            case 3: // Instrument Rack: three layers with zones, an Arp in front of the Volt
            {
                while (e.RackChainCount(t) > 0) e.RackRemoveChain(t, 0);
                int a = e.RackAddChain(t, 6), b = e.RackAddChain(t, 14), c = e.RackAddChain(t, 16);
                e.RackSetChainZone(t, a, 0, 70, 0, 127);
                e.RackSetChainZone(t, b, 58, 127, 0, 127);
                e.RackSetChainZone(t, c, 36, 84, 96, 127);
                e.RackAddChainDevice(t, a, 25);
                e.RackAddChainDevice(t, c, 2);
                e.RackChainMidiAdd(t, a, 0); // an Arp in front of the Volt (#329)
                e.RackSetMacroName(t, 0, "Bright"); e.RackMacroSet(t, 0, 0.6f);
                e.RackSetMacroName(t, 1, "Space"); e.RackMacroSet(t, 1, 0.35f);
                e.RackSetMacroName(t, 2, "Attack"); e.RackMacroSet(t, 2, 0.1f);
                e.RackAddMacroMapping(t, 0, a, -1, 16, 0.3f, 0.9f);
                int m1 = e.RackAddMacroMapping(t, 0, b, -1, 40, 0.2f, 0.8f);
                e.RackSetMappingCurve(t, m1, 2);
                e.RackAddMacroMapping(t, 1, c, 0, 0, 0.2f, 0.8f);
                e.RackAddMacroMapping(t, 2, a, -1, 36, 0f, 0.7f);
                e.RackSetGlide(t, 0.3f);
                break;
            }
            case 5: // Audio Effect Rack in Select mode
            {
                while (e.RackDevChainCount(t, di) > 0) e.RackDevRemoveChain(t, di, 0);
                int x = e.RackDevAddChain(t, di, -1), y = e.RackDevAddChain(t, di, -1);
                e.RackDevAddChainDevice(t, di, x, 6); e.RackDevAddChainDevice(t, di, x, 1);
                e.RackDevAddChainDevice(t, di, y, 2); e.RackDevAddChainDevice(t, di, y, 16);
                e.RackDevSetChainZone(t, di, x, 0, 63); e.RackDevSetChainZone(t, di, y, 48, 127);
                e.RackDevSetMode(t, di, 2); e.RackDevSetChainSelect(t, di, 0.24f);
                e.RackDevSetMacroName(t, di, 0, "Drive"); e.RackDevMacroSet(t, di, 0, 0.45f);
                e.RackDevAddMacroMapping(t, di, 0, x, 0, 1, 0f, 10f);
                break;
            }
            case 6: // MIDI Effect Rack: an arp above C3, chords below, accents on hard hits
            {
                e.MidiRackAddChain(t, di); e.MidiRackAddChain(t, di);
                e.MidiRackSetChainName(t, di, 0, "Arp lead"); e.MidiRackSetChainName(t, di, 1, "Chords"); e.MidiRackSetChainName(t, di, 2, "Accents");
                e.MidiRackSetChainZone(t, di, 0, 60, 127, 0, 127); e.MidiRackSetChainZone(t, di, 1, 0, 59, 0, 127); e.MidiRackSetChainZone(t, di, 2, 36, 96, 110, 127);
                e.MidiRackChainDeviceAdd(t, di, 0, 0); e.MidiRackChainDeviceAdd(t, di, 0, 2);
                e.MidiRackChainDeviceAdd(t, di, 1, 1); e.MidiRackChainDeviceAdd(t, di, 1, 4);
                e.MidiRackChainDeviceAdd(t, di, 2, 5);
                e.MidiRackSetChainTranspose(t, di, 2, 12);
                e.MidiRackSetChainSelect(t, di, 0, 0, 63); e.MidiRackSetChainSelect(t, di, 1, 64, 127);
                e.MidiRackSetMacroName(t, di, 0, "Rate"); e.MidiRackMacroSet(t, di, 0, 0.5f); e.MidiRackAddMacroMapping(t, di, 0, 0, 0, 0, 0f, 3f);
                e.MidiRackSetMacroName(t, di, 1, "Strum"); e.MidiRackMacroSet(t, di, 1, 0.2f); e.MidiRackAddMacroMapping(t, di, 1, 1, 0, 6, 0f, 200f);
                break;
            }
        }
    }

    private static IDrumKits Kits => (IDrumKits)App.Services!.GetService(typeof(IDrumKits))!;

    private MainWindow? _main;

    private MainWindow MainWindow(Shot shot)
    {
        if (_main == null)
        {
            _engine.Reset();
            var mw = new MainWindow();
            mw.DataContext = App.Services!.GetService(typeof(MainWindowViewModel));
            _main = mw;
            mw.Show();
            Pump(20);
            // The launch workspace starts from the default project template (instrument, audio,
            // Reverb and Delay returns); the demo song is built on an empty engine instead.
            _engine.Reset();
            // Name the project, as if it had been saved; headless also draws the NativeMenu inside
            // the window (on macOS it lives in the system menu bar), so hide that strip.
            var bundle = Path.Combine(_demo.Folder, "Night Drive.nota");
            if (Directory.Exists(bundle)) Directory.Delete(bundle, recursive: true);
            typeof(MainWindow).GetField("_projectPath", Private)!.SetValue(mw, bundle);
            var vm = (MainWindowViewModel)mw.DataContext!;
            _demo.Build(
                save: note =>
                {
                    mw.FindControl<ArrangementView>("Timeline")!.Refresh();
                    Pump(5);
                    var task = (Task<bool>)typeof(MainWindow).GetMethod("DoSaveAsync", Private)!.Invoke(mw, new object?[] { false, note })!;
                    while (!task.IsCompleted) Pump(2);
                    if (!task.Result) throw new InvalidOperationException("demo save failed: " + vm.StatusText);
                },
                tempo: bpm => { vm.Transport.Bpm = (decimal)bpm; Pump(2); });
            foreach (var bar in mw.GetVisualDescendants().OfType<NativeMenuBar>()) bar.IsVisible = false;
            mw.FindControl<ArrangementView>("Timeline")!.Refresh();
            Pump(20);
            Scale2(mw);
        }
        var w = shot.Int("width") ?? 1440;
        var h = shot.Int("height") ?? 900;
        _main.Width = w * 2;
        _main.Height = h * 2;
        Pump(10);
        return _main;
    }

    private void Main(Shot shot)
    {
        var mw = MainWindow(shot);
        if (shot.Bool("dspMonitor"))
        {
            Invoke(mw, "OpenDspMonitor");
            var monitor = mw.OwnedWindows.Single(w => w.GetType().Name == "DspMonitor");
            try
            {
                Scale2(monitor);
                Pump(90);
                Save(monitor, shot.Id);
            }
            finally { monitor.Close(); }
            return;
        }
        ConnectControllers(shot);
        var view = shot.Str("view") ?? "arrangement";
        Invoke(mw, view switch { "session" => "OnShowSession", "modular" => "OnShowModular", _ => "OnShowArrangement" }, null, new RoutedEventArgs());
        if (shot.Str("select") is string name)
        {
            int id = _demo.Track(name);
            Invoke(mw, "OnTrackSelected", id);
            if (view == "modular") Invoke(mw, "OnCloseDetail", null, new RoutedEventArgs());
            else Invoke(mw, "ShowDevices", id, true);
            if (shot.Str("fold") is string fold) Fold(mw, id, fold, true);
        }
        else Invoke(mw, "OnCloseDetail", null, new RoutedEventArgs());
        // Modular's Global scope: the whole project's routing instead of one track's chain.
        if (view == "modular" && shot.Bool("global"))
        {
            var modular = (ModularView)typeof(MainWindow).GetField("_modular", Private)!.GetValue(mw)!;
            modular.ShowGlobal();
            Pump(30);
        }
        if (shot.Str("controllers") is not null) { TickControllers(); Pump(20); TickControllers(); }   // the knob markers follow the device just shown
        if (shot.Str("clip") is string clipTrack)
        {
            // Open a clip of a demo track in the clip editor, as a double-click on it would.
            var timeline = mw.FindControl<ArrangementView>("Timeline")!;
            if (shot.Str("with") is string with)
            {
                // Several MIDI clips selected: the double-click opens them all (multi-clip editor).
                var together = new List<(int, int)> { (_demo.Track(clipTrack), shot.Int("clipIndex") ?? 0) };
                foreach (var part in with.Split(','))
                {
                    var tc = part.Split(':');
                    together.Add((_demo.Track(tc[0].Trim()), tc.Length > 1 ? int.Parse(tc[1]) : 0));
                }
                Invoke(timeline, "SetSelection", together.ToArray().AsEnumerable());
            }
            Invoke(timeline, "OnClipDoubleClicked", _demo.Track(clipTrack), shot.Int("clipIndex") ?? 0, !shot.Bool("audio"));
        }
        // The clip's Pattern tab (the step sequencer, specs/123) instead of its piano roll.
        if (shot.Bool("pattern"))
        {
            var patTl = mw.FindControl<ArrangementView>("Timeline")!;
            if (shot.Str("clip") is string pt) Invoke(patTl, "Select", _demo.Track(pt), shot.Int("clipIndex") ?? 0, false, true);   // the tab steps the selected clip
            Invoke(mw, "OnDetailPattern", null, new RoutedEventArgs());
            Pump(20);
            // A scale on the Pattern rows ("root:mode", e.g. "9:1" = A natural minor) folds the rest away.
            if (shot.Str("patternScale") is string ps && mw.FindControl<ContentControl>("DetailBody")?.Content is { } pv)
            {
                var rm = ps.Split(':');
                var scale = Activator.CreateInstance(Type.GetType("Nota.Presentation.Pattern.PatternScale, Nota.Presentation")!, int.Parse(rm[0]), int.Parse(rm[1]));
                pv.GetType().GetMethod("SetScale", Private)!.Invoke(pv, new[] { scale });
                Pump(20);
            }
        }
        // Automation lanes on or off, as the transport's automation button sets them.
        if (mw.FindControl<ToggleButton>("AutomationToggle") is { } autoBtn)
        {
            autoBtn.IsChecked = shot.Bool("automation");
            mw.FindControl<ArrangementView>("Timeline")!.AutomationMode = shot.Bool("automation");
        }
        MasterLaneScene(shot, mw.FindControl<ArrangementView>("Timeline")!);
        if (shot.Int("detailHeight") is int dh && mw.FindControl<Grid>("BodyGrid") is { } body)
            body.RowDefinitions[2].Height = new GridLength(dh);
        // The browser tab sticks between shots, so always set it (Instruments by default).
        var browser = mw.FindControl<BrowserView>("Browser")!;
        typeof(BrowserView).GetMethod("SelectTab", Private)!.Invoke(browser, new object[] { shot.Int("tab") ?? 0 });
        var bvm = (BrowserViewModel)typeof(BrowserView).GetField("_vm", Private)!.GetValue(browser)!;
        var files = FilesScene(shot, browser, bvm);
        if (shot.Str("pick") is string pick)
        {
            // Open a folder (`expand`) and select a row in it, as a click would: the preview
            // player below the list takes the row.
            var list = ((ListBox[])typeof(BrowserView).GetField("_pages", Private)!.GetValue(browser)!)[shot.Int("tab") ?? 0];
            BrowserItem? Row(string name) => (list.ItemsSource as System.Collections.IEnumerable)?.OfType<BrowserItem>().FirstOrDefault(r => r.Name == name);
            // Folders stay open between shots: open it only when the row isn't showing yet.
            if (shot.Str("expand") is string folder && Row(pick) is null)
            {
                var vm = (BrowserViewModel)typeof(BrowserView).GetField("_vm", Private)!.GetValue(browser)!;
                vm.ToggleExpand(Row(folder) ?? throw new ArgumentException($"no folder '{folder}'"));
                Pump(10);
            }
            list.SelectedItem = Row(pick) ?? throw new ArgumentException($"no row '{pick}'");
            Pump(30);
        }
        // Zoom: fit the whole song, or the app's default (28 px a beat from bar 1) — the view
        // keeps its zoom between shots otherwise.
        var tl = mw.FindControl<ArrangementView>("Timeline")!;
        // Every track row at this height (e.g. 96: a standard row tall enough for its sends).
        if (shot.Int("rows") is int rows) Invoke(tl, "SetAllTrackHeights", (double)rows);
        if (shot.Bool("fit")) Invoke(tl, "ZoomToFitProject");
        else Invoke(tl, "ApplyOverviewView", 28.0, 0.0);
        Pump(20);
        if (shot.Str("update") is string stage) FakeUpdate(stage);
        else HideUpdate();
        var undoMeters = MeterScene(shot, tl);
        var popover = PopoverScene(shot, mw, tl);
        var element = shot.Str("element") is string el ? mw.FindControl<Control>(el) ?? throw new ArgumentException($"no control '{el}'") : null;
        if (popover is { } pop) SavePopover(mw, shot.Id, pop.Anchor, pop.Popup);
        else Save(mw, shot.Id, element);
        if (popover is { } open) { open.Popup.IsOpen = false; Pump(5); }
        undoMeters?.Invoke();
        files?.Invoke();   // the Files tab back to one folder, the tree, nothing marked
        // The demo song is shared by every shot: back to standard rows, open the folded cards again.
        if (shot.Int("rows") is not null) Invoke(tl, "SetAllTrackHeights", 64.0);
        if (shot.Str("select") is string sel && shot.Str("fold") is string unfold) Fold(mw, _demo.Track(sel), unfold, false);
    }

    // The Files and Projects tabs (spec 092): `places: true` adds a second sample folder
    // ("Splice Packs"), `browse: "<folder under Nota Samples>"` switches Files to the browse
    // view there, `locate: "<file under Nota Samples>"` marks that file as the selected clip's,
    // `projects: true` fills the projects folder with three saved projects. Returns what puts
    // the shared state back after the shot.
    private Action? FilesScene(Shot shot, BrowserView browser, BrowserViewModel vm)
    {
        var settings = (ISettingsService)App.Services!.GetService(typeof(ISettingsService))!;
        var samples = settings.ResolvedSamplesFolder();
        var undo = new List<Action>();
        void Mode(bool on) => typeof(BrowserView).GetMethod("SetBrowseMode", Private)!.Invoke(browser, new object[] { on });
        // The tree is walked in the background: wait for the whole of it.
        void Rebuild()
        {
            // Let the rebuilds a folder change posts start first; ours, the last, wins.
            for (int i = 0; i < 10; i++) Pump(5);
            var t = vm.RebuildSamplesAsync();
            while (!t.IsCompleted) Pump(2);
            Pump(10);
        }
        if (shot.Bool("places"))
        {
            var data = Environment.GetEnvironmentVariable("NOTA_DATA_DIR")!;
            var splice = Path.Combine(data, "Splice Packs");
            Directory.CreateDirectory(Path.Combine(splice, "Vocals"));
            foreach (var (sub, file, src) in new[] { ("Vocals", "Vox chop 90 bpm.wav", "pad"), ("", "Riser.wav", "chords") })
            {
                var dst = Path.Combine(splice, sub, file);
                if (!File.Exists(dst)) File.Copy(_demo.Sample(src), dst);
            }
            settings.AddSampleFolder(splice);
            settings.RenameSampleFolder(settings.ResolvedSampleFolders().Count - 1, "Splice");
            Rebuild();
            foreach (var root in vm.Samples.Where(r => r.PlaceIndex >= 0).ToList()) vm.ToggleExpand(root);
            for (int i = 0; i < 20; i++) Pump(5);
            // Headless, the list only lays out when asked: walk it to its last row and back so
            // every row is realised before the capture.
            var list = ((ListBox[])typeof(BrowserView).GetField("_pages", Private)!.GetValue(browser)!)[3];
            if (vm.Samples.Count > 0)
            {
                list.ScrollIntoView(vm.Samples[^1]); browser.UpdateLayout(); Pump(5);
                list.ScrollIntoView(vm.Samples[0]); browser.UpdateLayout(); Pump(5);
            }
            undo.Add(() =>
            {
                var all = settings.ResolvedSampleFolders();
                for (int i = all.Count - 1; i > 0; i--) settings.RemoveSampleFolder(i);
                Rebuild();
            });
        }
        if (shot.Str("browse") is string rel)
        {
            var dir = Path.Combine(samples, rel);
            // A folder with every kind of file: the ones Nota can't add show faded.
            File.WriteAllText(Path.Combine(dir, "Read me.txt"), "Pack notes.\n");
            File.WriteAllBytes(Path.Combine(dir, "Cover.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47 }.Concat(new byte[96_000]).ToArray());
            File.WriteAllBytes(Path.Combine(dir, "Groove.mid"), new byte[] { 0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 6, 0, 0, 0, 1, 0, 0x60, 0x4D, 0x54, 0x72, 0x6B, 0, 0, 0, 4, 0, 0xFF, 0x2F, 0 });
            Mode(true);
            vm.BrowseTo(dir);
            for (int i = 0; i < 20; i++) Pump(5);
            undo.Add(() =>
            {
                Mode(false);
                foreach (var f in new[] { "Read me.txt", "Cover.png", "Groove.mid" }) File.Delete(Path.Combine(dir, f));
                Rebuild();
            });
        }
        if (shot.Str("locate") is string loc)
        {
            vm.SetLocatedPath(Path.Combine(samples, loc));
            Pump(10);
            undo.Add(() => vm.SetLocatedPath(null));
        }
        if (shot.Bool("projects"))
        {
            var root = settings.ResolvedProjectsFolder();
            var now = DateTime.Now;
            foreach (var (name, bpm, key, tracks, beats, ago) in new[]
            {
                ("Night Drive", 120.0, "Am", 7, 128.0, 0.2), ("Sketch 14", 90.0, (string?)null, 4, 64.0, 26.0), ("Remix final", 128.0, "F#m", 23, 388.0, 75.0),
            })
            {
                var b = Path.Combine(root, name + ".nota");
                Directory.CreateDirectory(b);
                var tr = string.Join(",", Enumerable.Range(0, tracks).Select(i => i == 0
                    ? $"{{\"type\":1,\"midiClips\":[{{\"startBeat\":0,\"lengthBeats\":{beats}}}]}}" : "{\"type\":1}"));
                var keyJson = key is null ? "" : $",\"key\":\"{key}\"";
                var manifest = Path.Combine(b, "project.json");
                File.WriteAllText(manifest, $"{{\"transport\":{{\"bpm\":{bpm}{keyJson}}},\"tracks\":[{tr}]}}");
                File.SetLastWriteTime(manifest, now.AddHours(-ago));
            }
            vm.OpenProjectPath = Path.Combine(root, "Night Drive.nota");
            vm.RebuildProjects();
            vm.ProjectSummariesTask.Wait(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 20; i++) Pump(5);
            undo.Add(() => vm.OpenProjectPath = null);
        }
        return undo.Count == 0 ? null : () => { foreach (var u in undo) u(); Pump(10); };
    }

    // Fold (or unfold) devices on a track and redraw its chain. Through reflection, so the
    // harness still builds against an app from before device folding (specs/021).
    private void Fold(MainWindow mw, int trackId, string which, bool folded)
    {
        var set = typeof(IAudioEngine).GetMethod("SetDeviceFolded") ?? throw new ArgumentException("this app can't fold devices");
        foreach (var part in which.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            set.Invoke(_engine, new object[] { trackId, part == "i" ? -1 : int.Parse(part), folded });
        if (folded) Invoke(mw, "ShowDevices", trackId, true);
    }

    private void Palette(Shot shot)
    {
        var mw = MainWindow(shot);
        var view = shot.Str("view") ?? "arrangement";
        Invoke(mw, view switch { "session" => "OnShowSession", "modular" => "OnShowModular", _ => "OnShowArrangement" }, null, new RoutedEventArgs());
        var tl = mw.FindControl<ArrangementView>("Timeline")!;
        Invoke(tl, "ApplyOverviewView", 28.0, 0.0);
        if (shot.Str("select") is string name)
        {
            int id = _demo.Track(name);
            Invoke(mw, "OnTrackSelected", id);
            if (view != "modular") Invoke(mw, "ShowDevices", id, true);
            var chain = (DeviceChainView)typeof(MainWindow).GetField("_deviceChain", Private)!.GetValue(mw)!;
            if (shot.Int("card") is int card)
            {
                var kindType = typeof(DeviceChainView).GetNestedType("ChainKind", BindingFlags.NonPublic)!;
                Invoke(chain, "SelectDevice", Enum.Parse(kindType, "Effect"), card, KeyModifiers.None);
            }
            typeof(MainWindow).GetField("_detailWasLastFocused", Private)!.SetValue(mw, shot.Str("origin") == "devices");
        }
        else Invoke(mw, "OnCloseDetail", null, new RoutedEventArgs());
        Pump(10);
        Invoke(mw, "TogglePalette", new object?[] { null });
        Pump(10);
        var palette = (Control)typeof(MainWindow).GetField("_palette", Private)!.GetValue(mw)!;
        var box = palette.GetVisualDescendants().OfType<TextBox>().First();
        box.Text = shot.Str("query") ?? "";
        Pump(10);
        for (int i = 0; i < (shot.Int("down") ?? 0); i++)
        {
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, Source = box });
            Pump(2);
        }
        if (shot.Str("mods") is string mods)
        {
            var m = mods switch { "alt" => KeyModifiers.Alt, "shift" => KeyModifiers.Shift, _ => KeyModifiers.Meta };
            var key = mods switch { "alt" => Key.LeftAlt, "shift" => Key.LeftShift, _ => Key.LWin };
            palette.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = m, Source = box });
        }
        Pump(20);
        Control? crop = null;
        if (shot.Bool("crop")) crop = palette.GetVisualDescendants().OfType<Border>().First(b => b.Width == 640);
        Save(mw, shot.Id, crop);
        Invoke(mw, "TogglePalette", new object?[] { null });
        Pump(5);
    }

    // The Assistant panel (nota#606, specs/098): args query (asked in the panel), select (a demo
    // track), showme (start a Show me of the reply; its first step is shown), section (part of the
    // id of the section whose Show me to start), crop
    // (true: just the panel). The panel is closed and cleared again afterwards.
    private void Assistant(Shot shot)
    {
        var mw = MainWindow(shot);
        Invoke(mw, "OnShowArrangement", null, new RoutedEventArgs());
        if (shot.Str("select") is string name)
        {
            int id = _demo.Track(name);
            Invoke(mw, "OnTrackSelected", id);
        }
        else Invoke(mw, "OnCloseDetail", null, new RoutedEventArgs());
        Invoke(mw, "ShowAssistant", true);
        Pump(10);
        var view = typeof(MainWindow).GetField("_assistant", Private)!.GetValue(mw)!;
        var conv = (Nota.Application.Assistant.Conversation)view.GetType().GetProperty("Conversation")!.GetValue(view)!;
        if (shot.Str("query") is string q)
        {
            view.GetType().GetMethod("Ask")!.Invoke(view, new object[] { q });
            for (int i = 0; i < 400 && conv.Messages.Count % 2 == 1; i++) Pump(2);
        }
        var showMe = typeof(MainWindow).GetField("_showMe", Private)!.GetValue(mw)!;
        if (shot.Bool("showme") && conv.Messages.LastOrDefault() is { Walkthroughs.Count: > 0 } reply)
        {
            // section: part of the section id whose walkthrough to start (else the first).
            var walk = reply.Walkthroughs.FirstOrDefault(w => shot.Str("section") is string sec && w.Section.Id.Contains(sec)) ?? reply.Walkthroughs[0];
            showMe.GetType().GetMethod("Start")!.Invoke(showMe, new object[] { walk });
        }
        Pump(20);
        Save(mw, shot.Id, shot.Bool("crop") ? mw.FindControl<Control>("AssistantPanel") : null);
        showMe.GetType().GetMethod("Stop")!.Invoke(showMe, null);
        view.GetType().GetMethod("Clear")!.Invoke(view, null);
        Invoke(mw, "HideAssistant");
        Pump(5);
    }

    private void Mixer(Shot shot)
    {
        MainWindow(shot);   // the demo song
        // specs/070 (app 0.59+): group: "Name:Track,Track" puts demo tracks under a new group;
        // fold: true folds it; compact: true shows compact strips; select: a demo track or the group.
        int groupId = -1;
        if (shot.Str("group") is string g && g.Split(':') is [var gname, var members])
        {
            groupId = _engine.CreateGroup(members.Split(',').Select(_demo.Track).ToArray());
            if (groupId > 0) _engine.SetTrackName(groupId, gname);
        }
        var cue = shot.Str("cue") is string cueTracks ? CueOn(cueTracks, shot.Str("mute"), shot.Bool("cueMissing")) : null;
        var view = new MixerView(_engine);
        var foldType = typeof(App).Assembly.GetType("Nota.App.GroupFold");
        var foldProp = typeof(MixerView).GetProperty("Fold", BindingFlags.NonPublic | BindingFlags.Instance);
        object? fold = foldType is not null && foldProp is not null ? Activator.CreateInstance(foldType, true) : null;
        if (fold is not null) foldProp!.SetValue(view, fold);
        if (shot.Bool("compact")) typeof(MixerView).GetProperty("Compact")?.SetValue(view, true);
        var win = Host(view, shot.Int("width") ?? 1200, shot.Int("height") ?? 560);
        win.Show();
        view.Refresh();
        Pump(20);
        if (shot.Bool("fold") && fold is not null && groupId > 0) { foldType!.GetMethod("Toggle")!.Invoke(fold, new object[] { groupId }); Pump(10); }
        // routes: true opens the MIDI routes panel beside the strips (nota specs/115, app 0.61+).
        if (shot.Bool("routes")) { typeof(MixerView).GetProperty("MidiRoutesVisible")?.SetValue(view, true); Pump(20); }
        if (shot.Str("select") is string sel)
        {
            int id = sel == shot.Str("group")?.Split(':')[0] ? groupId : _demo.Track(sel);
            typeof(MixerView).GetMethod("FollowSelection", new[] { typeof(int) })?.Invoke(view, new object[] { id });
            Pump(10);
        }
        Save(win, shot.Id);
        win.Close();
        if (groupId > 0) _engine.Ungroup(groupId);   // the demo song is shared by every shot
        cue?.Invoke();
    }

    private void Prefs(Shot shot)
    {
        var settings = (ISettingsService)App.Services!.GetService(typeof(ISettingsService))!;
        var vm = App.Services!.GetService(typeof(MainWindowViewModel)) as MainWindowViewModel;
        var themes = shot.Bool("themes") ? SeedThemes() : null;
        var cue = shot.Str("cue") is string cueTracks ? CueOn(cueTracks, null, false) : null;
        ConnectControllers(shot);
        var win = new PreferencesWindow(new SettingsViewModel(settings), vm);
        Scale2(win);
        win.Show();
        Pump(10);
        if (shot.Int("height") is int h) { win.Height = h * 2; Pump(10); }   // after Show: the window restores its size
        if (shot.Bool("check")) CheckUpdates(settings);
        else if (shot.Str("update") is string stage) FakeUpdate(stage);
        // Pages are chosen by id (spec 088: "Audio", "Outputs", "MCP" …); page (an index) is kept
        // for app versions that predate it.
        if (shot.Str("id") is string id) win.ShowPage(id);
        else Invoke(win, "Select", shot.Int("page") ?? 0);
        Pump(30);
        // A page's own switch (Downloads: "Sample Packs", "AI Models"); registries load from the
        // network, so give the list a moment.
        if (shot.Str("tab") is string sub)
        {
            ClickText(win, sub);
            for (int i = 0; i < 40; i++) Pump(5);
        }
        else for (int i = 0; i < 20; i++) Pump(5);
        KeyEditor(win, shot);
        if (shot.Str("scrollTo") is string target)
        {
            ScrollTo(win, target);
            for (int i = 0; i < 10; i++) Pump(5);
        }
        Save(win, shot.Id);
        if (shot.Str("keyCapture") is not null) Invoke(win, "EndEdit", (string?)null);
        win.Close();
        if (shot.Bool("keyEdits")) KeyBindings()?.GetType().GetMethod("ResetAll")!.Invoke(KeyBindings(), null);
        if (themes is not null) Directory.Delete(themes, true);
        cue?.Invoke();
    }

    // ---- Settings ▸ Shortcuts editor (nota#61, specs/096), by reflection so the harness builds
    // against app versions that predate it -----------------------------------------------------

    private static object? KeyBindings() =>
        typeof(App).Assembly.GetType("Nota.App.Input.Keys")?.GetProperty("Bindings")?.GetValue(null);

    // keyEdits: a few custom keys (Split ⌘T, Metronome cleared, the C note on Q, a second key for
    // Transpose up); keyFilter: text in the page's filter; keyEditedOnly; keyCapture (an action
    // id) + keyPress (glyphs): that row mid-capture with the key proposed.
    private void KeyEditor(Window win, Shot shot)
    {
        if (KeyBindings() is not { } kb) return;
        var slotType = kb.GetType().Assembly.GetType("Nota.Application.Input.KeySlot")!;
        var set = kb.GetType().GetMethod("Set")!;
        object Slot(string name) => Enum.Parse(slotType, name);
        if (shot.Bool("keyEdits"))
        {
            set.Invoke(kb, new object?[] { "edit.split", Slot("Primary"), Shortcut.Parse("⌘T"), null });
            set.Invoke(kb, new object?[] { "transport.metronome", Slot("Primary"), null, null });
            set.Invoke(kb, new object?[] { "notes.c", Slot("Primary"), Shortcut.Parse("Q"), null });
            set.Invoke(kb, new object?[] { "roll.transposeUp", Slot("Alternative"), Shortcut.Parse("⌥K"), null });
            Pump(10);
        }
        if (shot.Bool("keyEditedOnly"))
        {
            ClickText(win, Loc.T("keys.ui.edited_only"));   // its label toggles the switch, as a click does
            Pump(10);
        }
        if (shot.Str("keyFilter") is string f)
        {
            win.GetVisualDescendants().OfType<TextBox>().First(t => t.Classes.Contains("search")).Text = f;
            Pump(10);
        }
        if (shot.Str("keyCapture") is string id)
        {
            Invoke(win, "StartCapture", id, Slot("Primary"));
            if (shot.Str("keyPress") is string g) Invoke(win, "Propose", Shortcut.Parse(g));
            for (int i = 0; i < 10; i++) Pump(5);
        }
    }

    // Scroll the page holding <text> so that text sits a little below the page's top edge.
    private static void ScrollTo(Window win, string text)
    {
        var candidates = Translations(text).Append(text).ToList();
        var texts = win.GetVisualDescendants().OfType<TextBlock>().ToList();
        var tb = candidates.Select(c => texts.FirstOrDefault(x => x.Text == c)).FirstOrDefault(x => x != null)
                 ?? throw new ArgumentException($"no '{text}' on screen");
        // The page's own scroller: the nearest one that has more content than it shows.
        var sv = tb.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault(v => v.Extent.Height > v.Viewport.Height + 1)
                 ?? throw new ArgumentException($"'{text}' does not scroll");
        if (sv.Content is not Visual content || tb.TranslatePoint(new Point(0, 0), content) is not { } at) return;
        sv.Offset = new Vector(sv.Offset.X, Math.Max(0, at.Y - 40));
        if (Environment.GetEnvironmentVariable("NOTA_SHOTS_DEBUG") != null)
            Console.WriteLine($"scroll {text}: y {at.Y}, extent {sv.Extent.Height}, viewport {sv.Viewport.Height}, offset {sv.Offset.Y}");
    }

    // The themes folder (spec 087) with the sample themes, so Appearance shows user theme cards
    // and the list of files that could not be loaded. Removed again after the shot.
    private static string SeedThemes()
    {
        var folder = Path.Combine(Environment.GetEnvironmentVariable("NOTA_DATA_DIR")!, "Themes");
        Directory.CreateDirectory(folder);
        foreach (var f in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "themes"), "*.json"))
            File.Copy(f, Path.Combine(folder, Path.GetFileName(f)), true);
        return folder;
    }

    // ---- Cue output (specs/089, app 0.60+), through reflection so the harness builds against older apps

    // A pretend 4-output device: Main on 1/2, Cue on 3/4, the click to Cue at −6 dB; the named demo
    // tracks in Cue. Returns the undo, since the engine and settings are shared by every shot.
    private Action CueOn(string tracks, string? mute, bool missing)
    {
        var app = typeof(App).Assembly;
        var appl = typeof(Settings).Assembly;
        var et = _engine.GetType();
        var setDevice = et.GetMethod("SetTestOutputDevice") ?? throw new MissingMethodException("NotaEngine", "SetTestOutputDevice (needs app 0.60+)");
        var settings = (ISettingsService)App.Services!.GetService(typeof(ISettingsService))!;
        var push = app.GetType("Nota.App.OutputSetupAccess")!.GetMethod("Push")!;
        setDevice.Invoke(_engine, new object[] { 4 });
        object? Prop(string name) => typeof(IAudioEngine).GetProperty(name)?.GetValue(_engine) ?? et.GetProperty(name)?.GetValue(_engine);
        string uid = (string)(typeof(IAudioEngine).GetMethod("EffectiveOutputUid") ?? et.GetMethod("EffectiveOutputUid"))!.Invoke(_engine, null)!;
        string key = (string)appl.GetType("Nota.Application.OutputSetups")!.GetMethod("KeyOf")!.Invoke(null, new[] { Prop("AudioSystem"), uid, Prop("AsioDriver") })!;
        var setupType = appl.GetType("Nota.Application.OutputSetup")!;
        var setup = Activator.CreateInstance(setupType)!;
        setupType.GetProperty("CueFirst")!.SetValue(setup, 3);
        setupType.GetProperty("Click")!.SetValue(setup, Enum.Parse(appl.GetType("Nota.Application.ClickDestination")!, "Cue"));
        setupType.GetProperty("ClickDb")!.SetValue(setup, -6);
        var setups = (System.Collections.IDictionary)typeof(Settings).GetProperty("OutputSetups")!.GetValue(settings.Current)!;
        setups[key] = setup;
        push.Invoke(null, new object[] { _engine });
        var setCue = typeof(IAudioEngine).GetMethod("SetTrackCue")!;
        var ids = tracks.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(_demo.Track).ToArray();
        foreach (var id in ids) setCue.Invoke(_engine, new object[] { id, true });
        if (mute is not null) _engine.SetTrackMute(_demo.Track(mute), true);
        if (missing) setDevice.Invoke(_engine, new object[] { 2 });
        Pump(5);
        return () =>
        {
            foreach (var id in ids) setCue.Invoke(_engine, new object[] { id, false });
            if (mute is not null) _engine.SetTrackMute(_demo.Track(mute), false);
            setups.Remove(key);
            setDevice.Invoke(_engine, new object[] { 0 });
            push.Invoke(null, new object[] { _engine });
            Pump(5);
        };
    }

    // ---- self-update (#58), through reflection so the harness builds against older apps ------

    private static Type? Updates => typeof(App).Assembly.GetType("Nota.App.AppUpdates");
    private static object? UpdatesShared => Updates?.GetProperty("Shared")!.GetValue(null);

    // Settings → Updates as after a check: automatic checks on, "the latest version".
    private static void CheckUpdates(ISettingsService settings)
    {
        if (UpdatesShared is not { } u) return;
        typeof(Settings).GetProperty("CheckForUpdates")!.SetValue(settings.Current, true);
        MakeInstallable();
        var task = (Task)Updates!.GetMethod("CheckAsync")!.Invoke(u, null)!;
        for (int i = 0; i < 200 && !task.IsCompleted; i++) Pump(1);
    }

    // This process is no packaged app: point the updater at a writable stand-in install, so
    // the UI shows what a real install shows (Update, not Download).
    private static void MakeInstallable()
    {
        var updater = App.Services!.GetService(typeof(IAppUpdater))!;
        var target = Path.Combine(Environment.GetEnvironmentVariable("NOTA_DATA_DIR")!, "install", "Nota.AppImage");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "");
        updater.GetType().GetField("_target", Private)!.SetValue(updater, target);
    }

    // A newer release in the status bar: "available", "downloading" (two-thirds in) or "ready".
    private static void FakeUpdate(string stage)
    {
        if (UpdatesShared is not { } u) return;
        MakeInstallable();
        var v = AppInfo.Version.Split('.');
        var next = $"{v[0]}.{int.Parse(v[1]) + 1}.1";
        var release = new AppRelease(next, $"https://github.com/nota-daw/nota/releases/tag/v{next}",
            new AppReleaseAsset($"Nota-{next}-x86_64.AppImage", "https://example.invalid/nota", 182_000_000, null));
        var stages = Updates!.GetNestedType("Stage")!;
        Updates.GetProperty("Release")!.SetValue(u, release);
        Updates.GetProperty("State")!.SetValue(u, Enum.Parse(stages, stage, ignoreCase: true));
        Updates.GetProperty("Dismissed")!.SetValue(u, false);
        Updates.GetProperty("Progress")!.SetValue(u, new StoreProgress(0.66, $"Downloading Nota {next}…"));
        RaiseUpdatesChanged(u);
    }

    private static void HideUpdate()
    {
        if (UpdatesShared is not { } u || Updates!.GetProperty("Release")!.GetValue(u) is null) return;
        Updates.GetProperty("Release")!.SetValue(u, null);
        Updates.GetProperty("State")!.SetValue(u, Enum.ToObject(Updates.GetNestedType("Stage")!, 0));
        RaiseUpdatesChanged(u);
    }

    private static void RaiseUpdatesChanged(object u)
    {
        (Updates!.GetField("Changed", Private)!.GetValue(u) as Action)?.Invoke();
        Pump(5);
    }

    private void Start(Shot shot)
    {
        var recent = new List<RecentProjectItem>
        {
            new("Night Drive", "/Users/you/Documents/Nota Projects/Night Drive.nota", "Today, 14:20"),
            new("Glass Garden", "/Users/you/Documents/Nota Projects/Glass Garden.nota", "Yesterday"),
            new("Tape Loops 03", "/Users/you/Documents/Nota Projects/Tape Loops 03.nota", "3 Oct"),
            new("Sketch — 128 bpm", "/Users/you/Documents/Nota Projects/Sketch 128.nota", "28 Sep"),
        };
        Simple(shot, new WelcomeWindow(recent, () => { }, () => { }, _ => { }, () => { }, () => { }, true, _ => { }));
    }

    private void WhatsNew(Shot shot)
    {
        // What the app shows: a release's curated notes where it has them, else its changelog section.
        var entries = AppInfo.Changelog()
            .Where(e => e.Sections.Count > 0 && SemVer.TryParse(e.Version, out _)).Take(shot.Int("entries") ?? 1).ToList();
        Simple(shot, new WhatsNewWindow(entries));
    }

    // ---- hardware controllers (nota#100, specs/051), by reflection: app versions before it have none ----

    private static Type? ControllerServiceType => typeof(App).Assembly.GetType("Nota.App.Controllers.ControllerService");
    private static object? Controllers() => ControllerServiceType is { } t ? App.Services!.GetService(t) : null;
    private readonly Dictionary<string, int> _testPorts = new();

    private static void TickControllers()
    {
        if (Controllers() is not { } svc) return;
        svc.GetType().GetMethod("Tick")!.Invoke(svc, null);
    }

    /// <summary>args controllers: "X-TOUCH MINI,KL Essential 61 mk3 MCU/HUI" — virtual MIDI ports with
    /// those names, recognised by their profiles as if plugged in.</summary>
    private void ConnectControllers(Shot shot)
    {
        if (shot.Str("controllers") is not string ports || Controllers() is not { } svc) return;
        var engine = App.Services!.GetService(typeof(IAudioEngine))!;
        var add = engine.GetType().GetMethod("MidiTestPortAdd");
        if (add is null) return;
        foreach (var raw in ports.Split(','))
        {
            string name = raw.Trim();
            if (name.Length == 0 || _testPorts.ContainsKey(name)) continue;
            _testPorts[name] = (int)add.Invoke(engine, new object[] { name })!;
        }
        TickControllers();
        svc.GetType().GetMethod("RescanNow")?.Invoke(svc, null);
        TickControllers();
        Thread.Sleep(600);   // no identity reply from a test port: the port name decides
        TickControllers();
        Pump(5);
    }

    /// <summary>The Controller setup window on a port no profile knows (args port), optionally after
    /// learning knob 1 (learn: true) or on a later step (step: text of its group tab, e.g. "Session").</summary>
    private void ControllerSetup(Shot shot)
    {
        string port = shot.Str("port") ?? "My Keys 49";
        ConnectControllers(new Shot(shot.Id, shot.Scene, new() { ["controllers"] = System.Text.Json.JsonSerializer.SerializeToElement(port) }));
        if (Controllers() is not { } svc || ControllerServiceType is null) return;
        var list = (System.Collections.IEnumerable)svc.GetType().GetProperty("Controllers")!.GetValue(svc)!;
        object? c = list.Cast<object>().FirstOrDefault(x => (string?)x.GetType().GetProperty("Name")!.GetValue(x) == port);
        var winType = typeof(App).Assembly.GetType("Nota.App.Controllers.ControllerSetupWindow");
        if (c is null || winType is null) return;
        var win = (Window)Activator.CreateInstance(winType, svc, c)!;
        Scale2(win);
        win.Show();
        Pump(10);
        TickControllers();   // the window's capture claims the port
        Pump(3);
        var poll = winType.GetMethod("Poll", BindingFlags.NonPublic | BindingFlags.Instance)!;
        void Polls(int n) { for (int i = 0; i < n; i++) { Pump(1); TickControllers(); poll.Invoke(win, null); Thread.Sleep(40); } }
        var engine = App.Services!.GetService(typeof(IAudioEngine))!;
        var injectInfo = engine.GetType().GetMethod("MidiTestInject")!;
        // MidiTestInject takes a ReadOnlySpan<byte>, which reflection can't pass: compile a call.
        var src = System.Linq.Expressions.Expression.Parameter(typeof(int));
        var bytes = System.Linq.Expressions.Expression.Parameter(typeof(byte[]));
        var spanType = injectInfo.GetParameters()[1].ParameterType;
        var injectCall = System.Linq.Expressions.Expression.Lambda<Action<int, byte[]>>(
            System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(engine), injectInfo, src,
                System.Linq.Expressions.Expression.Convert(bytes, spanType, spanType.GetMethod("op_Implicit", new[] { typeof(byte[]) }))),
            src, bytes).Compile();
        if (shot.Bool("learn"))
        {
            // Knob 1: a sign-bit encoder turned right, then left; then Play as a note.
            injectCall(_testPorts[port], new byte[] { 0xB0, 16, 1, 0xB0, 16, 1, 0xB0, 16, 0x41, 0xB0, 16, 0x41 });
            Polls(30);
        }
        if (shot.Str("step") is string tab)
        {
            ClickText(win, tab);
            Polls(5);
        }
        if (shot.Bool("hearing"))
        {
            injectCall(_testPorts[port], new byte[] { 0xB0, 30, 127 });
            Polls(2);
        }
        Save(win, shot.Id);
        win.Close();
        Pump(5);
    }

    /// <summary>The controller mapping editor (nota#973) on a port a shipped profile knows (args port,
    /// e.g. "Launchkey MK3 49 LKMK3 DAW"): idle, or with conflict: true — Stop picked and the Play
    /// button pressed, so the row asks whether to move it. learn: "Metronome" learns that row on CC 104
    /// first (a changed row).</summary>
    private void ControllerMapping(Shot shot)
    {
        string port = shot.Str("port") ?? "Launchkey MK3 49 LKMK3 DAW";
        ConnectControllers(new Shot(shot.Id, shot.Scene, new() { ["controllers"] = System.Text.Json.JsonSerializer.SerializeToElement(port) }));
        if (Controllers() is not { } svc || ControllerServiceType is null) return;
        var list = (System.Collections.IEnumerable)svc.GetType().GetProperty("Controllers")!.GetValue(svc)!;
        object? c = list.Cast<object>().FirstOrDefault(x => (string?)x.GetType().GetProperty("Name")!.GetValue(x) == port);
        var winType = typeof(App).Assembly.GetType("Nota.App.Controllers.ControllerMappingWindow");
        if (c is null || winType is null) return;
        const BindingFlags np = BindingFlags.NonPublic | BindingFlags.Instance;
        var win = (Window)Activator.CreateInstance(winType, np | BindingFlags.Public, null, new[] { svc, c }, null)!;
        Scale2(win);
        win.Show();
        Pump(10);
        TickControllers();
        Pump(3);
        var poll = winType.GetMethod("Poll", np)!;
        void Polls(int n) { for (int i = 0; i < n; i++) { Pump(1); TickControllers(); poll.Invoke(win, null); Thread.Sleep(40); } }
        var engine = App.Services!.GetService(typeof(IAudioEngine))!;
        var injectInfo = engine.GetType().GetMethod("MidiTestInject")!;
        var src = System.Linq.Expressions.Expression.Parameter(typeof(int));
        var bytes = System.Linq.Expressions.Expression.Parameter(typeof(byte[]));
        var spanType = injectInfo.GetParameters()[1].ParameterType;
        var injectCall = System.Linq.Expressions.Expression.Lambda<Action<int, byte[]>>(
            System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(engine), injectInfo, src,
                System.Linq.Expressions.Expression.Convert(bytes, spanType, spanType.GetMethod("op_Implicit", new[] { typeof(byte[]) }))),
            src, bytes).Compile();
        object Row(string name)
        {
            foreach (var r in (System.Collections.IList)winType.GetField("_rows", np)!.GetValue(win)!)
                if (r.GetType().GetProperty("F")!.GetValue(r) is { } f && (string?)f.GetType().GetProperty("Name")!.GetValue(f) == name) return r;
            throw new InvalidOperationException("no row " + name);
        }
        void Listen(string name)
        {
            winType.GetMethod("Listen", np)!.Invoke(win, new object?[] { Row(name), null });
            winType.GetMethod("Render", np)!.Invoke(win, null);
            Pump(3);
        }
        void Button(int cc) { injectCall(_testPorts[port], new byte[] { 0xBF, (byte)cc, 127, 0xBF, (byte)cc, 0 }); Polls(14); }
        if (shot.Str("learn") is string learn) { Listen(learn); Button(104); }
        if (shot.Bool("conflict")) { Listen("Stop"); Button(115); }
        if (shot.Str("scroll") is string to && Row(to).GetType().GetProperty("View")!.GetValue(Row(to)) is Control v) { v.BringIntoView(); Pump(5); }
        Save(win, shot.Id);
        // Leave without the unsaved-changes question.
        winType.GetField("_closing", np)!.SetValue(win, true);
        win.Close();
        Pump(5);
    }

    /// <summary>The Patch editor (Nota specs/127 US5) on the "Alternate mute" tool patch: On bar
    /// start → bar mod 2 → If = 1 → mute or unmute a demo track. `script: true` opens Show as
    /// script; `select` picks a box by id.</summary>
    private void Patch(Shot shot)
    {
        MainWindow(shot);
        var svc = (Nota.Scripting.ScriptingService)App.Services!.GetService(typeof(Nota.Scripting.ScriptingService))!;
        foreach (var old in svc.Items.Where(i => i.Name == "Alternate mute").ToList()) svc.Delete(old);
        int track = _demo.Track(shot.Str("track") ?? "Keys");
        var doc = new Nota.Scripting.Patches.PatchDocument("tool", "Alternate mute");
        doc.Description = "Mutes a track on every other bar";
        doc.AddBlock("event.bar", 12, 30, id: "bar");
        doc.AddBlock("logic.math", 186, 196, new System.Text.Json.Nodes.JsonObject { ["op"] = "mod", ["b"] = 2 }, "odd");
        doc.AddBlock("logic.if", 344, 30, new System.Text.Json.Nodes.JsonObject { ["op"] = "=", ["than"] = 1 }, "if");
        doc.AddBlock("value.track", 186, 340, new System.Text.Json.Nodes.JsonObject { ["value"] = track }, "trk");
        doc.AddBlock("op.set_track_mute", 524, 20, new System.Text.Json.Nodes.JsonObject { ["mute"] = true }, "on");
        doc.AddBlock("op.set_track_mute", 524, 220, new System.Text.Json.Nodes.JsonObject { ["mute"] = false }, "off");
        foreach (var (f, t) in new[] { ("bar.fired", "if.run"), ("bar.bar", "odd.a"), ("odd.out", "if.value"), ("if.yes", "on.run"), ("if.no", "off.run"), ("trk.out", "on.trackId"), ("trk.out", "off.trackId") })
            doc.AddWire(Nota.Scripting.Patches.PatchWire.Parse(f, t)!);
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

    private void Simple(Shot shot, Window win)
    {
        Scale2(win);
        win.Show();
        Pump(20);
        Save(win, shot.Id);
        win.Close();
    }

    /// <summary>The Connect phone popup (top bar's Remote button) with the server running, so
    /// it shows the QR, the address and the code. The address is scrubbed like any other.</summary>
    private void Connect(Shot shot)
    {
        var settings = (ISettingsService)App.Services!.GetService(typeof(ISettingsService))!;
        var remoteType = typeof(App).Assembly.GetType("Nota.App.Remote.RemoteService")
            ?? typeof(App).Assembly.GetTypes().First(t => t.Name == "RemoteService");
        var remote = App.Services!.GetService(remoteType)!;
        settings.Current.RemoteEnabled = true;
        var apply = (Task)remoteType.GetMethod("ApplyAsync")!.Invoke(remote, null)!;
        // ApplyAsync resumes on the UI thread, so pump it rather than block on it.
        for (int i = 0; i < 200 && !apply.IsCompleted; i++) Pump(1);
        var viewType = typeof(App).Assembly.GetTypes().First(t => t.Name == "ConnectPhoneView");
        var view = (Control)Activator.CreateInstance(viewType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new object[] { remote, settings, _engine }, null)!;
        var holder = new Border { Padding = new Thickness(0), Child = view, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var win = Host(holder, 400, shot.Int("height") ?? 640);
        win.Show();
        Pump(20);
        Save(win, shot.Id, view);
        win.Close();
        settings.Current.RemoteEnabled = false;
        var stop = (Task)remoteType.GetMethod("ApplyAsync")!.Invoke(remote, null)!;
        for (int i = 0; i < 200 && !stop.IsCompleted; i++) Pump(1);
    }

    /// <summary>Real audio / MIDI / gamepad devices on this machine show under stock names.</summary>
    private void RenameDevices()
    {
        T? Svc<T>() where T : class => App.Services!.GetService(typeof(T)) as T;
        void Map(IEnumerable<string> real, string[] stock)
        {
            int i = 0;
            foreach (var name in real.Distinct().OrderByDescending(n => n.Length))
                _redactor.Rename(name, i < stock.Length ? stock[i++] : $"{stock[^1]} {++i}");
        }
        if (Svc<IAudioDeviceService>() is { } audio)
        {
            Map(audio.OutputDevices().Select(d => d.Name), new[] { "MacBook Pro Speakers", "External Headphones", "USB Audio Interface" });
            Map(audio.InputDevices().Select(d => d.Name), new[] { "MacBook Pro Microphone", "USB Audio Interface In" });
        }
        if (Svc<IMidiDeviceService>() is { } midi)
            Map(midi.InputDevices().Select(d => d.Name), new[] { "USB MIDI Keyboard", "IAC Driver Bus 1", "MIDI Controller" });
        if (Svc<IGamepadService>() is { } pads)
            Map(pads.Pads().Select(d => d.Name), new[] { "Wireless Controller" });
    }

    // ── plumbing ───────────────────────────────────────────────────────────────────────

    private static Window Host(Control content, double w, double h)
    {
        var win = new Window { Width = w, Height = h, Content = content, Background = Brush.Parse(Theme("Brush.BgApp")) };
        Scale2(win);
        return win;
    }

    private static string Theme(string key)
        => Avalonia.Application.Current!.TryGetResource(key, Avalonia.Application.Current.ActualThemeVariant, out var v) && v is ISolidColorBrush b
            ? b.Color.ToString() : "#0B0A09";

    /// <summary>Render the window's content at 2×. RenderTargetBitmap at 192 dpi drops templated
    /// parts, so scale the layout instead and capture the frame.</summary>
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

    /// <summary>The running language's texts for an English UI string (none in English).</summary>
    private static IEnumerable<string> Translations(string english)
    {
        if (Loc.Language == "en") yield break;
        foreach (var key in Loc.English.Keys)
            if (Loc.English.TryGet(key, out var en) && en.Other == english)
                yield return Loc.T(key);
    }

    private static readonly Avalonia.Input.Pointer Mouse = new(1, PointerType.Mouse, true);

    /// <summary>Click the control that shows <paramref name="text"/> — a tab, segment or button.
    /// "text#n" clicks the n-th control showing that text, for a label that also shows elsewhere.</summary>
    private static void ClickText(Visual win, string text)
    {
        int nth = 1, hash = text.LastIndexOf('#');
        if (hash > 0 && int.TryParse(text[(hash + 1)..], out int n) && n >= 1) { nth = n; text = text[..hash]; }
        // The manifest names controls by their English text; in another language look for a translation
        // of it that is on screen (one English text can have several keys).
        var texts = win.GetVisualDescendants().OfType<TextBlock>().ToList();
        var candidates = Translations(text).Append(text).ToList();
        var tb = candidates.Select(c => texts.Where(x => x.Text == c).Skip(nth - 1).FirstOrDefault()).FirstOrDefault(x => x != null)
                 ?? throw new ArgumentException($"no '{text}' #{nth} on screen");
        // A button (tab segments, Downloads' switch) takes a Click; anything else a pointer press.
        if (tb.GetVisualAncestors().OfType<Button>().FirstOrDefault() is { } button)
        {
            if (Environment.GetEnvironmentVariable("NOTA_SHOTS_DEBUG") != null) Console.WriteLine($"click {text}: {button.GetType().Name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            return;
        }
        // Press on the text itself: a handler on the text or on any parent sees it (the event bubbles).
        var target = (Control)tb;
        var p = new Point(3, 3);
        target.RaiseEvent(new PointerPressedEventArgs(target, Mouse, target, p, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
        target.RaiseEvent(new PointerReleasedEventArgs(target, Mouse, target, p, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        Pump();
    }

    // ── Time signature track and popovers (main: meterTrack, meters, meterEditor, metronome)

    /// <summary>`meterTrack: true` shows the time signature track; `meters: "1:4/4,9:3/4"` sets its
    /// markers (bar, 1-based : meter). Returns what puts the demo song back.</summary>
    private Action? MeterScene(Shot shot, ArrangementView tl)
    {
        if (!shot.Bool("meterTrack")) return null;
        var field = typeof(ArrangementView).GetField("_meterMarkers", Private)!;
        var commit = typeof(ArrangementView).GetMethod("CommitMeters", Private)!;
        var before = (MeterMarker[])field.GetValue(tl)!;
        tl.ShowMeterTrack = true;
        if (shot.Str("meters") is string spec)
        {
            var markers = spec.Split(',').Select(part =>
            {
                var bm = part.Split(':');
                var nd = bm[1].Split('/');
                return new MeterMarker(int.Parse(bm[0]) - 1, int.Parse(nd[0]), int.Parse(nd[1]));
            }).ToArray();
            if (!(bool)commit.Invoke(tl, new object[] { markers })!) throw new InvalidOperationException($"meters '{spec}' refused");
        }
        Pump(20);
        return () =>
        {
            commit.Invoke(tl, new object[] { before });
            tl.ShowMeterTrack = false;
            Pump(10);
        };
    }

    private static Popup? _lastPopup;
    private static bool _popupHook;

    /// <summary>Open a popover: `meterEditor: <bar>` — the time signature editor at that bar (from
    /// the track's + Add); `metronome: "<tab>"` — the metronome popover (right-click the
    /// metronome) on that tab. Returns its anchor and popup, or null.</summary>
    private (Control Anchor, Popup Popup)? PopoverScene(Shot shot, MainWindow mw, ArrangementView tl)
    {
        if (!_popupHook)
        {
            Popup.IsOpenProperty.Changed.AddClassHandler<Popup>((p, e) => { if (e.NewValue is true) _lastPopup = p; });
            _popupHook = true;
        }
        _lastPopup = null;
        Control anchor;
        string? tab = null;
        if (shot.Int("meterEditor") is int bar)
        {
            var add = Loc.T("arrangement.meter.add_button");
            anchor = tl.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == add)
                     ?? throw new ArgumentException("no + Add on the time signature track (meterTrack: true?)");
            var grid = typeof(ArrangementView).GetField("_meterGrid", Private)!.GetValue(tl);
            double beat = grid?.GetType().GetMethod("BeatAtBar")?.Invoke(grid, new object[] { bar - 1 }) is double b0 ? b0 : (bar - 1) * 4.0;
            Invoke(tl, "EditMeterAtBeat", anchor, beat, false);
        }
        else if (shot.Str("metronome") is string t)
        {
            anchor = mw.FindControl<Control>("MetronomeBtn") ?? throw new ArgumentException("no MetronomeBtn");
            Invoke(mw, "ShowMetronomeEditor");
            tab = t;
        }
        else return null;
        Pump(20);
        var popup = _lastPopup ?? throw new InvalidOperationException("no popover opened");
        if (tab != null) { ClickText(popup.Child!, tab); Pump(20); }
        // Headless puts popups in the window's overlay layer, outside the LayoutTransform that
        // renders the window at 2×: scale the popover's host too, and place it under the anchor,
        // centred, as the flyout does.
        if (popup.Child!.GetVisualAncestors().OfType<Control>().FirstOrDefault(c => c.GetVisualParent() is OverlayLayer) is { } host)
        {
            var a0 = anchor.TranslatePoint(new Point(0, 0), mw)!.Value;
            var a1 = anchor.TranslatePoint(new Point(anchor.Bounds.Width, anchor.Bounds.Height), mw)!.Value;
            host.RenderTransformOrigin = RelativePoint.TopLeft;
            host.RenderTransform = new ScaleTransform(2, 2);
            double w = host.Bounds.Width * 2;
            Canvas.SetLeft(host, Math.Clamp((a0.X + a1.X) / 2 - w / 2, 16, mw.Bounds.Width - w - 16));
            Canvas.SetTop(host, a1.Y + 8);
            Pump(20);
        }
        return (anchor, popup);
    }

    /// <summary>Save the window with the popover under its anchor, cropped to both.</summary>
    private void SavePopover(Window win, string id, Control anchor, Popup popup)
    {
        Pump(5);
        _redactor.Apply(win, null);
        Pump(3);
        var child = popup.Child ?? throw new InvalidOperationException("popover has no content");
        var root = TopLevel.GetTopLevel(child);
        if (Environment.GetEnvironmentVariable("NOTA_SHOTS_DEBUG") != null) Console.WriteLine($"popover root: {root?.GetType().Name}");
        using var main = Decode(win.CaptureRenderedFrame() ?? throw new InvalidOperationException("no frame rendered"));
        var a0 = anchor.TranslatePoint(new Point(0, 0), win)!.Value;
        var a1 = anchor.TranslatePoint(new Point(anchor.Bounds.Width, anchor.Bounds.Height), win)!.Value;
        SKRectI box;
        if (root is null || root == win)
        {
            // An overlay popup: already in the window's frame.
            var p0 = child.TranslatePoint(new Point(0, 0), win)!.Value;
            var p1 = child.TranslatePoint(new Point(child.Bounds.Width, child.Bounds.Height), win)!.Value;
            box = new SKRectI((int)p0.X, (int)p0.Y, (int)p1.X, (int)p1.Y);
        }
        else
        {
            // Its own top level: draw it under the anchor, centred, as the flyout places it.
            using var pop = Decode(root.CaptureRenderedFrame() ?? throw new InvalidOperationException("no popover frame"));
            int x = (int)Math.Clamp((a0.X + a1.X) / 2 - pop.Width / 2.0, 16, main.Width - pop.Width - 16);
            int y = (int)a1.Y + 8;
            using (var canvas = new SKCanvas(main)) canvas.DrawBitmap(pop, x, y);
            box = new SKRectI(x, y, x + pop.Width, y + pop.Height);
        }
        const int pad = 48;
        var rect = SKRectI.Union(new SKRectI((int)a0.X, (int)a0.Y, (int)a1.X, (int)a1.Y), box);
        rect.Inflate(pad, pad);
        rect.Intersect(new SKRectI(0, 0, main.Width, main.Height));
        using var part = new SKBitmap();
        if (!main.ExtractSubset(part, rect)) throw new InvalidOperationException($"bad crop {rect}");
        var path = Path.Combine(_out, id + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = SKImage.FromBitmap(part);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private static SKBitmap Decode(Avalonia.Media.Imaging.Bitmap frame)
    {
        using var ms = new MemoryStream();
        frame.Save(ms);
        ms.Position = 0;
        return SKBitmap.Decode(ms);
    }

    /// <summary>Capture the window and save it (or just <paramref name="crop"/>'s area) as PNG.</summary>
    private void Save(Window win, string id, Control? crop = null, IReadOnlyDictionary<string, string>? renames = null)
    {
        Pump(5);
        _redactor.Apply(win, renames);
        Pump(3);
        ClippedText.Report(win, id);
        var path = Path.Combine(_out, id + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = win.CaptureRenderedFrame() ?? throw new InvalidOperationException("no frame rendered");
        frame.Save(path);
        if (crop == null) return;

        var origin = crop.TranslatePoint(new Point(0, 0), win) ?? throw new InvalidOperationException("crop target not in window");
        var end = crop.TranslatePoint(new Point(crop.Bounds.Width, crop.Bounds.Height), win)!.Value;
        using var full = SKBitmap.Decode(path);
        var rect = SKRectI.Round(new SKRect((float)origin.X, (float)origin.Y, (float)end.X, (float)end.Y));
        rect.Intersect(new SKRectI(0, 0, full.Width, full.Height));
        using var part = new SKBitmap();
        if (!full.ExtractSubset(part, rect)) throw new InvalidOperationException($"bad crop {rect}");
        using var img = SKImage.FromBitmap(part);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }
}
