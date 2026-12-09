using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace KinectController.Core.Actions;

public sealed record HueBridge(string Ip, string Name);

/// <summary>Something on the bridge an action can address: a light, a room/zone (grouped_light) or a scene.</summary>
public sealed record HueResource(string Type, string Id, string Name, bool? On)
{
    public override string ToString() => Name;
}

public sealed class HueException : Exception
{
    public bool LinkButton { get; }
    public HueException(string message, bool linkButton = false) : base(message) { LinkButton = linkButton; }
}

/// <summary>Controls Philips Hue lights through the Hue Bridge's local API (CLIP v2) - no cloud account involved.</summary>
public sealed class HueClient : IDisposable
{
    private readonly HttpClient _http;

    public string? BridgeIp { get; set; }
    public string? AppKey { get; set; }
    public bool Configured => !string.IsNullOrWhiteSpace(BridgeIp) && !string.IsNullOrWhiteSpace(AppKey);

    public HueClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            // The bridge presents a certificate signed by Signify's private CA for its own ID, not for its IP, so
            // normal validation can never succeed. This client only ever talks to the bridge address on the LAN.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10), // keep the TLS session warm between gestures
            ConnectTimeout = TimeSpan.FromSeconds(3),
        })
        { Timeout = TimeSpan.FromSeconds(6) };
    }

    private string Base => $"https://{BridgeIp}";

    /// <summary>Asks the bridge for an application key. The link button on the bridge must have just been pressed.</summary>
    public async Task<string> PairAsync(string ip, CancellationToken ct = default)
    {
        using var resp = await Send(() => _http.PostAsJsonAsync($"https://{ip}/api",
            new { devicetype = "kinect_controller#pc", generateclientkey = true }, ct)).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            throw new HueException("That address did not answer like a Hue Bridge.");
        var first = doc.RootElement[0];
        if (first.TryGetProperty("success", out var ok) && ok.TryGetProperty("username", out var user))
            return user.GetString()!;
        if (first.TryGetProperty("error", out var err))
        {
            bool link = err.TryGetProperty("type", out var t) && t.GetInt32() == 101;
            throw new HueException(link
                ? "Press the round button on top of the Hue Bridge, then click Pair again within 30 seconds."
                : "Bridge refused: " + (err.TryGetProperty("description", out var d) ? d.GetString() : "unknown error"), link);
        }
        throw new HueException("Unexpected reply from the bridge.");
    }

    public async Task<List<HueResource>> ListAsync(CancellationToken ct = default)
    {
        var lights = await GetData("light", ct).ConfigureAwait(false);
        var grouped = await GetData("grouped_light", ct).ConfigureAwait(false);
        var rooms = await GetData("room", ct).ConfigureAwait(false);
        var zones = await GetData("zone", ct).ConfigureAwait(false);
        var scenes = await GetData("scene", ct).ConfigureAwait(false);

        var result = new List<HueResource>();
        foreach (var l in lights)
            result.Add(new HueResource("light", Id(l), MetaName(l) ?? "Light", OnState(l)));

        var groupOn = grouped.ToDictionary(Id, OnState);
        var groupNames = new Dictionary<string, string>();
        foreach (var (list, label) in new[] { (rooms, "room"), (zones, "zone") })
        {
            foreach (var r in list)
            {
                string name = MetaName(r) ?? label;
                groupNames[Id(r)] = name;
                if (!r.TryGetProperty("services", out var services)) continue;
                foreach (var s in services.EnumerateArray())
                {
                    if (s.GetProperty("rtype").GetString() != "grouped_light") continue;
                    string rid = s.GetProperty("rid").GetString()!;
                    result.Add(new HueResource("grouped_light", rid, $"{name} ({label})", groupOn.GetValueOrDefault(rid)));
                }
            }
        }
        foreach (var g in grouped)
        {
            if (g.TryGetProperty("owner", out var o) && o.GetProperty("rtype").GetString() == "bridge_home")
                result.Add(new HueResource("grouped_light", Id(g), "All lights", OnState(g)));
        }
        foreach (var s in scenes)
        {
            string where = s.TryGetProperty("group", out var g) && groupNames.TryGetValue(g.GetProperty("rid").GetString() ?? "", out var n) ? n : "";
            result.Add(new HueResource("scene", Id(s), where.Length > 0 ? $"{MetaName(s)} – {where}" : MetaName(s) ?? "Scene", null));
        }
        return result;
    }

    public async Task<string> ExecuteAsync(ActionDef a, CancellationToken ct = default)
    {
        if (!Configured) throw new HueException("Hue is not set up yet. Pair with your bridge in Settings.");
        if (string.IsNullOrEmpty(a.HueId) || string.IsNullOrEmpty(a.HueType)) throw new HueException("No light chosen for this action.");
        string name = a.HueName ?? "light";

        if (a.HueCommand == HueCommand.Scene || a.HueType == "scene")
        {
            await Put($"scene/{a.HueId}", new { recall = new { action = "active" } }, ct).ConfigureAwait(false);
            return $"Hue: scene “{name}”";
        }

        bool on = a.HueCommand switch
        {
            HueCommand.On => true,
            HueCommand.Off => false,
            // Always ask the bridge rather than trusting a cache: the light may have been switched from the wall or the app.
            _ => !(OnState((await GetData($"{a.HueType}/{a.HueId}", ct).ConfigureAwait(false)).FirstOrDefault()) ?? false),
        };
        object body = on && a.Brightness is int b
            ? new { on = new { on }, dimming = new { brightness = Math.Clamp(b, 1, 100) } }
            : new { on = new { on } };
        await Put($"{a.HueType}/{a.HueId}", body, ct).ConfigureAwait(false);
        return $"Hue: “{name}” {(on ? "on" : "off")}";
    }

    /// <summary>Opens (or keeps open) the connection to the bridge so the first gesture does not pay for a TLS handshake.</summary>
    public async Task WarmAsync(CancellationToken ct = default)
    {
        if (!Configured) return;
        try { await GetData("bridge", ct).ConfigureAwait(false); }
        catch (HueException) { /* it will surface when an action actually runs */ }
    }

    private async Task<List<JsonElement>> GetData(string resource, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Base}/clip/v2/resource/{resource}");
        req.Headers.Add("hue-application-key", AppKey);
        using var resp = await Send(() => _http.SendAsync(req, ct)).ConfigureAwait(false);
        return await ReadData(resp, ct).ConfigureAwait(false);
    }

    private async Task Put(string resource, object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"{Base}/clip/v2/resource/{resource}") { Content = JsonContent.Create(body) };
        req.Headers.Add("hue-application-key", AppKey);
        using var resp = await Send(() => _http.SendAsync(req, ct)).ConfigureAwait(false);
        await ReadData(resp, ct).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or SocketException)
        {
            throw new HueException("Could not reach the Hue Bridge. Is it powered and on the same network?");
        }
    }

    private static async Task<List<JsonElement>> ReadData(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new HueException("The bridge no longer accepts this app's key. Pair again in Settings.");
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException) { throw new HueException($"The bridge answered with HTTP {(int)resp.StatusCode}."); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
                throw new HueException("Bridge error: " + (errors[0].TryGetProperty("description", out var d) ? d.GetString() : "unknown"));
            if (!resp.IsSuccessStatusCode) throw new HueException($"The bridge answered with HTTP {(int)resp.StatusCode}.");
            var list = new List<JsonElement>();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
                foreach (var e in data.EnumerateArray()) list.Add(e.Clone());
            return list;
        }
    }

    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    private static string? MetaName(JsonElement e) =>
        e.TryGetProperty("metadata", out var m) && m.TryGetProperty("name", out var n) ? n.GetString() : null;

    private static bool? OnState(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("on", out var o) && o.TryGetProperty("on", out var v) ? v.GetBoolean() : null;

    /// <summary>
    /// Finds Hue Bridges on the local network: first by mDNS (the bridge announces itself as _hue._tcp),
    /// then by Philips' discovery service as a fallback. Each candidate is confirmed by asking it for its name.
    /// </summary>
    public async Task<List<HueBridge>> DiscoverAsync(CancellationToken ct = default)
    {
        var candidates = new HashSet<string>(await MdnsCandidates(ct).ConfigureAwait(false));
        if (candidates.Count == 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync("https://discovery.meethue.com/", ct).ConfigureAwait(false));
                foreach (var b in doc.RootElement.EnumerateArray())
                    if (b.TryGetProperty("internalipaddress", out var ip) && ip.GetString() is string s) candidates.Add(s);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                // offline or rate-limited: the user can still type the address in
            }
        }

        var found = new List<HueBridge>();
        foreach (var ip in candidates)
        {
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync($"https://{ip}/api/0/config", ct).ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("bridgeid", out _))
                    found.Add(new HueBridge(ip, doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "Hue Bridge" : "Hue Bridge"));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
            {
                // not a bridge
            }
        }
        return found;
    }

    private static async Task<List<string>> MdnsCandidates(CancellationToken ct)
    {
        // DNS question: PTR _hue._tcp.local, with the "unicast reply please" bit so answers come straight back to us.
        var query = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in new[] { "_hue", "_tcp", "local" })
        {
            query.Add((byte)label.Length);
            query.AddRange(Encoding.ASCII.GetBytes(label));
        }
        query.AddRange(new byte[] { 0, 0, 12, 0x80, 1 });
        var packet = query.ToArray();
        var marker = Encoding.ASCII.GetBytes("_hue");

        var result = new List<string>();
        var sockets = new List<UdpClient>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    try
                    {
                        var udp = new UdpClient(new IPEndPoint(addr.Address, 0));
                        await udp.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353)).ConfigureAwait(false);
                        sockets.Add(udp);
                    }
                    catch (SocketException)
                    {
                        // interface cannot multicast; skip it
                    }
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1500);
            await Task.WhenAll(sockets.Select(async udp =>
            {
                try
                {
                    while (true)
                    {
                        var r = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                        if (r.Buffer.AsSpan().IndexOf(marker) < 0) continue;
                        lock (result)
                        {
                            string ip = r.RemoteEndPoint.Address.ToString();
                            if (!result.Contains(ip)) result.Add(ip);
                        }
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // listening window over
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in sockets) s.Dispose();
        }
        return result;
    }

    public void Dispose() => _http.Dispose();
}
