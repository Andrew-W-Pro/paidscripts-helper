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
// ---------------------------------------------------------------------------

[DisplayName("Paidscripts")]
[JsonObject(MemberSerialization.OptIn)]
public class PaidscriptsPlugin : PluginBase
{
    public const int PluginVersion = 8; // plugin-version: 8

    /// <summary>Empty means the usual place, the same one the Paidscripts Helper uses.</summary>
    [JsonProperty] public string DataFolder { get; set; } = "";

    readonly object _gate = new();
    readonly PlayTimer _plays = new();
    string _playSource = "funlock";
    PlayerData _data;
    System.IO.FileSystemWatcher _watcher;
    System.Threading.Timer _debounce;
    int _generation;
    string _status = "Pick a video. Locked scripts next to it, in your library or in your script folders, open by themselves.";
    bool _statusIsProblem;

    System.Windows.Controls.TextBlock _statusText, _passText, _toolbarText;
    System.Windows.Controls.ListBox _list;

    string Folder => string.IsNullOrWhiteSpace(DataFolder) ? PlayerData.DefaultFolder : DataFolder.Trim();

    PlayerData Data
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

    SharedSettings Settings => SharedSettings.Load(Data.Root);

    protected override void OnInitialize()
    {
        RegisterAction("Paidscripts::Sync", () => StartTask(SyncAsync));
        RegisterAction("Paidscripts::ReloadScripts", () => PublishMessage(new ReloadScriptsRequestMessage()));
        RegisterAction("Paidscripts::OpenHelper", OpenHelper);
    }

    protected override void OnDispose()
    {
        lock (_gate)
        {
            _watcher?.Dispose();
            _watcher = null;
            _debounce?.Dispose();
            _data?.Forget();
        }
    }

    public override void HandleSettings(JObject settings, SettingsAction action)
    {
        base.HandleSettings(settings, action);
        if (action == SettingsAction.Loading)
        {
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

    void OnDataChanged()
    {
        Data.Forget();
        Execute.OnUIThread(RefreshView);
        PublishMessage(new ReloadScriptsRequestMessage());
    }

    // Playing ---------------------------------------------------------------------

    protected override void HandleMessage(PostScriptSearchMessage message)
    {
        var media = message.MediaResource;
        if (media == null)
            return;
        var gen = Interlocked.Increment(ref _generation);
        _plays.Start(null);
        try
        {
            var path = Data.FindForVideo(media.Name, media.IsFile ? media.Source : null, Settings.ScriptFolders);
            if (path == null)
            {
                WatchTaggedScript(message);
                return;
            }
            var unlocked = Data.Open(path);
            var scripts = ToResources(unlocked, path, out var skipped);
            if (gen != Volatile.Read(ref _generation) || scripts.Count == 0)
                return;
            PublishMessage(new ChangeScriptMessage(scripts));
            _playSource = "funlock";
            _plays.Start(unlocked.Header, unlocked.Axes.TryGetValue("main", out var stroke) ? stroke : null);
            var axes = string.Join(", ", scripts.Keys.Select(a => a.Name));
            SetStatus($"Playing '{unlocked.Header.Title}' from memory ({axes})."
                + (skipped.Count > 0 ? $" Not used by your device settings: {string.Join(", ", skipped)}." : ""), false);
        }
        catch (LockError e)
        {
            SetStatus(e.Message + (Data.HasPass ? "" : " Open the Paidscripts Helper to sign in."), true);
        }
        catch (Exception e)
        {
            SetStatus("Could not open the locked script: " + e.Message, true);
        }
    }

    // Counting plays (half of the script's moving parts actually played = one play) --

    protected override void HandleMessage(MediaPlayingChangedMessage message) { _plays.Playing(message.IsPlaying); CheckPlay(); }
    protected override void HandleMessage(MediaDurationChangedMessage message) => _plays.Duration(message.Duration);
    protected override void HandleMessage(MediaSpeedChangedMessage message) => _plays.Speed(message.Speed);
    protected override void HandleMessage(MediaPositionChangedMessage message) { _plays.Position(message.Position); CheckPlay(); }
    protected override void HandleMessage(MediaResetMessage message) => _plays.Start(null);

    /// <summary>A normal .funscript from paidscripts.fun (not locked) whose scripter allowed play counting
    /// carries a small "paidscripts" tag. Count those the same way.</summary>
    void WatchTaggedScript(PostScriptSearchMessage message)
    {
        try
        {
            if (!Settings.SharePlays || message.Scripts == null) return;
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
            if (!Settings.SharePlays) return; // "Help rank popular scripts" is off: nothing is kept or sent
            PlayLog.Record(Data, played, _playSource);
            if (Data.HasPass)
                StartTask(async ct => await new SiteClient(Settings.SiteUrl, Data).SendPlays(null, ct));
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

    // Syncing (uses the helper's sign-in) -----------------------------------------

    async Task SyncAsync(CancellationToken token)
    {
        SetStatus("Syncing...", false);
        try
        {
            var s = Settings;
            var r = await new SiteClient(s.SiteUrl, Data).Sync(s.Want, token);
            SetStatus($"Synced {r.Licenses} script(s), {r.Files.Count} new locked file(s)."
                + (r.Problems.Count > 0 ? " Problems: " + string.Join(" ", r.Problems) : ""), r.Problems.Count > 0);
            PublishMessage(new ReloadScriptsRequestMessage());
        }
        catch (LockError e) { SetStatus(e.Message + (Data.HasPass ? "" : " Open the Paidscripts Helper to sign in."), true); }
        catch (Exception e) { SetStatus("Something went wrong: " + e.Message, true); }
        Execute.OnUIThread(RefreshView);
    }

    void OpenHelper()
    {
        var exe = Settings.HelperPath;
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

    void SetStatus(string text, bool problem)
    {
        _status = text;
        _statusIsProblem = problem;
        Execute.OnUIThread(() =>
        {
            if (_statusText == null) return;
            _statusText.Text = _status;
            if (_statusIsProblem) _statusText.Foreground = System.Windows.Media.Brushes.IndianRed;
            else _statusText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            _toolbarText.Text = "Paidscripts: " + (_statusIsProblem ? "needs attention" : "ready");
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
        buttons.Children.Add(Button("Sync", () => StartTask(SyncAsync)));
        buttons.Children.Add(Button("Reload scripts", () => PublishMessage(new ReloadScriptsRequestMessage())));
        buttons.Children.Add(Button("Open library folder", () =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + Data.LibraryFolder + "\""); } catch { }
        }));

        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(_passText);
        panel.Children.Add(buttons);
        panel.Children.Add(_statusText);
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Your locked scripts", FontWeight = System.Windows.FontWeights.SemiBold });
        panel.Children.Add(_list);

        _toolbarText = new System.Windows.Controls.TextBlock { Text = "Paidscripts", VerticalAlignment = System.Windows.VerticalAlignment.Center };
        var view = new PluginViewBase { Content = panel, ToolBarContent = _toolbarText };
        SetStatus(_status, _statusIsProblem);
        RefreshView();
        return view;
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
            foreach (var e in d.Library(Settings.ScriptFolders))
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
