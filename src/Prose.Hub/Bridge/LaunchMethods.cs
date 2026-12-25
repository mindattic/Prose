using MindAttic.Components.Electron.Host;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The launch methods of the generated <see cref="IProseMethods"/> contract. The desktop app's own main process answers
/// them (src/Prose.Electron/src/main/launch.ts, PRS-T1561), because they start programs on the desktop. The Hub also
/// serves a browser page, which must never start one, so here each is refused.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    public Task<ProseDone> LaunchKdpPublishAsync(LaunchKdpPublishParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(DesktopOnly(ProseMethodNames.LaunchKdpPublish));

    public Task<ProseDone> LaunchCliAsync(LaunchCliParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(DesktopOnly(ProseMethodNames.LaunchCli));

    public Task<ProseDone> LaunchBrowserAsync(LaunchBrowserParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(DesktopOnly(ProseMethodNames.LaunchBrowser));

    private static HostMethodException DesktopOnly(string method) =>
        new(JsonRpcErrorCodes.Refused, $"{method} works only in the Prose desktop app.", new { method });
}
