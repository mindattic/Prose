namespace Prose.Hub.Hosting;

/// <summary>
/// How the Hub is exposed. Local-only: bound to <c>http://127.0.0.1:5900</c>, anonymous, for the
/// Writer, Launcher, CLI and MCP on the same PC. (PRS-T1004 added a hosted, internet-facing mode;
/// PRS-T1417 removed it again now that Prose is local-only.)
/// </summary>
public static class HubHosting
{
    /// <summary>The address every local client uses; the Hub binds exactly this.</summary>
    public const string LocalBaseUrl = "http://127.0.0.1:5900";
}
