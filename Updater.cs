using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

[assembly: AssemblyVersion("1.2.2.0")]

sealed class DownloadedUpdate
{
    public readonly string Path;
    public readonly string Digest;

    public DownloadedUpdate(string path, string digest)
    {
        Path = path;
        Digest = digest;
    }
}

sealed class UpdatePackage
{
    const string Repository = "https://github.com/AfonasGa/CodexRPC";
    const string ReleaseApi = "https://api.github.com/repos/AfonasGa/CodexRPC/releases/latest";
    const string Prefix = "CodexRPC-update-";
    const int MaxSize = 16 * 1024 * 1024;
    readonly string url;
    readonly string digest;
    readonly int size;

    UpdatePackage(string url, string digest, int size)
    {
        this.url = url;
        this.digest = digest;
        this.size = size;
    }

    public static DownloadedUpdate DownloadNewVersion()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        string body = Encoding.UTF8.GetString(Fetch(ReleaseApi, 512 * 1024));
        var json = new JavaScriptSerializer();
        var release = json.Deserialize<Dictionary<string, object>>(body);
        var package = Select(release, Assembly.GetExecutingAssembly().GetName().Version);
        if (package == null) return null;

        byte[] bytes = Fetch(package.url, package.size);
        if (bytes.Length != package.size || !string.Equals(Hash(bytes), package.digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Release checksum does not match.");
        string path = Path.Combine(Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(path, bytes);
        return new DownloadedUpdate(path, package.digest);
    }

    static UpdatePackage Select(Dictionary<string, object> release, Version current)
    {
        string tag = DiscordPipe.Value(release, "tag_name") as string;
        Version next;
        if (tag == null || !tag.StartsWith("v", StringComparison.Ordinal) ||
            !Version.TryParse(tag.Substring(1), out next) ||
            next.Build < 0 || next.Revision != -1 ||
            new Version(next.Major, next.Minor, next.Build, 0) <= current ||
            Equals(DiscordPipe.Value(release, "draft"), true) || Equals(DiscordPipe.Value(release, "prerelease"), true))
            return null;

        var assets = DiscordPipe.Value(release, "assets") as IEnumerable;
        if (assets == null) return null;
        foreach (var asset in assets.OfType<Dictionary<string, object>>())
        {
            if (!Equals(DiscordPipe.Value(asset, "name"), "CodexRPC.exe")) continue;
            string url = DiscordPipe.Value(asset, "browser_download_url") as string;
            string digest = DiscordPipe.Value(asset, "digest") as string;
            var size = Convert.ToInt64(DiscordPipe.Value(asset, "size"));
            if (url == Repository + "/releases/download/" + tag + "/CodexRPC.exe" &&
                digest != null && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest.Length == 71 &&
                digest.Skip(7).All(Uri.IsHexDigit) && size > 0 && size <= MaxSize)
                return new UpdatePackage(url, digest.Substring(7), (int)size);
        }
        return null;
    }

    static byte[] Fetch(string url, int maxBytes)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.UserAgent = "CodexRPC";
        request.Timeout = 12000;
        request.ReadWriteTimeout = 12000;
        using (var response = (HttpWebResponse)request.GetResponse())
        using (var input = response.GetResponseStream())
        using (var output = new MemoryStream())
        {
            if (response.ResponseUri.Scheme != Uri.UriSchemeHttps || response.ContentLength > maxBytes)
                throw new InvalidDataException("Unexpected release response.");
            var buffer = new byte[32768];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxBytes) throw new InvalidDataException("Release response is too large.");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
    }

    static string Hash(byte[] bytes)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
    }

    public static void Launch(DownloadedUpdate update, string target)
    {
        if (!string.Equals(Hash(File.ReadAllBytes(update.Path)), update.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Downloaded update changed on disk.");
        using (var owner = Process.GetCurrentProcess())
        using (var child = Process.Start(new ProcessStartInfo(update.Path,
            "--apply-update " + owner.Id + " " + Quote(target) + " " + update.Digest)
            { UseShellExecute = false, CreateNoWindow = true }))
        {
            if (child == null) throw new IOException("Could not start updater.");
        }
    }

    public static void Apply(string[] args)
    {
        int pid;
        if (args.Length != 4 || !int.TryParse(args[1], out pid)) return;
        string source = Assembly.GetExecutingAssembly().Location;
        string target = args[2];
        if (!IsTemporaryUpdate(source) || !string.Equals(Hash(File.ReadAllBytes(source)), args[3], StringComparison.OrdinalIgnoreCase))
            return;

        string staged = null;
        string backup = null;
        bool replaced = false;
        try
        {
            Process owner = null;
            try { owner = Process.GetProcessById(pid); }
            catch (ArgumentException) { }
            using (owner)
            {
                if (owner != null && !owner.HasExited &&
                    !string.Equals(owner.MainModule.FileName, target, StringComparison.OrdinalIgnoreCase)) return;
                staged = target + "." + Guid.NewGuid().ToString("N") + ".update";
                backup = staged + ".bak";
                File.Copy(source, staged);
                if (owner != null && !owner.WaitForExit(15000)) return;
            }
            File.Replace(staged, target, backup);
            replaced = true;
            using (var child = Process.Start(new ProcessStartInfo(target, "--updated " + Quote(source))
                { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (child == null || child.WaitForExit(1500)) throw new IOException("The updated version did not stay running.");
            }
            Delete(backup);
        }
        catch
        {
            try
            {
                if (replaced && File.Exists(backup)) File.Replace(backup, target, null);
                if (staged != null && File.Exists(target))
                    using (Process.Start(new ProcessStartInfo(target, "--no-autostart") { UseShellExecute = false, CreateNoWindow = true })) { }
            }
            catch { }
        }
        finally { Delete(staged); }
    }

    public static void CleanHelper(string path)
    {
        if (!IsTemporaryUpdate(path)) return;
        for (int attempt = 0; attempt < 10 && File.Exists(path); attempt++)
        {
            Delete(path);
            if (File.Exists(path)) Thread.Sleep(350);
        }
    }

    static bool IsTemporaryUpdate(string path)
    {
        return string.Equals(Path.GetDirectoryName(path), Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(path) == ".exe" &&
            Path.GetFileNameWithoutExtension(path).StartsWith(Prefix, StringComparison.Ordinal) &&
            ValidHelperName(Path.GetFileNameWithoutExtension(path));
    }

    static bool ValidHelperName(string name)
    {
        Guid id;
        return Guid.TryParseExact(name.Substring(Prefix.Length), "N", out id);
    }

    public static void Delete(string path)
    {
        try { if (path != null) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string Quote(string value) { return "\"" + value + "\""; }
}
