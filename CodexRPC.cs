using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--apply-update")
        {
            UpdatePackage.Apply(args);
            return;
        }
        bool updated = args.Length == 2 && args[0] == "--updated";
        if (updated) Task.Run(() => UpdatePackage.CleanHelper(args[1]));
        if (Array.IndexOf(args, "--status") >= 0)
        {
            var snapshot = new SessionActivity().Read();
            using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
            {
                output.WriteLine(snapshot.Limits);
                foreach (var turn in snapshot.Turns)
                    output.WriteLine(turn.Project + " | " + turn.Started + " | " + turn.Work + " | " +
                        turn.ModelLabel + " | " + turn.ActiveAgents);
            }
            return;
        }

        bool first;
        using (var mutex = new Mutex(true, @"Local\CodexRPC.Tray", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            using (var tray = new Tray(Array.IndexOf(args, "--no-autostart") < 0))
            {
                if (updated) tray.ShowUpdateSplash();
                if (Array.IndexOf(args, "--settings") >= 0) tray.OpenDashboard();
                Application.Run(tray);
            }
        }
    }
}

sealed class Tray : ApplicationContext
{
    const string CodexArtworkUrl = "https://cdn.discordapp.com/app-icons/1576673497202163781/d3c9fd872c3bde0c63943fb1fdd45976.png";
    const string ModelArtworkUrl = "https://raw.githubusercontent.com/AfonasGa/CodexRPC/main/chatgpt-white.png";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string SettingsKey = @"Software\CodexRPC";
    const string AppName = "Codex RPC";
    const string ToolDownloadUrl = "https://github.com/AfonasGa/CodexTool/releases/latest/download/CodexTool.exe";
    readonly NotifyIcon icon;
    readonly Icon artwork;
    readonly Icon inactiveArtwork;
    readonly Func<bool> codexRunning;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
    readonly SessionActivity sessions = new SessionActivity();
    DiscordPipe discord;
    bool busy;
    bool paused;
    bool stopping;
    string published;
    DateTime nextPublish;
    DateTime nextProject;
    int projectIndex;
    string projectList;
    readonly Control dispatcher = new Control();
    Dashboard dashboard;
    PresenceOptions options = new PresenceOptions();
    ActivitySnapshot latest = new ActivitySnapshot { Turns = new Turn[0], Limits = "" };
    string status;
    bool startup;
    UpdateSplash splash;
    DateTime? exitAt;
    DateTime checkedAfter;
    DateTime panelUsed;
    bool checkingUpdates;
    DownloadedUpdate pendingUpdate;
    bool? wasRunning;

