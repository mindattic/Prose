using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MindAttic.Log;
using MindAttic.Log.Extensions;
using Serilog;
using Serilog.Events;
using Prose.Core.Extensions;
using Prose.Core.Interfaces;
using Prose.Core.Services;
using Prose.Mcp;

// ── Prose MCP server ─────────────────────────────────────────────────
// Exposes the canon (characters, places, factions, books, motifs,
// literary rules) plus the semantic index as Model Context Protocol tools so
// Claude (Desktop / Code / API clients) can call into the world without the
// caller copy-pasting JSON blobs into the prompt.
//
// Stdio transport — the standard MCP wire format. Launched per-session by the
// client (see README.md for Claude Desktop / Code config).
//
// Toggle: this server only runs when a client launches it. Remove or comment
// out the entry in claude_desktop_config.json / ~/.claude.json to fall back to
// chat-only behaviour without the canon tools.
//
// Voice preservation: every tool here is read-mostly and *returns data* —
// nothing in this server generates prose. The caller (Claude, in conversation)
// stays the single author; tools just give it better context.
// ────────────────────────────────────────────────────────────────────────────

// LAMP (PRS-T829): Legion resolves keys as app "Prose" in MindAttic Vault.
MindAttic.Legion.MindAtticCredentialStore.AppId = ProseSettings.AppId;
if (SettingsService.TryRunManifestCommand(args)) return;

// ── Doc export mode ──────────────────────────────────────────────────────────
// `--export-tools [path]` reflects over this assembly's [McpServerTool] methods
// and writes the generated tool reference (default docs/MCP_TOOLS.md), then exits
// WITHOUT starting the server, the DB, or logging. Keeps the doc drift-free.
if (args.Contains("--export-tools"))
{
    var idx = Array.IndexOf(args, "--export-tools");
    var outPath = (idx + 1 < args.Length && !args[idx + 1].StartsWith("--")) ? args[idx + 1] : "docs/MCP_TOOLS.md";
    var n = Prose.Mcp.ToolDocGenerator.Generate(outPath);
    Console.Error.WriteLine($"[export-tools] Wrote {n} tools to {Path.GetFullPath(outPath)}");
    return;
}

// Logs go to a file under the canon root's logs/ directory — stdout is reserved
// for the MCP wire protocol, so anything written there breaks the transport.
var settings = new SettingsService();
var paths = new FileSystemPathProvider(settings);
var logPath = Path.Combine(paths.LogDir, "mcp-.txt");

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .WriteTo.File(
        logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        shared: true)
    .WriteToMindAtticLog(new MindAtticLogOptions
    {
        Application = "Prose.Mcp",
        DbPath = MindAttic.Vault.Paths.VaultPaths.LoggingDbPath("Prose.Mcp"),
        RetainedDays = 7,
    })
    .CreateLogger();

// Multi-universe: honor a `--universe <slug>` arg (and the PROSE_UNIVERSE env var)
// so an MCP session can target GLMZ or Scry independently of other processes
// (SS-LAW-15). A switch_universe tool can also change it mid-session.
UniverseBootstrap.RequestedSlug ??= UniverseBootstrap.ParseSlug(args);

// Fail-closed Hub dependency (Phase 2, explicit user decision): "the hub is running, Prose is
// working; hub goes down, Prose is down." No tool runs without a healthy Hub — no silent fallback to
// each tool holding its own in-process Core service copy. The gate sits on each tool call (the call
// filter below), not here before the handshake (PRS-T1540): Claude Code starts this server while the
// SessionStart hook is still starting the Hub, gives it 30 s to answer, and a cold Hub takes longer.
// A server that misses the handshake is gone for the whole session; one that answers it waits for the
// Hub on its first call instead.
var hubReady = 0;

var builder = Host.CreateApplicationBuilder(args);

// Route the framework log pipeline through Serilog (file-only, no console).
builder.Logging.ClearProviders();
builder.Logging.AddSerilog();

// All Core services — repositories, SemanticIndexService,
// AuthoredMotifRegistry, WritingQualityService, etc.
builder.Services.AddProseServices();

