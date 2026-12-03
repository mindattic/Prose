using System.Diagnostics;
using System.IO;
using System.Windows;
using Prose.Writer; // HubProcess, linked into this project

namespace Prose.Launcher;

/// <summary>
/// Picks one of the Prose apps and makes sure the Hub is up before handing over. Everything here
/// deploys side by side into one folder, so the apps are found relative to this executable rather
/// than by an absolute path.
/// </summary>
public partial class MainWindow : Window
{
    private static string Here => AppContext.BaseDirectory;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await RefreshHubStatusAsync();
    }

    private async Task RefreshHubStatusAsync()
    {
        if (await HubProcess.IsHealthyAsync())
        {
            HubStatus.Text = $"Prose Hub is running at {HubProcess.BaseUrl}.";
            return;
        }

        HubStatus.Text = HubProcess.FindHubExe() is null
            ? "Prose Hub is not running, and Hub.exe was not found. Deploy it first."
            : "Prose Hub is not running — it will be started when you open an app.";
    }

    private async Task<bool> EnsureHubAsync()
    {
        var progress = new Progress<string>(s => HubStatus.Text = s);
        try
        {
            await HubProcess.EnsureRunningAsync(progress);
            return true;
        }
        catch (Exception ex)
        {
            HubStatus.Text = ex.Message;
            return false;
        }
    }

    private async void OpenWriter(object sender, RoutedEventArgs e)
    {
        // The Writer starts the Hub itself, but doing it here keeps the waiting on this window
        // instead of behind a splash that has already replaced it.
        if (!await EnsureHubAsync()) return;
        if (!Launch("Writer.exe")) return;
        Close();
    }

    /// <summary>KdpPublish's own deploy location — decoupled into its own repo
    /// (github.com/mindattic/KdpPublish) 2026-10-04, with its own deploy pipeline publishing
    /// standalone rather than side by side with this app under <see cref="Here"/>: the one flat
    /// Release copy at &lt;Release folder&gt;\KdpPublish that the KdpPublish repo's /release installs.</summary>
    private static string KdpPublishDir => Path.Combine(ReleaseFolder(), "KdpPublish");

    /// <summary>The machine's Release folder (MAT-T550): MINDATTIC_RELEASE, else setup.json's
    /// ReleaseFolder, else &lt;Temp folder&gt;\Apps — the same chain as the workspace's paths.ps1.</summary>
    private static string ReleaseFolder()
    {
        var env = Environment.GetEnvironmentVariable("MINDATTIC_RELEASE");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        string? temp = Environment.GetEnvironmentVariable("MINDATTIC_TEMP");
        var setup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"MindAttic\Setup\setup.json");
        try
        {
            if (File.Exists(setup))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(setup));
                if (doc.RootElement.TryGetProperty("ReleaseFolder", out var r) && r.GetString() is { Length: > 0 } release)
                    return release;
                if (string.IsNullOrWhiteSpace(temp) && doc.RootElement.TryGetProperty("TempFolder", out var t))
                    temp = t.GetString();
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException) { }
        return Path.Combine(string.IsNullOrWhiteSpace(temp) ? @"R:\" : temp, "Apps");
    }

    private async void OpenKdp(object sender, RoutedEventArgs e)
    {
        if (!await EnsureHubAsync()) return;
        var target = Path.Combine(KdpPublishDir, "KdpPublish.exe");
        if (!File.Exists(target))
        {
            HubStatus.Text = $"KdpPublish is not deployed in {KdpPublishDir}. Deploy it from the KdpPublish repo (/release).";
            return;
        }
        Process.Start(new ProcessStartInfo(target) { WorkingDirectory = KdpPublishDir, UseShellExecute = true });
        Close();
    }

    private const string RepoDir = @"D:\Projects\MindAttic\Prose";

    private async void OpenCli(object sender, RoutedEventArgs e)
    {
        // The session's MCP tools talk to the Hub, so it has to be up before Claude Code starts.
        if (!await EnsureHubAsync()) return;
        if (!Directory.Exists(RepoDir))
        {
            HubStatus.Text = $"{RepoDir} does not exist.";
            return;
        }

        // Windows Terminal when it is installed; a plain PowerShell window otherwise.
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{RepoDir}\" claude") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Process.Start(new ProcessStartInfo("powershell.exe", "-NoExit -Command claude")
            {
                WorkingDirectory = RepoDir,
                UseShellExecute = true,
            });
        }
    }

    private async void OpenHubDashboard(object sender, RoutedEventArgs e)
    {
        if (!await EnsureHubAsync()) return;
        Process.Start(new ProcessStartInfo($"{HubProcess.BaseUrl}/app") { UseShellExecute = true });
    }

    private bool Launch(string exeName)
    {
        var path = Path.Combine(Here, exeName);
        if (!File.Exists(path))
        {
            HubStatus.Text = $"{exeName} is not in {Here}. Deploy it with run.ps1 in the Prose repository.";
            return false;
        }

        Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = true });
        return true;
    }
}
