using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

sealed class Turn
{
    public string Id, Parent, Folder, Model, Effort, File, Operation;
    public long Started;
    public readonly HashSet<string> Agents = new HashSet<string>(StringComparer.Ordinal);
    public int ActiveAgents;

    public string Project
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Folder)) return "Codex";
            string folder = Folder.Replace('\\', '/').TrimEnd('/');
            return folder.Substring(folder.LastIndexOf('/') + 1);
        }
    }

    public string Work
    {
        get { return File == null ? Operation ?? "Работает над задачей" : Operation + " " + File; }
    }
    public string ModelLabel { get { return string.Join(" / ", new[] { Model, Effort }.Where(x => !string.IsNullOrEmpty(x))); } }
}

sealed class ActivitySnapshot
{
    public Turn[] Turns;
    public string Limits;
}

sealed class SessionActivity
{
    sealed class Limit
    {
        public long Observed, Reset;
        public int Window, Remaining;

        public string Label
        {
            get
            {
                return (Window % 1440 == 0 ? Window / 1440 + "д" :
                    Window % 60 == 0 ? Window / 60 + "ч" : Window + "м") + " " + Remaining + "%";
            }
        }
    }

    sealed class Log
    {
        public long Offset;
        public long Observed;
        public DateTime Created;
        public string TurnId;
        public readonly Turn Turn = new Turn();
        public readonly Dictionary<int, Limit> Limits = new Dictionary<int, Limit>();
    }

