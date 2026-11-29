using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

sealed class PresenceOptions
{
    public bool Project { get; set; }
    public bool File { get; set; }
    public bool Model { get; set; }
    public bool Agents { get; set; }
    public bool Limits { get; set; }
    public bool Timer { get; set; }
    public bool Badge { get; set; }
    public bool Idle { get; set; }
    public bool AutoUpdate { get; set; }
    public int Rotation { get; set; }

    public PresenceOptions()
    {
        Project = File = Model = Agents = Limits = Timer = Badge = Idle = AutoUpdate = true;
        Rotation = 15;
    }
}

sealed class Dashboard : IDisposable
{
    readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    readonly SemaphoreSlim clients = new SemaphoreSlim(12);
    readonly string key;
    readonly string host;
    readonly Func<string, string, string> api;
    readonly Dictionary<string, Tuple<string, byte[]>> resources;
    volatile bool disposed;

    public string Url { get { return "http://" + host + "/#"+ key; } }

    public Dashboard(Func<string, string, string> api)
    {
        this.api = api;
        var bytes = new byte[24];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
        key = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        resources = new Dictionary<string, Tuple<string, byte[]>> {
            { "/", Resource("Dashboard.html", "text/html; charset=utf-8") },
            { "/panel.css", Resource("Dashboard.css", "text/css; charset=utf-8") },
            { "/panel.js", Resource("Dashboard.js", "text/javascript; charset=utf-8") },
            { "/brand.png", Resource("Dashboard.brand.png", "image/png") },
            { "/codex.png", Resource("Dashboard.codex.png", "image/png") },
            { "/chatgpt.png", Resource("Dashboard.chatgpt.png", "image/png") }
        };
        listener.Start(24);
        host = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        Accept();
    }

    static Tuple<string, byte[]> Resource(string name, string type)
    {
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        using (var output = new MemoryStream())
        {
            source.CopyTo(output);
            return Tuple.Create(type, output.ToArray());
        }
    }

    async void Accept()
    {
        while (!disposed)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { return; }
            if (!clients.Wait(0)) { client.Close(); continue; }
            ThreadPool.QueueUserWorkItem(Serve, client);
        }
    }

    void Serve(object value)
    {
        try
        {
            using (var client = (TcpClient)value)
            using (var connection = client.GetStream())
            using (var stream = new BufferedStream(connection, 4096))
            {
                connection.ReadTimeout = connection.WriteTimeout = 1800;
                string request = ReadLine(stream, 2048);
                if (request == null) return;
                string[] parts = request.Split(' ');
                if (parts.Length != 3 || parts[2] != "HTTP/1.1") return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; ; i++)
                {
                    string line = ReadLine(stream, 2048);
                    if (i >= 40 || line == null) return;
                    if (line.Length == 0) break;
                    int separator = line.IndexOf(':');
                    if (separator <= 0) return;
                    headers[line.Substring(0, separator)] = line.Substring(separator + 1).Trim();
                }
                string requestHost;
                if (!headers.TryGetValue("Host", out requestHost) || requestHost != host)
                {
                    Send(stream, "403 Forbidden", "text/plain", new byte[0]);
                    return;
                }
                Tuple<string, byte[]> resource;
                if (parts[0] == "GET" && resources.TryGetValue(parts[1], out resource))
                {
                    Send(stream, "200 OK", resource.Item1, resource.Item2);
                    return;
                }
                string secret, origin;
                if (!headers.TryGetValue("X-Codex-Panel", out secret) || secret != key ||
                    (headers.TryGetValue("Origin", out origin) && origin != "http://" + host))
                {
                    Send(stream, "403 Forbidden", "text/plain", new byte[0]);
                    return;
                }
                bool read = parts[0] == "GET" && parts[1] == "/api/state";
                bool write = parts[0] == "POST" && (parts[1] == "/api/settings" || parts[1] == "/api/exit");
                if (!read && !write)
                {
                    Send(stream, "404 Not Found", "text/plain", new byte[0]);
                    return;
                }
                string body = "";
                if (write)
                {
                    string contentLength, contentType;
                    int length;
                    if (headers.ContainsKey("Transfer-Encoding") ||
                        !headers.TryGetValue("Content-Type", out contentType) ||
                        !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
                        !headers.TryGetValue("Content-Length", out contentLength) ||
                        !int.TryParse(contentLength, NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
                        length < 2 || length > 4096)
                    {
                        Send(stream, "400 Bad Request", "text/plain", new byte[0]);
                        return;
                    }
                    var buffer = new byte[length];
                    for (int readBytes = 0; readBytes < length;)
                    {
                        int count = stream.Read(buffer, readBytes, length - readBytes);
                        if (count <= 0) return;
                        readBytes += count;
                    }
                    body = Encoding.UTF8.GetString(buffer);
                }
                try
                {
                    string result = api(parts[1], body);
                    Send(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(result));
                }
                catch (Exception)
                {
                    Send(stream, "400 Bad Request", "application/json", Encoding.UTF8.GetBytes("{}"));
                }
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally { clients.Release(); }
    }

    static string ReadLine(Stream stream, int limit)
    {
        var line = new StringBuilder();
        for (int i = 0; i < limit; i++)
        {
            int b = stream.ReadByte();
            if (b == '\r') return stream.ReadByte() == '\n' ? line.ToString() : null;
            if (b < 32 || b > 126) return null;
            line.Append((char)b);
        }
        return null;
    }

    static void Send(Stream stream, string status, string type, byte[] body)
    {
        var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Type: " + type +
            "\r\nContent-Length: " + body.Length + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff" +
            "\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n\r\n");
        stream.Write(header, 0, header.Length);
        stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    public void Dispose()
    {
        disposed = true;
        listener.Stop();
    }
}