    public Tray(bool registerStartup, Func<bool> codexRunning = null)
    {
        this.codexRunning = codexRunning ?? IsCodexRunning;
        artwork = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        using (var source = typeof(Tray).Assembly.GetManifestResourceStream("InactiveTrayIcon"))
            inactiveArtwork = new Icon(source, SystemInformation.SmallIconSize);
        wasRunning = this.codexRunning();
        icon = new NotifyIcon { Icon = wasRunning.Value ? artwork ?? SystemIcons.Application : inactiveArtwork };
        icon.MouseClick += (sender, args) =>
        {
            if (args.Button == MouseButtons.Left || args.Button == MouseButtons.Right) OpenDashboard();
        };
        dispatcher.CreateControl();
        try
        {
            using (var settings = Registry.CurrentUser.OpenSubKey(SettingsKey))
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                startup = run != null && Equals(run.GetValue(AppName), StartupCommand) && !StartupBlocked();
                paused = settings != null && Equals(settings.GetValue("Paused"), 1);
                if (registerStartup && !string.Equals(Convert.ToString(settings == null ? null : settings.GetValue("StartupDisabled")), "1"))
                    SetStartup(true);
                var saved = settings == null ? null : settings.GetValue("PresenceOptions") as string;
                if (saved != null)
                {
                    options = new JavaScriptSerializer().Deserialize<PresenceOptions>(saved) ?? options;
                    options.Rotation = Math.Max(10, Math.Min(120, options.Rotation));
                }
            }
        }
        catch (Exception error) { StartupError(error); }
        ShowStatus(wasRunning.Value ? "Подключение к Discord…" : "Codex закрыт");
        icon.Visible = true;
        timer.Tick += Update;
        timer.Start();
    }

    void SetStartup(bool enabled, bool report = true)
    {
        try
        {
            using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                if (enabled)
                {
                    if (!Equals(run.GetValue(AppName), StartupCommand)) run.SetValue(AppName, StartupCommand);
                    if (!report && StartupBlocked())
                        using (var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKey, true))
                            if (approved != null) approved.DeleteValue(AppName, false);
                }
                else run.DeleteValue(AppName, false);
                startup = enabled && !StartupBlocked();
                settings.SetValue("StartupDisabled", enabled ? 0 : 1, RegistryValueKind.DWord);
            }
        }
        catch (Exception error) { if (!report) throw; StartupError(error); }
    }

    static string StartupCommand { get { return "\"" + Application.ExecutablePath + "\""; } }

    static bool StartupBlocked()
    {
        using (var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKey))
        {
            var value = approved == null ? null : approved.GetValue(AppName) as byte[];
            return value != null && value.Length > 0 && (value[0] & 1) != 0;
        }
    }

    string StartupStatus()
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
        {
            var command = run == null ? null : run.GetValue(AppName);
            if (command == null) return "Автозагрузка выключена.";
            if (!Equals(command, StartupCommand)) return "Автозагрузка указывает на другую копию. Включи её для этой версии.";
            if (StartupBlocked()) return "Автозагрузка отключена в Windows. Включи переключатель, чтобы восстановить её.";
            return "Windows запустит эту копию при входе.";
        }
    }

    public void ShowUpdateSplash()
    {
        splash = new UpdateSplash(typeof(Tray).Assembly.GetName().Version.ToString(3), ToolDownloadUrl);
        splash.FormClosed += (sender, args) => splash = null;
        splash.Show();
        splash.Activate();
    }

    static void StartupError(Exception error)
    {
        MessageBox.Show("Не удалось изменить автозагрузку.\n" + error.Message, AppName,
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    async void Update(object sender, EventArgs args)
    {
        if (exitAt.HasValue && DateTime.UtcNow >= exitAt.Value) { ExitThread(); return; }
        if (busy || stopping) return;
        busy = true;
        try
        {
            CheckForUpdate();
            bool running = codexRunning();
            if (wasRunning != running)
            {
                icon.Icon = running ? artwork ?? SystemIcons.Application : inactiveArtwork;
                wasRunning = running;
            }
            if (!running)
            {
                Disconnect(true);
                latest = new ActivitySnapshot { Turns = new Turn[0], Limits = "" };
                if (ApplyPendingUpdate()) return;
                ShowStatus("Codex закрыт");
                return;
            }
            var snapshot = await Task.Run(() => sessions.Read());
            if (stopping) return;
            latest = snapshot;
            if (snapshot.Turns.Length == 0 && ApplyPendingUpdate()) return;
            if (paused)
            {
                ShowStatus("На паузе");
                return;
            }
            var now = DateTime.UtcNow;
            var turns = snapshot.Turns;
            string list = string.Join("\n", turns.Select(turn => turn.Folder ?? turn.Id));
            if (list != projectList)
            {
                projectList = list;
                projectIndex = 0;
                nextProject = now.AddSeconds(options.Rotation);
            }
            else if (turns.Length > 1 && now >= nextProject)
            {
                projectIndex = (projectIndex + 1) % turns.Length;
                nextProject = now.AddSeconds(options.Rotation);
            }
            if (discord == null || !discord.Connected)
            {
                Disconnect(false);
                var connection = await Task.Run(() => DiscordPipe.Connect());
                if (stopping || paused)
                {
                    if (connection != null) connection.Dispose();
                    return;
                }
                discord = connection;
                if (discord == null)
                {
                    ShowStatus("Ожидание Discord");
                    return;
                }
            }

            var activity = BuildPresence(snapshot, projectIndex, options);
            string key = new JavaScriptSerializer().Serialize(activity);
            if (key != published && (activity == null || now >= nextPublish))
            {
                if (activity != null || published != null) discord.SetActivity(activity);
                published = key;
                nextPublish = now.AddSeconds(5);
            }
            ShowStatus(turns.Length == 0 ? "Ожидает задачу" : "Активных проектов: " + turns.Length);
        }
        catch (Exception)
        {
            Disconnect(false);
            ShowStatus("Не удалось обновить статус");
        }
        finally { busy = false; }
    }

    static bool IsCodexRunning()
    {
        var processes = System.Diagnostics.Process.GetProcessesByName("codex");
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    async void CheckForUpdate()
    {
        if (!options.AutoUpdate || checkingUpdates || pendingUpdate != null || DateTime.UtcNow < checkedAfter) return;
        checkingUpdates = true;
        checkedAfter = DateTime.UtcNow.AddHours(6);
        try
        {
            var download = await Task.Run(() => UpdatePackage.DownloadNewVersion());
            if (options.AutoUpdate && !stopping) pendingUpdate = download;
            else UpdatePackage.Delete(download == null ? null : download.Path);
        }
        catch (Exception) { checkedAfter = DateTime.UtcNow.AddHours(1); }
        finally { checkingUpdates = false; }
    }

    bool ApplyPendingUpdate()
    {
        if (!options.AutoUpdate || pendingUpdate == null || DateTime.UtcNow < panelUsed.AddSeconds(10)) return false;
        try
        {
            UpdatePackage.Launch(pendingUpdate, Application.ExecutablePath);
            pendingUpdate = null;
            ExitThread();
            return true;
        }
        catch (Exception)
        {
            UpdatePackage.Delete(pendingUpdate.Path);
            pendingUpdate = null;
            return false;
        }
    }

    public void OpenDashboard()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DashboardUrl()) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            MessageBox.Show("Не удалось открыть настройки.\n" + error.Message, AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    string DashboardUrl()
    {
        panelUsed = DateTime.UtcNow;
        if (dashboard == null)
            dashboard = new Dashboard((route, body) =>
                (string)dispatcher.Invoke(new Func<string>(() => DashboardRequest(route, body))));
        return dashboard.Url;
    }

    string DashboardRequest(string route, string body)
    {
        panelUsed = DateTime.UtcNow;
        var json = new JavaScriptSerializer();
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            startup = run != null && Equals(run.GetValue(AppName), StartupCommand) && !StartupBlocked();
        if (route == "/api/exit")
        {
            exitAt = DateTime.UtcNow.AddMilliseconds(300);
            return "{}";
        }
        if (route == "/api/settings")
        {
            var data = json.Deserialize<DashboardSettings>(body);
            if (data == null || data.Options == null || data.Options.Rotation < 10 || data.Options.Rotation > 120)
                throw new ArgumentException("Invalid settings.");
            if (data.Startup != startup) SetStartup(data.Startup, false);
            using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                settings.SetValue("PresenceOptions", json.Serialize(data.Options), RegistryValueKind.String);
                settings.SetValue("Paused", data.Paused ? 1 : 0, RegistryValueKind.DWord);
            }
            if (options.Rotation != data.Options.Rotation)
                nextProject = DateTime.UtcNow.AddSeconds(data.Options.Rotation);
            if (options.AutoUpdate != data.Options.AutoUpdate)
            {
                if (data.Options.AutoUpdate) checkedAfter = DateTime.MinValue;
                else
                {
                    UpdatePackage.Delete(pendingUpdate == null ? null : pendingUpdate.Path);
                    pendingUpdate = null;
                }
            }
            options = data.Options;
            if (paused != data.Paused)
            {
                paused = data.Paused;
                if (paused) Disconnect(true);
            }
        }
        int current = latest.Turns.Length == 0 ? 0 : projectIndex % latest.Turns.Length;
        var turn = latest.Turns.Length == 0 ? null : latest.Turns[current];
        return json.Serialize(new {
            status, startup, paused, options, current, startupStatus = StartupStatus(),
            projects = latest.Turns.Select(project => project.Project).ToArray(),
            live = turn == null ? null : new { project = turn.Project, work = turn.Work, model = turn.ModelLabel,
                agents = turn.ActiveAgents, started = turn.Started, limits = latest.Limits }
        });
    }

    sealed class DashboardSettings
    {
        public bool Startup { get; set; }
        public bool Paused { get; set; }
        public PresenceOptions Options { get; set; }
    }

    static Dictionary<string, object> BuildPresence(ActivitySnapshot snapshot, int index, PresenceOptions options)
    {
        var activity = new Dictionary<string, object> {
            { "instance", false },
            { "buttons", new[] { new { label = "Скачать Codex Tool", url = ToolDownloadUrl } } }
        };
        if (snapshot.Turns.Length == 0)
        {
            if (!options.Idle) return null;
            activity["details"] = "Ожидает задачу";
            if (options.Limits && snapshot.Limits.Length > 0) activity["state"] = "Осталось: " + snapshot.Limits;
            return activity;
        }
        var turn = snapshot.Turns[index];
        string position = options.Project && snapshot.Turns.Length > 1
            ? " [" + (index + 1) + "/" + snapshot.Turns.Length + "]" : "";
        var work = options.File ? turn.Work : "Работает над задачей";
        activity["details"] = options.Project ? TrimText(turn.Project, 52) + position + " · " + TrimText(work, 60) : TrimText(work, 96);
        string limits = options.Limits && snapshot.Limits.Length > 0 ? "Осталось: " + snapshot.Limits : "";
        string model = options.Model ? (string.IsNullOrEmpty(turn.ModelLabel) ? "Модель: нет данных" : "Модель: " + turn.ModelLabel) : "";
        string agents = options.Agents ? "Субагенты: " + turn.ActiveAgents : "";
        string metadata = string.Join(" · ", new[] { TrimText(model, 65), agents }.Where(part => part.Length > 0));
        var assets = new Dictionary<string, object> { { "large_image", CodexArtworkUrl } };
        if (options.Badge && metadata.Length > 0)
        {
            assets["small_image"] = ModelArtworkUrl;
            assets["small_text"] = metadata;
        }
        var state = string.Join(" · ", new[] { options.Badge ? "" : metadata, limits }.Where(part => part.Length > 0));
        if (state.Length > 0) activity["state"] = TrimText(state, 125);
        activity["assets"] = assets;
        if (options.Timer) activity["timestamps"] = new { start = turn.Started };
        return activity;
    }

    static string TrimText(string value, int max)
    {
        if (value.Length <= max) return value;
        var starts = StringInfo.ParseCombiningCharacters(value);
        int end = starts.TakeWhile(start => start < max).Last();
        return value.Substring(0, end) + "…";
    }

    void ShowStatus(string text)
    {
        if (status == text) return;
        status = text;
        icon.Text = AppName + " · " + text;
    }

    void Disconnect(bool clear)
    {
        if (discord != null)
        {
            try { if (clear && discord.Connected) discord.SetActivity(null); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            finally { discord.Dispose(); }
        }
        discord = null;
        published = null;
        nextPublish = DateTime.MinValue;
    }

    protected override void ExitThreadCore()
    {
        stopping = true;
        timer.Stop();
        Disconnect(true);
        icon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            icon.Dispose();
            if (dashboard != null) dashboard.Dispose();
            if (splash != null) splash.Dispose();
            UpdatePackage.Delete(pendingUpdate == null ? null : pendingUpdate.Path);
            dispatcher.Dispose();
            if (artwork != null) artwork.Dispose();
            inactiveArtwork.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class DiscordPipe : IDisposable
{
    const string ClientId = "1576673497202163781";
    readonly NamedPipeClientStream pipe;
    readonly object writeLock = new object();
    volatile bool closed;
    public bool Connected { get { return !closed && pipe.IsConnected; } }

    DiscordPipe(NamedPipeClientStream pipe) { this.pipe = pipe; }

    public static DiscordPipe Connect()
    {
        for (int index = 0; index < 10; index++)
        {
            var client = new DiscordPipe(new NamedPipeClientStream(".", "discord-ipc-" + index,
                PipeDirection.InOut, PipeOptions.Asynchronous));
            try
            {
                client.pipe.Connect(70);
                client.Send(0, new { v = 1, client_id = ClientId });
                var ready = client.ReadReady();
                if (ready.Wait(1500) && ready.Result)
                {
                    client.Listen();
                    return client;
                }
            }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (AggregateException) { }
            client.Dispose();
        }
        return null;
    }

    public static object Value(Dictionary<string, object> item, string key)
    {
        object value;
        return item != null && item.TryGetValue(key, out value) ? value : null;
    }

    async Task<bool> ReadReady()
    {
        try
        {
            while (Connected)
            {
                var frame = await ReadFrame().ConfigureAwait(false);
                if (frame.Item1 == 3) Send(4, frame.Item2);
                if (frame.Item1 == 2 || Equals(Value(frame.Item2, "evt"), "ERROR")) return false;
                if (frame.Item1 == 1 && Equals(Value(frame.Item2, "evt"), "READY")) return true;
            }
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        return false;
    }

    async void Listen()
    {
        try
        {
            while (Connected)
            {
                var frame = await ReadFrame().ConfigureAwait(false);
                if (frame.Item1 == 3) Send(4, frame.Item2);
                if (frame.Item1 == 2 || Equals(Value(frame.Item2, "evt"), "ERROR")) break;
            }
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        finally { Dispose(); }
    }

    async Task<Tuple<int, Dictionary<string, object>>> ReadFrame()
    {
        var header = await ReadBytes(8).ConfigureAwait(false);
        int length = BitConverter.ToInt32(header, 4);
        if (length < 0 || length > 1048576) throw new IOException("Invalid Discord IPC frame");
        var body = await ReadBytes(length).ConfigureAwait(false);
        try
        {
            return Tuple.Create(BitConverter.ToInt32(header, 0),
                new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body)));
        }
        catch (ArgumentException error) { throw new IOException("Invalid Discord IPC JSON", error); }
        catch (InvalidOperationException error) { throw new IOException("Invalid Discord IPC JSON", error); }
    }

    async Task<byte[]> ReadBytes(int size)
    {
        var buffer = new byte[size];
        for (int offset = 0; offset < size;)
        {
            int count = await pipe.ReadAsync(buffer, offset, size - offset).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
        return buffer;
    }

    void Send(int opcode, object message)
    {
        var body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(message));
        var frame = new byte[8 + body.Length];
        Buffer.BlockCopy(BitConverter.GetBytes(opcode), 0, frame, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, frame, 4, 4);
        Buffer.BlockCopy(body, 0, frame, 8, body.Length);
        lock (writeLock) pipe.Write(frame, 0, frame.Length);
    }

    public void SetActivity(Dictionary<string, object> activity)
    {
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
            Send(1, new { cmd = "SET_ACTIVITY", args = new { pid = process.Id, activity }, nonce = Guid.NewGuid() });
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        pipe.Dispose();
    }
}
