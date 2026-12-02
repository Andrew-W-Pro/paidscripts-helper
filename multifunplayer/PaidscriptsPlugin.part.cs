// ---------------------------------------------------------------------------
// The MultiFunPlayer plugin itself.
//
// When a video is picked, MultiFunPlayer looks for scripts as usual. Right
// after that, this plugin looks for "<video name>.multi.funlock" or
// "<video name>.funlock" next to the video, then in the Paidscripts library
// and any extra folders picked in the Paidscripts Helper. If it finds one, it
// unlocks every axis in memory and hands them to MultiFunPlayer. Nothing open
// is ever written to disk.
//
// Signing in happens only in the Paidscripts Helper. This plugin reads the
// pass and licenses the helper keeps, and notices by itself when they change.
//
// Written for the plugin system of MultiFunPlayer's releases (1.29 and newer):
// one class extends AsyncPluginBase, its settings and panel live in a class
// that extends PluginSettingsBase, and this file brings its own usings
// (MultiFunPlayer adds none).
// ---------------------------------------------------------------------------

namespace Paidscripts.MultiFunPlayerPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using MultiFunPlayer.Common;
    using MultiFunPlayer.MediaSource.MediaResource;
    using MultiFunPlayer.Plugin;
    using MultiFunPlayer.Script;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Paidscripts.Funlock;
    using Stylet;

    /// <summary>The plugin. MultiFunPlayer makes a new one each time the plugin is started.</summary>
    public class PaidscriptsPlugin : AsyncPluginBase
    {
        public const int PluginVersion = 14; // plugin-version: 14

        readonly PaidscriptsSettings _settings;
        readonly PlayTimer _plays = new();
        string _playSource = "funlock";
        int _generation;
        MediaResourceInfo _lastMedia;
        CancellationToken _token;

        public PaidscriptsPlugin(PaidscriptsSettings settings) { _settings = settings; }

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            _token = cancellationToken;
            RegisterAction("Paidscripts::Sync", () => { _ = _settings.SyncAsync(cancellationToken); });
            RegisterAction("Paidscripts::ReloadScripts", ReloadCurrent);
            RegisterAction("Paidscripts::OpenHelper", _settings.OpenHelper);
            _settings.Running = this;
            // Tells the Paidscripts Helper the plugin is running, so its Players list shows "Working".
            // Only a time is written, nothing about scripts.
            using var alive = new System.Threading.Timer(_ => _settings.Heartbeat(true), null, 0, 30_000);
            _settings.SetStatus("Running. Pick a video. Locked scripts next to it, in your library or in your script folders, open by themselves.", false);
            try { await base.ExecuteAsync(cancellationToken); }
            finally
            {
                if (ReferenceEquals(_settings.Running, this)) _settings.Running = null;
                _settings.Heartbeat(false);
                _settings.SetStatus("Stopped. Press Start (or turn on start with MultiFunPlayer) so locked scripts open.", false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (ReferenceEquals(_settings.Running, this)) _settings.Running = null;
            try
            {
                UnregisterAction("Paidscripts::Sync");
                UnregisterAction("Paidscripts::ReloadScripts");
                UnregisterAction("Paidscripts::OpenHelper");
            }
            catch { }
            base.Dispose(disposing);
        }

        // Playing ---------------------------------------------------------------------

        protected override void HandleMessage(PostScriptSearchMessage message)
        {
            _lastMedia = message.MediaResource;
            Unlock(message.MediaResource, message);
        }

        /// <summary>Opens the locked script for the video that is already loaded again (after Sync, sign-in or "Reload scripts").</summary>
        internal void ReloadCurrent()
        {
            var media = _lastMedia;
            if (media == null)
                _settings.SetStatus("No video is loaded yet.", false);
            else
                Unlock(media, null);
        }

        void Unlock(MediaResourceInfo media, PostScriptSearchMessage search)
        {
            if (media == null)
                return;
            var gen = Interlocked.Increment(ref _generation);
            _plays.Start(null);
            var data = _settings.Data;
            try
            {
                var path = data.FindForVideo(media.Name, media.IsFile ? media.Source : null, _settings.Shared.ScriptFolders);
                if (path == null)
                {
                    if (search != null)
                        WatchTaggedScript(search);
                    return;
                }
                var unlocked = data.Open(path);
                var scripts = ToResources(unlocked, path, out var skipped);
                if (gen != Volatile.Read(ref _generation) || scripts.Count == 0)
                    return;
                PublishMessage(new ChangeScriptMessage(scripts));
                _playSource = "funlock";
                _plays.Start(unlocked.Header, unlocked.Axes.TryGetValue("main", out var stroke) ? stroke : null);
                var axes = string.Join(", ", scripts.Keys.Select(a => a.Name));
                _settings.SetStatus($"Playing '{unlocked.Header.Title}' from memory ({axes})."
                    + (skipped.Count > 0 ? $" Not used by your device settings: {string.Join(", ", skipped)}." : ""), false);
            }
            catch (LockError e)
            {
                _settings.SetStatus(e.Message + (data.HasPass ? "" : " Open the Paidscripts Helper to sign in."), true);
            }
            catch (Exception e)
            {
                _settings.SetStatus("Could not open the locked script: " + e.Message, true);
            }
        }

        // Counting plays (half of the script's moving parts actually played = one play) --

        protected override void HandleMessage(MediaPlayingChangedMessage message) { _plays.Playing(message.IsPlaying); CheckPlay(); }
        protected override void HandleMessage(MediaDurationChangedMessage message) { if (message.Duration is TimeSpan d) _plays.Duration(d); }
        protected override void HandleMessage(MediaSpeedChangedMessage message) => _plays.Speed(message.Speed);
        protected override void HandleMessage(MediaPositionChangedMessage message) { if (message.Position is TimeSpan p) { _plays.Position(p); CheckPlay(); } }
        protected override void HandleMessage(MediaPathChangedMessage message)
        {
            if (message.Path != null) return;
            _lastMedia = null;
            _plays.Start(null);
        }

        /// <summary>A normal .funscript from paidscripts.fun (not locked) whose scripter allowed play counting
        /// carries a small "paidscripts" tag. Count those the same way.</summary>
        void WatchTaggedScript(PostScriptSearchMessage message)
        {
            try
            {
                if (!_settings.Shared.SharePlays || message.Scripts == null) return;
                var stroke = AxisFor("*") ?? AxisFor("stroke");
                var res = stroke != null && message.Scripts.TryGetValue(stroke, out var r) ? r : message.Scripts.Values.FirstOrDefault();
                if (res?.Source == null || res.Name == null) return;
                var file = new System.IO.FileInfo(System.IO.Path.Combine(res.Source, res.Name));
                if (!file.Exists || file.Length > 64L * 1024 * 1024) return;
                var text = System.IO.File.ReadAllText(file.FullName);
                var tag = PlayTag.Read(text);
                if (tag == null) return;
                _playSource = "tagged";
                _plays.Start(tag, text);
            }
            catch { }
        }

        void CheckPlay()
        {
            var played = _plays.Check();
            if (played == null) return;
            try
            {
                var shared = _settings.Shared;
                if (!shared.SharePlays) return; // "Help rank popular scripts" is off: nothing is kept or sent
                var data = _settings.Data;
                PlayLog.Record(data, played, _playSource);
                var token = _token;
                if (data.HasPass)
                    _ = Task.Run(async () =>
                    {
                        try { await new SiteClient(shared.SiteUrl, data).SendPlays(null, token); }
                        catch { }
                    });
            }
            catch { }
        }

        static DeviceAxis AxisFor(string funscriptName) =>
            DeviceAxis.All.FirstOrDefault(a => a.FunscriptNames.Any(n => string.Equals(n, funscriptName, StringComparison.OrdinalIgnoreCase)))
            ?? DeviceAxis.All.FirstOrDefault(a => string.Equals(a.Name, funscriptName, StringComparison.OrdinalIgnoreCase));

        static Dictionary<DeviceAxis, IScriptResource> ToResources(UnlockedScript unlocked, string path, out List<string> skipped)
        {
            var result = new Dictionary<DeviceAxis, IScriptResource>();
            skipped = new List<string>();
            var stem = PlayerData.Stem(unlocked.Header.FileName ?? System.IO.Path.GetFileName(path));
            var source = System.IO.Path.GetDirectoryName(path);
            foreach (var (axisName, json) in unlocked.Axes.OrderBy(a => a.Key == "main" ? 0 : 1))
            {
                var name = axisName == "main" ? $"{stem}.funscript" : $"{stem}.{axisName}.funscript";
                var read = FunscriptReader.Default.FromText(name + " (Paidscripts)", source, json);
                if (!read.IsSuccess)
                    continue;
                if (read.IsMultiAxis)
                {
                    foreach (var (axis, res) in read.Resources)
                        result.TryAdd(axis, res);
                    continue;
                }
                var target = axisName == "main" ? AxisFor("*") ?? AxisFor("stroke") : AxisFor(axisName);
                if (target == null || !result.TryAdd(target, read.Resource))
                    skipped.Add(axisName);
            }
            return result;
        }
    }

    /// <summary>The plugin's saved setting and its panel in MultiFunPlayer's Plugins tab.
    /// This one object lives as long as the plugin file is loaded, also while the plugin is stopped.</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public class PaidscriptsSettings : PluginSettingsBase
    {
        /// <summary>Empty means the usual place, the same one the Paidscripts Helper uses.</summary>
        [JsonProperty] public string DataFolder { get; set; } = "";

        /// <summary>Press play for the user when MultiFunPlayer opens (AIR 2026-12-02). On unless turned off in the panel.</summary>
        [JsonProperty] public bool AutoStart { get; set; } = true;

        internal PaidscriptsPlugin Running { get; set; }

        readonly object _gate = new();
        PlayerData _data;
        System.IO.FileSystemWatcher _watcher;
        System.Threading.Timer _debounce;
        string _status = "Press Start so locked scripts open. Then pick a video.";
        bool _statusIsProblem;

        System.Windows.Controls.TextBlock _statusText, _passText;
        System.Windows.Controls.ListBox _list;

        string Folder => string.IsNullOrWhiteSpace(DataFolder) ? PlayerData.DefaultFolder : DataFolder.Trim();

        internal PlayerData Data
        {
            get
            {
                lock (_gate)
                {
                    if (_data == null)
                    {
                        _data = new PlayerData(Folder);
                        Watch(_data.Root);
                    }
                    return _data;
                }
            }
        }

        internal SharedSettings Shared => SharedSettings.Load(Data.Root);

        public override void HandleSettings(JObject settings, SettingsAction action)
        {
            base.HandleSettings(settings, action);
            if (action == SettingsAction.Loading)
            {
                _settingsLoaded = true;
                Execute.OnUIThread(() => { if (_autoStartBox != null) _autoStartBox.IsChecked = AutoStart; });
                lock (_gate)
                {
                    _watcher?.Dispose();
                    _watcher = null;
                    _data = null;
                }
                Execute.OnUIThread(RefreshView);
            }
        }

        // When the helper signs in, syncs or signs out, reload by ourselves.
        void Watch(string root)
        {
            try
            {
                _watcher?.Dispose();
                _watcher = new System.IO.FileSystemWatcher(root) { IncludeSubdirectories = true, EnableRaisingEvents = true };
                System.IO.FileSystemEventHandler changed = (_, e) =>
                {
                    var name = e.Name ?? "";
                    if (name == "pass.json" || name.StartsWith("licenses") || name.StartsWith("library") || name.EndsWith("final-unlock.json") || name == "settings.json")
                        (_debounce ??= new System.Threading.Timer(_ => OnDataChanged())).Change(800, System.Threading.Timeout.Infinite);
                };
                _watcher.Changed += changed;
                _watcher.Created += changed;
                _watcher.Deleted += changed;
            }
            catch { }
        }

        // Starting by itself -----------------------------------------------------------
        // MultiFunPlayer never starts plugins by itself and has no setting for it. Its plug list keeps one
        // "container" per plugin file with a public Start(), the same one its play button calls. Once this
        // file is compiled and its settings are loaded, find our own container (the one showing this panel)
        // and call Start() once. Only ever touches our own plugin. If MultiFunPlayer changes inside,
        // nothing breaks: the plugin just waits for the play button like before.

        bool _settingsLoaded, _autoStartDone;
        System.Threading.Timer _autoStartTimer;
        System.Windows.UIElement _view;
        System.Windows.Controls.CheckBox _autoStartBox;
        int _autoStartTries;

        void BeginAutoStart()
        {
            _autoStartTimer = new System.Threading.Timer(_ => Execute.OnUIThread(TryAutoStart), null, 500, 500);
        }

        void TryAutoStart()
        {
            if (_autoStartDone) return;
            if (++_autoStartTries > 240) { StopAutoStart(); return; } // gave up after about 2 minutes
            if (!_settingsLoaded) return;
            if (!AutoStart) { StopAutoStart(); return; }
            try
            {
                var root = System.Windows.Application.Current?.MainWindow?.DataContext;
                var plugins = root?.GetType().GetProperty("Plugin")?.GetValue(root);
                var containers = plugins?.GetType().GetProperty("Containers")?.GetValue(plugins) as System.Collections.IEnumerable;
                if (containers == null) return;
                foreach (var pair in containers)
                {
                    var container = pair?.GetType().GetProperty("Value")?.GetValue(pair);
                    var type = container?.GetType();
                    if (type == null || !ReferenceEquals(type.GetProperty("SettingsView")?.GetValue(container), _view)) continue;
                    var state = type.GetProperty("State")?.GetValue(container)?.ToString();
                    if (state == "Compiling") return;                 // not ready yet, try again shortly
                    if (state == "Idle" && type.GetProperty("CanStart")?.GetValue(container) is true)
                        type.GetMethod("Start", Type.EmptyTypes)?.Invoke(container, null);
                    StopAutoStart();                                  // started, or the user already did something: done
                    return;
                }
            }
            catch { StopAutoStart(); }
        }

        void StopAutoStart()
        {
            _autoStartDone = true;
            _autoStartTimer?.Dispose();
            _autoStartTimer = null;
        }

        /// <summary>players\multifunplayer.alive in the data folder holds the time the plugin last said it is running.</summary>
        internal void Heartbeat(bool running)
        {
            try
            {
                var dir = System.IO.Path.Combine(Data.Root, "players");
                var file = System.IO.Path.Combine(dir, "multifunplayer.alive");
                if (running)
                {
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.WriteAllText(file, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                }
                else if (System.IO.File.Exists(file))
                    System.IO.File.Delete(file);
            }
            catch { }
        }

        void OnDataChanged()
        {
            try { Data.Forget(); } catch { }
            Execute.OnUIThread(RefreshView);
            Running?.ReloadCurrent();
        }

        void Reload()
        {
            var plugin = Running;
            if (plugin == null)
                SetStatus("The plugin is stopped. Press Start first.", true);
            else
                plugin.ReloadCurrent();
        }

        // Syncing (uses the helper's sign-in) -----------------------------------------

        internal async Task SyncAsync(CancellationToken token)
        {
            SetStatus("Syncing...", false);
            try
            {
                var s = Shared;
                var r = await new SiteClient(s.SiteUrl, Data).Sync(s.Want, token);
                SetStatus($"Synced {r.Licenses} script(s), {r.Files.Count} new locked file(s)."
                    + (r.Problems.Count > 0 ? " Problems: " + string.Join(" ", r.Problems) : ""), r.Problems.Count > 0);
                Running?.ReloadCurrent();
            }
            catch (LockError e) { SetStatus(e.Message + (Data.HasPass ? "" : " Open the Paidscripts Helper to sign in."), true); }
            catch (Exception e) { SetStatus("Something went wrong: " + e.Message, true); }
            Execute.OnUIThread(RefreshView);
        }

        internal void OpenHelper()
        {
            var exe = Shared.HelperPath;
            try
            {
                if (!string.IsNullOrEmpty(exe) && System.IO.File.Exists(exe))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
                else
                    SetStatus("The Paidscripts Helper is not on this PC yet (or it moved). Download it from the site and open it once.", true);
            }
            catch (Exception e) { SetStatus("Could not open the Paidscripts Helper: " + e.Message, true); }
        }

        // The panel -------------------------------------------------------------------

        internal void SetStatus(string text, bool problem)
        {
            _status = text;
            _statusIsProblem = problem;
            Execute.OnUIThread(() =>
            {
                if (_statusText == null) return;
                _statusText.Text = _status;
                if (_statusIsProblem) _statusText.Foreground = System.Windows.Media.Brushes.IndianRed;
                else _statusText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            });
        }

        public override System.Windows.UIElement CreateView()
        {
            System.Windows.Controls.Button Button(string text, Action onClick)
            {
                var b = new System.Windows.Controls.Button { Content = text, Margin = new System.Windows.Thickness(0, 0, 8, 8) };
                b.Click += (_, _) => onClick();
                return b;
            }

            _statusText = new System.Windows.Controls.TextBlock { TextWrapping = System.Windows.TextWrapping.Wrap, Margin = new System.Windows.Thickness(0, 0, 0, 8) };
            _passText = new System.Windows.Controls.TextBlock { TextWrapping = System.Windows.TextWrapping.Wrap, Margin = new System.Windows.Thickness(0, 0, 0, 8), Opacity = 0.8 };
            _list = new System.Windows.Controls.ListBox { MaxHeight = 260, Margin = new System.Windows.Thickness(0, 4, 0, 0) };

            var buttons = new System.Windows.Controls.WrapPanel { Margin = new System.Windows.Thickness(0, 0, 0, 4) };
            buttons.Children.Add(Button("Open Paidscripts Helper", OpenHelper));
            buttons.Children.Add(Button("Sync", () => { _ = SyncAsync(CancellationToken.None); }));
            buttons.Children.Add(Button("Reload scripts", Reload));
            buttons.Children.Add(Button("Open library folder", () =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + Data.LibraryFolder + "\""); } catch { }
            }));

            _autoStartBox = new System.Windows.Controls.CheckBox { Content = "Start by itself when MultiFunPlayer opens", IsChecked = AutoStart, Margin = new System.Windows.Thickness(0, 0, 0, 8) };
            _autoStartBox.Click += (_, _) => AutoStart = _autoStartBox.IsChecked == true;

            var panel = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(8) };
            panel.Children.Add(_passText);
            panel.Children.Add(buttons);
            panel.Children.Add(_autoStartBox);
            panel.Children.Add(_statusText);
            panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Your locked scripts", FontWeight = System.Windows.FontWeights.SemiBold });
            panel.Children.Add(_list);

            SetStatus(_status, _statusIsProblem);
            RefreshView();
            _view = panel;
            BeginAutoStart();
            return panel;
        }

        void RefreshView()
        {
            if (_list == null) return;
            try
            {
                var d = Data;
                try
                {
                    var p = d.CurrentPass();
                    _passText.Text = $"Signed in as {p.Username} through the Paidscripts Helper. This PC works offline until {p.ExpiresText}.";
                }
                catch (LockError e) { _passText.Text = e.Message + " Sign in with the Paidscripts Helper."; }

                _list.Items.Clear();
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var e in d.Library(Shared.ScriptFolders))
                {
                    var kind = e.Header.IsMulti ? $"every axis ({string.Join(", ", new[] { "stroke" }.Concat(e.Header.Axes))})" : "stroke";
                    var state = e.UnlockedForGood ? "unlocked for good"
                              : e.OfflineUntil == null ? "no license on this PC yet, press Sync"
                              : e.OfflineUntil <= now ? "offline time ran out, press Sync"
                              : $"offline until {e.OfflineUntilText}";
                    _list.Items.Add(new System.Windows.Controls.ListBoxItem
                    {
                        Content = $"{e.Header.Title}   ·   {kind}   ·   {state}",
                        ToolTip = e.Path,
                    });
                }
                if (_list.Items.Count == 0)
                    _list.Items.Add(new System.Windows.Controls.ListBoxItem { Content = "Nothing here yet. Sign in with the Paidscripts Helper.", IsEnabled = false });
            }
            catch (Exception e)
            {
                _passText.Text = "The player data folder could not be used: " + e.Message;
            }
        }
    }
}