// Thin HTTP client for the Prose Hub (src/Prose.Hub) - the standalone always-on process
// holding the resident graph/DCM state. Used by HubTools for graph mutations (link_entities)
// and snapshots that should reflect the Hub's single shared copy rather than this process's
// own in-memory UniverseGraphService instance.
// Timeout override: the default HttpClient.Timeout (100s) is shorter than several Hub-forwarded
// tools (full-battery audits, review panels) — an unhandled TaskCanceledException would
// otherwise surface as an opaque tool failure instead of a clean "still running" message.
// Portable-writing-service plan, Phase 1: attach the shared Hub API key (from the same
// Settings.json `settings` already loaded above for logging) so calls into the Hub's protected
// endpoints (mcp-invoke among them) authenticate automatically — nothing to configure by hand
// for the common single-machine case.
builder.Services.AddHttpClient("ProseHub", c =>
{
    c.BaseAddress = new Uri("http://127.0.0.1:5900/");
    c.Timeout = TimeSpan.FromMinutes(30);
    if (!string.IsNullOrEmpty(settings.HubApiKey)) c.DefaultRequestHeaders.Add("X-Prose-Key", settings.HubApiKey);
});
builder.Services.AddSingleton<HubInvoker>();

// MCP server with stdio transport. WithToolsFromAssembly scans this assembly
// for [McpServerToolType] classes and registers each [McpServerTool] method.
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    // PRS-T914: one per-call `universe` argument for every tool, so a write never depends on the
    // process-wide switch_universe that concurrent subagents flip. The list filter advertises the
    // argument on each tool that does not already declare it; the call filter captures it into
    // HubInvoker.CallUniverse, which HubInvoker.InvokeAsync forwards to the Hub as the explicit scope.
    .WithRequestFilters(f =>
    {
        f.AddListToolsFilter(next => async (ctx, ct) =>
        {
            var result = await next(ctx, ct);
            foreach (var tool in result.Tools)
            {
                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(tool.InputSchema.GetRawText()) as System.Text.Json.Nodes.JsonObject;
                    if (node is null) continue;
                    var props = node["properties"] as System.Text.Json.Nodes.JsonObject;
                    if (props is null) { props = new(); node["properties"] = props; }
                    if (props.ContainsKey("universe")) continue;
                    props["universe"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Universe slug this call targets (e.g. 'gospel', 'glmz'). ALWAYS pass it on writes: switch_universe is shared by every agent on this MCP server, so omitting it uses whichever universe another caller last switched to.",
                    };
                    tool.InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(node);
                }
                catch { /* leave this tool's schema as declared */ }
            }
            return result;
        });
        f.AddCallToolFilter(next => async (ctx, ct) =>
        {
            if (Volatile.Read(ref hubReady) == 0)
            {
                string? hubError = null;
                var reached = await Task.Run(() => HubGate.TryReach(HubGate.DefaultBaseUrl, HubGate.McpStartupWait, out hubError), ct);
                if (!reached)
                    throw new ModelContextProtocol.McpException(
                        $"{hubError} Start it with: powershell -NoProfile -File run.ps1 -Apps Hub -Start Hub (from the Prose repo root).");
                Volatile.Write(ref hubReady, 1);
            }
            string? slug = null;
            if (ctx.Params?.Arguments is { } a && a.TryGetValue("universe", out var u)
                && u.ValueKind == System.Text.Json.JsonValueKind.String)
                slug = u.GetString();
            HubInvoker.CallUniverse.Value = string.IsNullOrWhiteSpace(slug) ? null : slug;
            try { return await next(ctx, ct); }
            finally { HubInvoker.CallUniverse.Value = null; }
        });
    });

var mcpHost = builder.Build();
// Construct the universe context up front so canon reads are scoped to the
// requested universe (--universe / PROSE_UNIVERSE) from the first tool call.
mcpHost.Services.GetRequiredService<IUniverseContext>();
await mcpHost.RunAsync();
