// A small video player inside the helper that drives the Handy over its online sync (HSSP).
// Pick a video: the helper finds its locked script, unlocks it in memory, hands it to the Handy through
// the Handy's own temporary script hosting, and then keeps the Handy in time with the video.

using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed class HandyPlayer : Form
    {
        const string Host = "video.paidscripts.local";
        readonly PlayerData _data;
        readonly SharedSettings _settings;
        readonly Action _savePlays;
        readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Bg };
        readonly SemaphoreSlim _one = new(1, 1);
        readonly PlayTimer _plays = new();
        HandyClient _handy;
        LockedHeader _header;
        bool _ready;
        string _videoPath;

        public HandyPlayer(PlayerData data, SharedSettings settings, Action savePlays, string video = null)
        {
            _data = data;
            _settings = settings;
            _savePlays = savePlays;
            _videoPath = video;
            Text = "Play with the Handy";
            BackColor = Theme.Bg;
            ClientSize = new Size(1100, 700);
            MinimumSize = new Size(640, 420);
            StartPosition = FormStartPosition.CenterParent;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Controls.Add(_web);
            HandleCreated += (_, _) => Theme.DarkTitleBar(this);
            Load += async (_, _) => await Start();
            FormClosing += async (_, _) => { try { if (_ready) await _handy.Stop(); } catch { } };
            FormClosed += (_, _) => { try { _savePlays(); } catch { } };
        }

        async Task Start()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Paidscripts", "webview"));
                await _web.EnsureCoreWebView2Async(env);
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "The video player needs Microsoft Edge WebView2, which comes with Windows 10 and 11. Get it from microsoft.com/edge/webview2, then try again.\n\n" + e.Message, "Play with the Handy");
                Close();
                return;
            }
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.WebMessageReceived += async (_, e) => await OnMessage(e.WebMessageAsJson);
            core.NavigationCompleted += async (_, _) => { if (_videoPath != null) await LoadVideo(_videoPath); };
            core.NavigateToString(Page());
        }

        void Say(string text, string kind = "info") =>
            _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { status = text, kind }));

        async Task OnMessage(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var m = doc.RootElement;
            var type = m.GetProperty("type").GetString();
            var t = m.TryGetProperty("t", out var tv) ? tv.GetDouble() : 0;
            switch (type)
            {
                case "open":
                    using (var dlg = new OpenFileDialog { Title = "Pick a video", Filter = "Videos|*.mp4;*.m4v;*.webm;*.mkv;*.mov;*.avi;*.wmv;*.mp3;*.m4a|All files|*.*" })
                        if (dlg.ShowDialog(this) == DialogResult.OK) await LoadVideo(dlg.FileName);
                    break;
                case "playing": _plays.Playing(true); await Do(h => h.Play((long)Math.Round(t * 1000) + _settings.HandyOffset)); break;
                case "paused": _plays.Playing(false); await Do(h => h.Stop()); break;
                case "seeked": await Do(h => h.Stop()); break;
                case "time":
                    _plays.Position(TimeSpan.FromSeconds(t));
                    var played = _plays.Check();
                    if (played != null && _settings.SharePlays) { try { PlayLog.Record(_data, played, "funlock"); _savePlays(); } catch { } }
                    break;
                case "offset":
                    _settings.HandyOffset = (int)t;
                    break;
            }
        }

        async Task Do(Func<HandyClient, Task> step)
        {
            if (!_ready) return;
            await _one.WaitAsync();
            try { await step(_handy); }
            catch (LockError e) { Say(e.Message, "bad"); }
            finally { _one.Release(); }
        }

        async Task LoadVideo(string video)
        {
            _ready = false;
            _videoPath = video;
            Text = "Play with the Handy: " + Path.GetFileName(video);
            try
            {
                Say("Looking for the locked script...");
                var locked = _data.FindForVideo(Path.GetFileName(video), Path.GetDirectoryName(video), _settings.ScriptFolders);
                if (locked == null) { Say("No locked script found for this video. It needs a .funlock with the same name, next to it or in your script folders.", "bad"); return; }
                var script = _data.Open(locked);
                _header = script.Header;
                _plays.Start(script.Header, script.Axes.TryGetValue("main", out var stroke) ? stroke : null);
                var csv = HandyClient.ToCsv(script.Axes["main"]);
                _handy = new HandyClient(_settings.HandyKey);
                Say("Checking your Handy...");
                if (!await _handy.Connected()) { Say("Your Handy is not online. Turn it on and connect it to Wi-Fi, then pick the video again.", "bad"); return; }
                Say("Syncing the clock with the Handy...");
                await _handy.SyncTime();
                Say("Sending the script to your Handy...");
                var url = await _handy.Upload(csv);
                await _handy.Setup(url, HandyClient.Sha256Hex(csv));
                _ready = true;
                // Let the page play the video from its folder.
                _web.CoreWebView2.SetVirtualHostNameToFolderMapping(Host, Path.GetDirectoryName(video), CoreWebView2HostResourceAccessKind.DenyCors);
                var src = $"https://{Host}/{Uri.EscapeDataString(Path.GetFileName(video))}";
                _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { video = src, title = script.Header.Title, offset = _settings.HandyOffset }));
                Say($"Ready: {script.Header.Title}. Press play.", "good");
            }
            catch (LockError e) { Say(e.Message, "bad"); }
            catch (Exception e) { Say("Something went wrong: " + e.Message, "bad"); }
        }

        static string Page() => """
<!doctype html><html><head><meta charset="utf-8"><style>
:root{--bg:#0a101c;--panel:#131b2c;--line:#26314a;--text:#eef2fa;--muted:#98a3bd;--accent:#5b9bff;--accent-btn:#1f5ad8;--good:#3ddc97;--bad:#ff6b6b}
html,body{margin:0;height:100%;background:var(--bg);color:var(--text);font:14px "Segoe UI",sans-serif;overflow:hidden}
body{display:flex;flex-direction:column}
video{flex:1;min-height:0;width:100%;background:#000;outline:none}
.bar{display:flex;gap:12px;align-items:center;padding:10px 14px;background:var(--panel);border-top:1px solid var(--line)}
button{border:0;border-radius:10px;padding:8px 14px;font:600 13px "Segoe UI";cursor:pointer;background:var(--accent-btn);color:#fff}
button:hover{background:#2a68e8}
#status{flex:1;color:var(--muted)} #status.good{color:var(--good)} #status.bad{color:var(--bad)}
label{color:var(--muted);font-size:12px} input[type=range]{accent-color:var(--accent);width:120px}
.empty{flex:1;display:grid;place-items:center;color:var(--muted)}
</style></head><body>
<div class="empty" id="empty">Pick a video. Its locked script goes to your Handy, which then follows the video.</div>
<video id="v" controls hidden></video>
<div class="bar"><button id="open">Open a video</button><span id="status">Your Handy follows the video over Wi-Fi.</span>
<label>Script timing <input id="off" type="range" min="-400" max="400" step="25" value="0"> <span id="offv">0 ms</span></label></div>
<script>
const v=document.getElementById('v'),st=document.getElementById('status'),off=document.getElementById('off'),offv=document.getElementById('offv');
const send=m=>window.chrome.webview.postMessage(m);
document.getElementById('open').onclick=()=>send({type:'open'});
window.chrome.webview.addEventListener('message',e=>{const m=e.data;
 if(m.status!==undefined){st.textContent=m.status;st.className=m.kind||'';}
 if(m.video){v.hidden=false;document.getElementById('empty').hidden=true;v.src=m.video;off.value=m.offset||0;offv.textContent=off.value+' ms';}
});
v.addEventListener('playing',()=>send({type:'playing',t:v.currentTime}));
v.addEventListener('pause',()=>send({type:'paused',t:v.currentTime}));
v.addEventListener('waiting',()=>send({type:'paused',t:v.currentTime}));
v.addEventListener('seeking',()=>send({type:'seeked',t:v.currentTime}));
v.addEventListener('seeked',()=>{if(!v.paused)send({type:'playing',t:v.currentTime});});
v.addEventListener('ratechange',()=>{if(v.playbackRate!==1){v.playbackRate=1;st.textContent='The Handy can only follow normal speed.';}});
v.addEventListener('error',()=>{st.textContent='This video format cannot play here. MP4 and WebM work best.';st.className='bad';});
setInterval(()=>{if(!v.paused)send({type:'time',t:v.currentTime});},500);
off.oninput=()=>{offv.textContent=off.value+' ms';};
off.onchange=()=>{send({type:'offset',t:+off.value});if(!v.paused)send({type:'playing',t:v.currentTime});};
</script></body></html>
""";
    }
}
