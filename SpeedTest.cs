using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCRydder;

/// <summary>Hastigheter i Mbit/s og svartider i millisekunder. Ping er uten belastning. Det som er null, er ukjent.</summary>
public record SpeedResult(double Download, double Upload, double? Ping, double? DownloadPing, double? UploadPing, string Place, IPAddress? Address, string? Provider);

/// <summary>Hvor godt linjen passer til noe, fra 1 til 5.</summary>
public record Suitability(string Icon, string Name, int Score)
{
    public string Dots => new string('●', Score) + new string('○', 5 - Score);
    public string Text => $"{Score} av 5";
}

/// <summary>Måler internettfarten mot nærmeste server hos M-Lab. Protokollen heter ndt7: https://github.com/m-lab/ndt-server/blob/main/spec/ndt7-protocol.md</summary>
public static class SpeedTest
{
    const string Locate = "https://locate.measurementlab.net/v2/nearest/ndt/ndt7?client_name=pc-vaktmester";
    const string DownloadPath = "/ndt/v7/download", UploadPath = "/ndt/v7/upload";
    static readonly TimeSpan Connect = TimeSpan.FromSeconds(10), Duration = TimeSpan.FromSeconds(10), Longest = TimeSpan.FromSeconds(13), Shortest = TimeSpan.FromSeconds(5);
    static readonly HttpClient Http = Updater.CreateClient(new HttpClientHandler());

    /// <summary>Det serveren forteller underveis. Tidene er i mikrosekunder.</summary>
    record Measurement(TcpInfo? TCPInfo, Connection? ConnectionInfo);
    record TcpInfo(long? BytesReceived, long? ElapsedTime, long? MinRTT, long? RTT);
    /// <summary>Client er adressen og porten til denne PC-en, sett fra serveren.</summary>
    record Connection(string? Client);
    record Measured(double Mbps, double? Ping, double? LoadedPing, IPAddress? Address);

