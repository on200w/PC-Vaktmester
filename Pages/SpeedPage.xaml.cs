using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace PCRydder.Pages;

public partial class SpeedPage : UserControl
{
    readonly MainWindow window;
    CancellationTokenSource? running;
    bool accepted;

    public SpeedPage(MainWindow window)
    {
        this.window = window;
        InitializeComponent();
    }

    async void StartClick(object sender, RoutedEventArgs e)
    {
        if (running is not null) { running.Cancel(); return; }
        // M-Lab krever at brukeren har sagt ja før testen starter
        if (!accepted && !await window.AskAsync("Starte fartstesten?",
            "Testen kjøres mot M-Lab, et åpent forskningsprosjekt. M-Lab lagrer og publiserer IP-adressen din og resultatet, slik at alle kan se dem.\n\n" +
            "Testen laster så mye den klarer i omtrent 20 sekunder. Det kan bli rundt 250 MB på en linje med 100 Mbit/s, og 2,5 GB med 1000 Mbit/s. Vær obs hvis du bruker mobilnett.", "Godta og start")) return;
        accepted = true;

        using var cancel = running = new CancellationTokenSource();
        StartButton.Content = "Avbryt";
        Busy.Visibility = Visibility.Visible;
        DownloadValue.Text = UploadValue.Text = PingValue.Text = "–";
        Status.Text = "Finner nærmeste server...";
        var progress = new Progress<(string Phase, double Mbps)>(p =>
        {
            if (running != cancel) return;
            if (Status.Text != p.Phase + "...") Status.Text = p.Phase + "...";
            (p.Phase == "Måler nedlasting" ? DownloadValue : UploadValue).Text = Format(p.Mbps);
        });
        try
        {
            var result = await Task.Run(() => SpeedTest.RunAsync(progress, cancel.Token));
            DownloadValue.Text = Format(result.Download);
            UploadValue.Text = Format(result.Upload);
            PingValue.Text = result.Ping is { } ping ? $"{ping:0} ms" : "Ukjent";
            Status.Text = $"Ferdig {DateTime.Now:HH:mm}." + (result.Place == "" ? "" : $" Målt mot en server i {result.Place}.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { Status.Text = "Testen ble avbrutt."; }
        catch (IOException ex) { Status.Text = ex.Message; }
        catch (Exception ex) when (ex is HttpRequestException or WebSocketException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Status.Text = "Fikk ikke kontakt med måleserveren. Sjekk at internett virker, og prøv igjen.";
        }
        finally
        {
            running = null;
            StartButton.Content = "Start test";
            Busy.Visibility = Visibility.Hidden;
        }
    }

    static string Format(double mbps) => mbps < 10 ? $"{mbps:0.0} Mbit/s" : $"{mbps:0} Mbit/s";

    void PrivacyClick(object sender, RoutedEventArgs e) => Shell.Start("https://www.measurementlab.net/privacy/");
}
