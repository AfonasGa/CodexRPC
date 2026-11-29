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
                Application.Run(tray);
        }
    }
}

sealed class Tray : ApplicationContext
{
    const string CodexArtworkUrl = "https://cdn.discordapp.com/app-icons/1576673497202163781/d3c9fd872c3bde0c63943fb1fdd45976.png";
    const string ModelArtworkUrl = "https://raw.githubusercontent.com/AfonasGa/CodexRP/main/chatgpt-white.png";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string SettingsKey = @"Software\CodexRPC";
    const string AppName = "Codex RPC";
    readonly NotifyIcon icon;
    readonly Icon artwork;
    readonly Icon inactiveArtwork;
    readonly Func<bool> codexRunning;
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripMenuItem projects = new ToolStripMenuItem("Активные проекты");
    readonly ToolStripMenuItem limits = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripMenuItem pause = new ToolStripMenuItem("Приостановить RPC");
    readonly ToolStripMenuItem startup = new ToolStripMenuItem("Запускать вместе с Windows");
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
    string menuSnapshot;
    bool? wasRunning;

    public Tray(bool registerStartup, Func<bool> codexRunning = null)
    {
        this.codexRunning = codexRunning ?? IsCodexRunning;
        artwork = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        using (var source = typeof(Tray).Assembly.GetManifestResourceStream("InactiveTrayIcon"))
            inactiveArtwork = new Icon(source, SystemInformation.SmallIconSize);
        wasRunning = this.codexRunning();
        icon = new NotifyIcon {
            Icon = wasRunning.Value ? artwork ?? SystemIcons.Application : inactiveArtwork,
            ContextMenuStrip = menu
        };
        menu.Items.AddRange(new ToolStripItem[] {
            status, projects, limits, new ToolStripSeparator(), pause, startup, new ToolStripSeparator(),
            new ToolStripMenuItem("Выход", null, (sender, args) => ExitThread())
        });
        pause.Click += (sender, args) =>
        {
            paused = !paused;
            pause.Text = paused ? "Возобновить RPC" : "Приостановить RPC";
            if (paused)
            {
                Disconnect(true);
                ShowStatus("На паузе");
            }
            else
            {
                ShowStatus("Подключение к Discord…");
            }
        };
        startup.Click += (sender, args) => SetStartup(!startup.Checked);
        try
        {
            using (var settings = Registry.CurrentUser.OpenSubKey(SettingsKey))
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                startup.Checked = run != null && run.GetValue(AppName) != null;
                if (registerStartup && (int)(settings == null ? 0 : settings.GetValue("StartupDisabled", 0)) == 0)
                    SetStartup(true);
            }
        }
        catch (Exception error) { StartupError(error); }
        ShowStatus(wasRunning.Value ? "Подключение к Discord…" : "Codex закрыт");
        icon.Visible = true;
        timer.Tick += Update;
        timer.Start();
    }

    void SetStartup(bool enabled)
    {
        try
        {
            using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                if (enabled) run.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                else run.DeleteValue(AppName, false);
                startup.Checked = enabled;
                settings.SetValue("StartupDisabled", enabled ? 0 : 1, RegistryValueKind.DWord);
            }
        }
        catch (Exception error) { StartupError(error); }
    }

    static void StartupError(Exception error)
    {
        MessageBox.Show("Не удалось изменить автозагрузку.\n" + error.Message, AppName,
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    async void Update(object sender, EventArgs args)
    {
        if (busy || stopping) return;
        busy = true;
        try
        {
            bool running = codexRunning();
            if (wasRunning != running)
            {
                icon.Icon = running ? artwork ?? SystemIcons.Application : inactiveArtwork;
                wasRunning = running;
            }
            if (!running)
            {
                Disconnect(true);
                ShowProjects(new ActivitySnapshot { Turns = new Turn[0], Limits = "" });
                ShowStatus("Codex закрыт");
                return;
            }
            if (paused)
            {
                ShowStatus("На паузе");
                return;
            }
            var snapshot = await Task.Run(() => sessions.Read());
            if (stopping || paused) return;
            ShowProjects(snapshot);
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

            var now = DateTime.UtcNow;
            var turns = snapshot.Turns;
            string list = string.Join("\n", turns.Select(turn => turn.Folder ?? turn.Id));
            if (list != projectList)
            {
                projectList = list;
                projectIndex = 0;
                nextProject = now.AddSeconds(15);
            }
            else if (turns.Length > 1 && now >= nextProject)
            {
                projectIndex = (projectIndex + 1) % turns.Length;
                nextProject = now.AddSeconds(15);
            }
            var activity = BuildPresence(snapshot, projectIndex);
            string key = new JavaScriptSerializer().Serialize(activity);
            if (key != published && now >= nextPublish)
            {
                discord.SetActivity(activity);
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

    void ShowProjects(ActivitySnapshot snapshot)
    {
        limits.Text = string.IsNullOrEmpty(snapshot.Limits) ? "Лимиты: нет данных" : "Осталось: " + snapshot.Limits;
        projects.Enabled = snapshot.Turns.Length > 0;
        projects.Text = "Активные проекты (" + snapshot.Turns.Length + ")";
        var labels = snapshot.Turns.Select(turn =>
        {
            var elapsed = TimeSpan.FromSeconds(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - turn.Started));
            string time = (int)elapsed.TotalHours + ":" + elapsed.Minutes.ToString("00") + ":" + elapsed.Seconds.ToString("00");
            return new[] { turn.Project, turn.Folder, turn.Work, turn.ModelLabel, "Субагенты: " + turn.ActiveAgents, time };
        }).ToArray();
        string signature = string.Join("\n", labels.Select(values => string.Join("\t", values.Take(5))));
        if (signature != menuSnapshot)
        {
            foreach (ToolStripItem item in projects.DropDownItems.Cast<ToolStripItem>().ToArray())
            {
                projects.DropDownItems.Remove(item);
                item.Dispose();
            }
            foreach (var row in labels)
            {
                var item = new ToolStripMenuItem(EscapeMenu(row[0])) { ToolTipText = row[1] };
                item.DropDownItems.AddRange(row.Skip(2).Select(line => new ToolStripMenuItem(EscapeMenu(line))
                    { Enabled = false, Visible = !string.IsNullOrEmpty(line) }).ToArray());
                projects.DropDownItems.Add(item);
            }
            menuSnapshot = signature;
        }
        for (int i = 0; i < labels.Length; i++)
            ((ToolStripMenuItem)projects.DropDownItems[i]).DropDownItems[3].Text = labels[i][5];
    }

    static string EscapeMenu(string text) { return text.Replace("&", "&&"); }

    static Dictionary<string, object> BuildPresence(ActivitySnapshot snapshot, int index)
    {
        var activity = new Dictionary<string, object> { { "instance", false } };
        if (snapshot.Turns.Length == 0)
        {
            activity["details"] = "Ожидает задачу";
            if (snapshot.Limits.Length > 0) activity["state"] = "Осталось: " + snapshot.Limits;
            return activity;
        }
        var turn = snapshot.Turns[index];
        string position = snapshot.Turns.Length > 1 ? " [" + (index + 1) + "/" + snapshot.Turns.Length + "]" : "";
        activity["details"] = TrimText(turn.Project, 52) + position + " · " + TrimText(turn.Work, 60);
        activity["state"] = snapshot.Limits.Length > 0 ? "Осталось: " + snapshot.Limits : "Лимиты: нет данных";
        activity["assets"] = new Dictionary<string, object> {
            { "large_image", CodexArtworkUrl },
            { "small_image", ModelArtworkUrl },
            { "small_text", TrimText(string.IsNullOrEmpty(turn.ModelLabel) ? "Модель: нет данных" :
                "Модель: " + turn.ModelLabel, 99) + " · Субагенты: " + turn.ActiveAgents }
        };
        activity["timestamps"] = new { start = turn.Started };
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
        if (status.Text == text) return;
        status.Text = text;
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
            menu.Dispose();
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
