using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace PCRydder;

/// <summary>Hastigheter i Mbit/s og svartid i millisekunder. Ping er null hvis serveren ikke oppga den.</summary>
public record SpeedResult(double Download, double Upload, double? Ping, string Place);

/// <summary>Måler internettfarten mot nærmeste server hos M-Lab. Protokollen heter ndt7: https://github.com/m-lab/ndt-server/blob/main/spec/ndt7-protocol.md</summary>
public static class SpeedTest
{
    const string Locate = "https://locate.measurementlab.net/v2/nearest/ndt/ndt7?client_name=pc-vaktmester";
    const string DownloadPath = "/ndt/v7/download", UploadPath = "/ndt/v7/upload";
    static readonly TimeSpan Connect = TimeSpan.FromSeconds(10), Duration = TimeSpan.FromSeconds(10), Longest = TimeSpan.FromSeconds(13), Shortest = TimeSpan.FromSeconds(5);
    static readonly HttpClient Http = Updater.CreateClient(new HttpClientHandler());

    /// <summary>Det serveren forteller underveis. Tidene er i mikrosekunder.</summary>
    record Measurement(TcpInfo? TCPInfo);
    record TcpInfo(long? BytesReceived, long? ElapsedTime, long? MinRTT);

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
        var (down, ping) = await MeasureAsync(download, false, new Relay(v => progress.Report(("Måler nedlasting", v))), cancel);
        var (up, _) = await MeasureAsync(upload, true, new Relay(v => progress.Report(("Måler opplasting", v))), cancel);
        return new(down, up, ping, place);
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
    static async Task<(double Mbps, double? Ping)> MeasureAsync(string url, bool upload, IProgress<double> progress, CancellationToken cancel)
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
                        tcp = JsonSerializer.Deserialize<Measurement>(text.ToArray())?.TCPInfo ?? tcp;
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
        return (speed, tcp?.MinRTT / 1000.0);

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
