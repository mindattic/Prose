using Microsoft.Extensions.Configuration;
using Prose.Hub;

namespace Prose.UnitTests;

/// <summary>
/// PRS-T129: the Hub stops itself once no Prose session has been open for the idle window,
/// and never while a client process, an in-flight request or a DCM run is still there.
/// </summary>
[TestFixture]
public class HubIdleShutdownTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private static readonly DateTime Now = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void ShutsDown_WhenEverySignalHasBeenIdleForTheWholeWindow() =>
        Assert.That(HubIdleShutdown.ShouldShutDown(Window, false, 0, false, Now - Window, Now), Is.True);

    [Test]
    public void StaysUp_BeforeTheWindowHasElapsed() =>
        Assert.That(HubIdleShutdown.ShouldShutDown(Window, false, 0, false, Now - TimeSpan.FromMinutes(4), Now), Is.False);

    [Test]
    public void StaysUp_WhileAProseClientProcessIsRunning() =>
        Assert.That(HubIdleShutdown.ShouldShutDown(Window, true, 0, false, Now - TimeSpan.FromHours(1), Now), Is.False);

    [Test]
    public void StaysUp_WhileARequestIsInFlight() =>
        Assert.That(HubIdleShutdown.ShouldShutDown(Window, false, 1, false, Now - TimeSpan.FromHours(1), Now), Is.False);

    [Test]
    public void StaysUp_WhileADcmRunIsActive() =>
        Assert.That(HubIdleShutdown.ShouldShutDown(Window, false, 0, true, Now - TimeSpan.FromHours(1), Now), Is.False);

    [Test]
    public void ZeroWindow_DisablesIdleShutdown() =>
        Assert.That(HubIdleShutdown.ShouldShutDown(TimeSpan.Zero, false, 0, false, Now - TimeSpan.FromDays(1), Now), Is.False);

    [TestCase(null, 5)]
    [TestCase("12", 12)]
    [TestCase("0", 0)]
    [TestCase("-3", 0)]
    public void ReadWindow_DefaultsToFiveMinutes_AndClampsNegativeToOff(string? configured, int expectedMinutes)
    {
        var values = new Dictionary<string, string?>();
        if (configured != null) values[HubIdleShutdown.ConfigKey] = configured;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        Assert.That(HubIdleShutdown.ReadWindow(config), Is.EqualTo(TimeSpan.FromMinutes(expectedMinutes)));
    }

    [Test]
    public void ClientProcesses_IncludeTheMcpServerEveryClaudeSessionRuns() =>
        Assert.That(HubIdleShutdown.ClientProcessNames, Does.Contain("Prose.Mcp").And.Contain("Writer"));

    // PRS-T1714: a MindAttic CliLite on Prose keeps the Hub up while its claude.exe (and Prose.Mcp) is parked between answers.
    [TestCase(@"D:\Projects\MindAttic\Prose", true)]
    [TestCase("D:/Projects/MindAttic/Prose/src/Prose.Hub", true)]
    [TestCase(@"D:\Projects\MindAttic\prose", true)]
    [TestCase(@"D:\Projects\MindAttic\Prose.Wiki", false)]
    [TestCase(@"D:\Projects\MindAttic\IdiotProof", false)]
    public void IsProseFolder_MatchesTheRepoAndAnythingInsideIt(string folder, bool expected) =>
        Assert.That(HubIdleShutdown.IsProseFolder(folder), Is.EqualTo(expected));

    [Test]
    public void CliLiteOpenOnProse_TrueWhenALiveChatHostListsAProseChat()
    {
        var file = WriteOpenChats(4242, @"D:\Projects\MindAttic\IdiotProof", @"D:\Projects\MindAttic\Prose");
        Assert.That(HubIdleShutdown.CliLiteOpenOnProse(file, pid => pid == 4242 ? HostStarted : null), Is.True);
    }

    [Test]
    public void CliLiteOpenOnProse_FalseWhenTheChatHostThatWroteItIsGone()
    {
        var file = WriteOpenChats(4242, @"D:\Projects\MindAttic\Prose");
        Assert.That(HubIdleShutdown.CliLiteOpenOnProse(file, _ => null), Is.False);
    }

    [Test]
    public void CliLiteOpenOnProse_FalseWhenThePidWasReusedAfterTheFileWasWritten()
    {
        var file = WriteOpenChats(4242, @"D:\Projects\MindAttic\Prose");
        Assert.That(HubIdleShutdown.CliLiteOpenOnProse(file, _ => ChatsWritten.AddHours(1)), Is.False);
    }

    [Test]
    public void CliLiteOpenOnProse_FalseWithNoProseChatOrNoFileOrABadOne()
    {
        Assert.That(HubIdleShutdown.CliLiteOpenOnProse(WriteOpenChats(1, @"D:\Projects\MindAttic\IdiotProof"), _ => HostStarted), Is.False);
        Assert.That(HubIdleShutdown.CliLiteOpenOnProse(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"), _ => HostStarted), Is.False);
        var bad = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(bad, "{ not json");
        Assert.That(HubIdleShutdown.CliLiteOpenOnProse(bad, _ => HostStarted), Is.False);
    }

    private static readonly DateTime ChatsWritten = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime HostStarted = ChatsWritten.AddHours(-1);

    private static string WriteOpenChats(int pid, params string[] folders)
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var chats = folders.Select((f, i) => new { chatId = $"c{i}", cwd = f, provider = "Lite", login = "a@b" });
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { pid, at = ChatsWritten, chats }));
        return file;
    }
}