    readonly string root = Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ??
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), "sessions");
    readonly Dictionary<string, Log> logs = new Dictionary<string, Log>();
    readonly Dictionary<int, Limit> knownLimits = new Dictionary<int, Limit>();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    static readonly Regex PatchFiles = new Regex(@"(?:^|\r?\n|\\n)\*\*\* (Update|Add|Delete) File: ([^\r\n]+?)(?=\r?\n|\\r?\\n|\\n|$)");
    static readonly Regex ScriptFiles = new Regex(@"(?:[\p{L}\p{N}_./\\-]+\.(?:tsx?|jsx?|mjs|cjs|py|cs|rs|go|java|lua|ps1|bat|c|cpp|h|hpp|html|css|json|toml|yaml|yml|md|sql|xml|sln|csproj))(?=$|[\s'""`),;])",
        RegexOptions.IgnoreCase);
    static readonly Regex PowerShellWrite = new Regex(@"\b(?:Set|Add)-Content\s+-(?:LiteralPath|Path)\s+(?:""([^""]+)""|'([^']+)'|([^\s;|]+))",
        RegexOptions.IgnoreCase);
    static readonly Regex PythonWrite = new Regex(@"\bPath\(\s*['""]([^'""]+)['""]\s*\)\s*\.write_(?:text|bytes)\s*\(");

    public ActivitySnapshot Read()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cutoff = now - 30 * 60;
        var seen = new HashSet<string>();
        if (Directory.Exists(root))
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        var created = File.GetCreationTimeUtc(path);
                        var length = stream.Length;
                        Log log;
                        if (!logs.TryGetValue(path, out log) || log.Offset > length || log.Created != created)
                        {
                            log = new Log { Created = created };
                            logs[path] = log;
                        }
                        seen.Add(path);
                        if (log.Offset < length) ReadAppend(stream, log, length);
                        foreach (var limit in log.Limits.Values)
                        {
                            Limit old;
                            if (!knownLimits.TryGetValue(limit.Window, out old) || old.Observed < limit.Observed)
                                knownLimits[limit.Window] = limit;
                        }
                    }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (IOException) { }
            }
        }
        foreach (var path in logs.Keys.Where(path => !seen.Contains(path)).ToArray()) logs.Remove(path);
        var active = logs.Values.Where(log => log.Observed >= cutoff && log.Turn.Started > 0)
            .Select(log => log.Turn).ToArray();
        var latest = logs.Values.Select(log => log.Turn).Where(turn => !string.IsNullOrEmpty(turn.Id))
            .GroupBy(turn => turn.Id).ToDictionary(group => group.Key, group => group.OrderByDescending(turn => turn.Started).First());
        var roots = active.Where(turn => string.IsNullOrEmpty(turn.Parent) ||
            !latest.ContainsKey(turn.Parent) || !active.Contains(latest[turn.Parent])).ToArray();
        foreach (var turn in active)
        {
            var agents = new HashSet<string>(turn.Agents);
            agents.RemoveWhere(id => latest.ContainsKey(id) && !active.Contains(latest[id]));
            foreach (var child in active.Where(child => child.Parent != null && child.Parent == turn.Id &&
                !string.IsNullOrEmpty(child.Id)))
                agents.Add(child.Id);
            turn.ActiveAgents = agents.Count;
        }
        return new ActivitySnapshot
        {
            Turns = roots.GroupBy(turn => string.IsNullOrEmpty(turn.Folder) ? turn.Id ?? "" :
                turn.Folder.Replace('/', '\\').TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderBy(turn => turn.Started).First())
                .OrderBy(turn => turn.Project, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(turn => turn.Folder, StringComparer.OrdinalIgnoreCase).ToArray(),
            Limits = string.Join(" · ", knownLimits.Values.Where(limit => limit.Reset > now)
                .OrderBy(limit => limit.Window).Take(2).Select(limit => limit.Label))
        };
    }

    void ReadAppend(FileStream stream, Log log, long length)
    {
        using (var line = new MemoryStream())
        {
            stream.Position = log.Offset;
            var buffer = new byte[65536];
            int count;
            while (stream.Position < length &&
                (count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length - stream.Position))) > 0)
            {
                int start = 0;
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] != 10) continue;
                    line.Write(buffer, start, i - start);
                    Parse(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), log);
                    line.SetLength(0);
                    log.Offset = stream.Position - count + i + 1;
                    start = i + 1;
                }
                line.Write(buffer, start, count - start);
            }
        }
    }

    void Parse(string line, Log log)
    {
        if (!line.Contains("\"session_meta\"") && !line.Contains("\"turn_context\"") &&
            !line.Contains("\"event_msg\"") && !line.Contains("\"function_call\"") &&
            !line.Contains("\"custom_tool_call\"")) return;
        Dictionary<string, object> item;
        try { item = json.Deserialize<Dictionary<string, object>>(line.TrimStart('\uFEFF')); }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) { return; }
        var q = Map(item, "payload");
        if (q == null) return;
        var turn = log.Turn;
        var type = Str(q, "type");
        log.Observed = Math.Max(log.Observed, Time(item));
        switch (Str(item, "type"))
        {
            case "session_meta":
                turn.Id = Str(q, "id");
                turn.Folder = Str(q, "cwd");
                var spawn = Map(Map(Map(q, "source"), "subagent"), "thread_spawn");
                turn.Parent = Str(spawn, "parent_thread_id");
                break;
            case "turn_context":
                var settings = Map(Map(q, "collaboration_mode"), "settings");
                turn.Folder = Str(q, "cwd") ?? turn.Folder;
                turn.Model = Str(q, "model") ?? Str(settings, "model") ?? turn.Model;
                turn.Effort = Str(q, "effort") ?? Str(settings, "reasoning_effort") ?? turn.Effort;
                break;
            case "event_msg":
                string id = Str(q, "turn_id");
                if (type == "task_started")
                {
                    turn.Started = Time(item);
                    log.TurnId = id;
                    turn.File = turn.Operation = null;
                }
                else if ((type == "task_complete" || type == "turn_aborted") &&
                    (id == null || log.TurnId == null || id == log.TurnId))
                    turn.Started = 0;
                else if (type == "token_count") ReadLimits(log, Map(q, "rate_limits"), Time(item));
                else if (type == "sub_agent_activity" ||
                    (type != null && type.StartsWith("collab_", StringComparison.Ordinal)))
                    ReadAgents(turn, q, type);
                else if (turn.Started > 0 && (type == "item_started" || type == "item_completed"))
                    ReadChange(turn, Map(q, "item"));
                break;
            case "response_item":
                if (turn.Started > 0 && (type == "function_call" || type == "custom_tool_call"))
                    ReadTool(turn, q);
                break;
        }
    }

    static void ReadAgents(Turn turn, Dictionary<string, object> q, string type)
    {
        if (type == "sub_agent_activity")
        {
            string agent = Str(q, "agent_thread_id");
            string kind = Str(q, "kind");
            if (agent != null)
            {
                if (kind == "started" || kind == "interacted") turn.Agents.Add(agent);
                if (Terminal(kind)) turn.Agents.Remove(agent);
            }
            return;
        }
        string id = Str(q, "new_thread_id") ?? Str(q, "receiver_thread_id");
        if (id != null && (type == "collab_agent_spawn_end" || type == "collab_agent_interaction_end" ||
            type == "collab_close_end" || type == "collab_resume_end" ||
            type == "collab_agent_close_end" || type == "collab_agent_resume_end"))
        {
            if (type == "collab_close_end" || type == "collab_agent_close_end" ||
                Terminal(DiscordPipe.Value(q, "status"))) turn.Agents.Remove(id);
            else turn.Agents.Add(id);
        }
        var statuses = Map(q, "statuses") ?? Map(q, "agent_statuses");
        if (statuses != null)
            foreach (var status in statuses)
                if (Terminal(status.Value)) turn.Agents.Remove(status.Key);
    }

    static bool Terminal(object status)
    {
        var fields = status as Dictionary<string, object>;
        string state = status as string ?? (fields == null ? null : fields.Keys.FirstOrDefault());
        return state != null && Regex.IsMatch(state, "^(completed|done|shutdown|failed|errored|not_found|interrupted)$",
            RegexOptions.IgnoreCase);
    }

    void ReadTool(Turn turn, Dictionary<string, object> q)
    {
        string name = Str(q, "name");
        string input = Str(q, "input") ?? Str(q, "arguments");
        if (input == null || name == null) return;
        var patch = PatchFiles.Match(input);
        if (patch.Success)
        {
            SetFile(turn, patch.Groups[2].Value, ChangeLabel(patch.Groups[1].Value));
            return;
        }
        Dictionary<string, object> args = null;
        if (input.StartsWith("{", StringComparison.Ordinal))
        {
            try { args = json.Deserialize<Dictionary<string, object>>(input); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        string path = Str(args, "file_path") ?? Str(args, "path");
        if (path != null)
        {
            string operation = Regex.IsMatch(name, "^(write|edit|update|replace|save)(?:_|$)", RegexOptions.IgnoreCase)
                ? "Изменяет" : Regex.IsMatch(name, "^read(?:_|$)", RegexOptions.IgnoreCase) ? "Читает" : "Работает с";
            SetFile(turn, path, operation);
        }
        else if (name == "exec" || name == "exec_command" || name == "shell_command")
        {
            var command = Str(args, "cmd") ?? Str(args, "command") ?? Str(args, "code") ?? input;
            var write = PowerShellWrite.Match(command);
            var python = PythonWrite.Match(command);
            var match = ScriptFiles.Match(command);
            if (write.Success) SetFile(turn, write.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value, "Изменяет");
            else if (python.Success) SetFile(turn, python.Groups[1].Value, "Изменяет");
            else if (match.Success && turn.File == null) SetFile(turn, match.Value, "Работает с");
            else if (turn.File == null) turn.Operation = "Выполняет команду";
        }
    }

    static void ReadChange(Turn turn, Dictionary<string, object> item)
    {
        var type = Str(item, "type");
        if (type != "FileChange" && type != "patchApply" && type != "fileChange" &&
            type != "patch_apply" && type != "file_change") return;
        var changes = Map(item, "changes");
        if (changes == null || changes.Count == 0) return;
        var change = changes.First();
        SetFile(turn, change.Key, ChangeLabel(Str(change.Value as Dictionary<string, object>, "type")));
    }

    static string ChangeLabel(string type)
    {
        if (string.Equals(type, "add", StringComparison.OrdinalIgnoreCase)) return "Создаёт";
        if (string.Equals(type, "delete", StringComparison.OrdinalIgnoreCase)) return "Удаляет";
        return "Изменяет";
    }

    static void SetFile(Turn turn, string path, string operation)
    {
        var parts = path.Trim().Replace('\\', '/').Split('/');
        string file = parts[parts.Length - 1];
        if (file.Length > 0 && file.IndexOfAny(new[] { '\r', '\n', '*', '?', ':', '<', '>', '|', '"' }) < 0)
        {
            turn.File = file;
            turn.Operation = operation;
        }
    }

    static void ReadLimits(Log log, Dictionary<string, object> data, long time)
    {
        var id = Str(data, "limit_id");
        if (id != null && id != "codex") return;
        foreach (var name in new[] { "primary", "secondary" })
        {
            var window = Map(data, name);
            object minutes = DiscordPipe.Value(window, "window_minutes");
            object used = DiscordPipe.Value(window, "used_percent");
            object reset = DiscordPipe.Value(window, "resets_at");
            if (minutes == null || used == null || reset == null) continue;
            int duration = Convert.ToInt32(minutes);
            if (duration <= 0) continue;
            log.Limits[duration] = new Limit {
                Window = duration, Observed = time, Reset = Convert.ToInt64(reset),
                Remaining = (int)Math.Floor(Math.Max(0, Math.Min(100, 100 - Convert.ToDouble(used))))
            };
        }
    }

    static Dictionary<string, object> Map(Dictionary<string, object> source, string key)
    {
        return DiscordPipe.Value(source, key) as Dictionary<string, object>;
    }

    static string Str(Dictionary<string, object> source, string key)
    {
        return DiscordPipe.Value(source, key) as string;
    }

    static long Time(Dictionary<string, object> item)
    {
        DateTimeOffset stamp;
        return DateTimeOffset.TryParse(Str(item, "timestamp"), out stamp) ? stamp.ToUnixTimeSeconds() : 0;
    }
}