    public static async Task<SpeedResult> RunAsync(IProgress<(string Phase, double Mbps)> progress, CancellationToken cancel)
    {
        using var response = await Http.GetAsync(Locate, cancel);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.TooManyRequests)
            throw new IOException("M-Lab har ikke ledig kapasitet akkurat nå. Prøv igjen senere.");
        response.EnsureSuccessStatusCode();
        var (download, upload, place) = ParseServer(await response.Content.ReadAsStringAsync(cancel));
        return await RunAsync(download, upload, place, progress, cancel);
    }

    public static async Task<SpeedResult> RunAsync(string download, string upload, string place, IProgress<(string Phase, double Mbps)> progress, CancellationToken cancel)
    {
        var down = await MeasureAsync(download, false, new Relay(v => progress.Report(("Måler nedlasting", v))), cancel);
        var up = await MeasureAsync(upload, true, new Relay(v => progress.Report(("Måler opplasting", v))), cancel);
        var provider = down.Address is { } address ? await FindProviderAsync(address, cancel) : null;
        return new(down.Mbps, up.Mbps, down.Ping, down.LoadedPing, up.LoadedPing, place, down.Address, provider);
    }

    /// <summary>Hvem som eier IP-adressen, ifølge RIPE. Går det ikke, er leverandøren bare ukjent.</summary>
    static async Task<string?> FindProviderAsync(IPAddress address, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try { return ParseProvider(await Http.GetStringAsync($"https://stat.ripe.net/data/prefix-overview/data.json?sourceapp=pc-vaktmester&resource={Network(address)}", limit.Token)); }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>RIPE slår opp nett, ikke enkeltadresser. Da slipper vi også å sende hele adressen.</summary>
    public static string Network(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        var keep = bytes.Length == 4 ? 3 : 6;
        Array.Clear(bytes, keep, bytes.Length - keep);
        return $"{new IPAddress(bytes)}/{keep * 8}";
    }

    /// <summary>Svaret er «TELENOR-NORGE-AS Telenor Norge AS» eller «CLOUDFLARENET - Cloudflare, Inc.». Koden foran fjernes.</summary>
    public static string? ParseProvider(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var owners = doc.RootElement.GetProperty("data").GetProperty("asns");
        return owners.GetArrayLength() > 0 && owners[0].GetProperty("holder").GetString() is { Length: > 0 } name ? Regex.Replace(name, @"^[A-Z0-9_-]+ (- )?", "") : null;
    }

    /// <summary>
    /// Hastighetene bygger på anbefalingene fra amerikanske FCC, for eksempel 25 Mbit/s for 4K og 6 for videomøter i HD: https://www.fcc.gov/node/23725
    /// Grensene for svartid er våre egne. Ukjent svartid trekker ikke ned.
    /// </summary>
    public static Suitability[] Rate(SpeedResult r)
    {
        return
        [
            new("\uE774", "Nettsider", Math.Min(Speed(r.Download, 25, 10, 5, 1), Ping(50, 100, 200, 400))),
            new("\uE7FC", "Spill på nett", Math.Min(Speed(r.Download, 25, 10, 4, 3), Ping(30, 60, 100, 150))),
            new("\uE714", "Strømming", Speed(r.Download, 25, 8, 5, 3)),
            new("\uE8AA", "Videomøter", Math.Min(Speed(Math.Min(r.Download, r.Upload), 6, 3, 1.5, 1), Ping(50, 100, 200, 400))),
        ];

        // Grensene står fra best til dårligst: den første gir 5, den siste 2
        static int Speed(double mbps, params double[] limits) => 1 + limits.Count(l => mbps >= l);
        int Ping(params double[] limits) => r.Ping is { } ms ? 1 + limits.Count(l => ms <= l) : 5;
    }

    /// <summary>Progress ville sendt hver verdi videre en gang til på en annen tråd, og da kan rekkefølgen bli feil.</summary>
    class Relay(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }

    /// <summary>Den nærmeste serveren står først i svaret.</summary>
    public static (string Download, string Upload, string Place) ParseServer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            throw new IOException("M-Lab fant ingen ledig server. Prøv igjen senere.");
        var server = results[0];
        var urls = server.GetProperty("urls");
        var place = server.TryGetProperty("location", out var l) && l.TryGetProperty("city", out var city) ? city.GetString() ?? "" : "";
        return (Url(DownloadPath), Url(UploadPath), place);

        string Url(string path) => urls.GetProperty("wss://" + path).GetString()!;
    }

    public static double Mbps(long bytes, double microseconds) => microseconds > 0 ? bytes * 8 / microseconds : 0;

    /// <summary>Nedlasting telles her. Opplasting telles av serveren, for bare den vet hva som har kommet fram.</summary>
    static async Task<Measured> MeasureAsync(string url, bool upload, IProgress<double> progress, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Connect);
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("net.measurementlab.ndt.v7");
        socket.Options.SetRequestHeader("User-Agent", "PC-Vaktmester");
        await socket.ConnectAsync(new Uri(url), limit.Token);
        limit.CancelAfter(upload ? Duration : Longest);

        var clock = Stopwatch.StartNew();
        var sending = upload ? SendAsync(socket, limit.Token) : Task.CompletedTask;
        var buffer = new byte[1 << 18];
        using var text = new MemoryStream();
        TcpInfo? tcp = null;
        IPAddress? address = null;
        var pings = new List<long>();
        long received = 0;
        var shown = TimeSpan.Zero;
        var closed = false;
        try
        {
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
                if (part.MessageType == WebSocketMessageType.Close) { closed = true; break; }
                received += part.Count;
                if (part.MessageType == WebSocketMessageType.Text)
                {
                    text.Write(buffer, 0, part.Count);
                    if (part.EndOfMessage)
                    {
                        var message = JsonSerializer.Deserialize<Measurement>(text.ToArray());
                        tcp = message?.TCPInfo ?? tcp;
                        if (message?.TCPInfo?.RTT is > 0 and var rtt) pings.Add(rtt);
                        if (IPEndPoint.TryParse(message?.ConnectionInfo?.Client ?? "", out var client)) address = client.Address.IsIPv4MappedToIPv6 ? client.Address.MapToIPv4() : client.Address;
                        text.SetLength(0);
                    }
                }
                if (clock.Elapsed - shown < TimeSpan.FromMilliseconds(250)) continue;
                shown = clock.Elapsed;
                progress.Report(Speed());
            }
        }
        catch (Exception e) when (IsEnd(e)) { } // tiden er ute, eller forbindelsen ble brutt. Lengden sjekkes under
        clock.Stop();
        limit.Cancel();
        await sending;
        cancel.ThrowIfCancellationRequested();
        var speed = Speed();
        if (speed <= 0 || !closed && clock.Elapsed < Shortest) throw new IOException("Forbindelsen ble brutt under målingen. Prøv igjen.");
        pings.Sort();
        return new(speed, tcp?.MinRTT / 1000.0, pings.Count > 0 ? pings[pings.Count / 2] / 1000.0 : null, address);

        double Speed() => upload ? Mbps(tcp?.BytesReceived ?? 0, tcp?.ElapsedTime ?? 0) : Mbps(received, clock.Elapsed.TotalMicroseconds);
    }

    /// <summary>Meldingene starter små og vokser, slik at både trege og raske linjer måles riktig.</summary>
    static async Task SendAsync(ClientWebSocket socket, CancellationToken stop)
    {
        var data = new byte[1 << 20];
        Random.Shared.NextBytes(data);
        long sent = 0;
        try
        {
            for (var size = 1 << 13; ; sent += size)
            {
                if (size < data.Length && sent > 16L * size) size *= 2;
                await socket.SendAsync(data.AsMemory(0, size), WebSocketMessageType.Binary, true, stop);
            }
        }
        catch (Exception e) when (IsEnd(e)) { }
    }

    static bool IsEnd(Exception e) => e is WebSocketException or OperationCanceledException or IOException or InvalidOperationException;
}
