using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;

namespace Fufucode.Cli;

/// <summary>
/// 扩展清单与启停。扩展从安装根 <c>ext/</c>（开发态 <c>out/ext/</c>）原地加载；
/// 若 <c>FumoHost</c> 正在运行则经宿主 RPC 立即收敛，否则直接写入 <c>extensions.json</c>。
/// </summary>
internal static class CliExtensionCommands
{
    public static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        var arguments = options.Arguments;
        var layout = new AppDataLayout(options.AppDataRoot);
        var catalog = ExtensionCatalog.ScanDefault();
        using var state = new ExtensionStateStore(layout.Root, watch: false);

        if (arguments.Count == 0 || string.Equals(arguments[0], "status", StringComparison.OrdinalIgnoreCase))
        {
            var rows = catalog.All.Select(package => new
            {
                package.Id,
                package.Manifest.Name,
                package.Manifest.Version,
                package.Manifest.Category,
                Enabled = state.IsEnabled(package.Manifest),
                Explicit = state.Explicit(package.Id),
                Cli = package.Manifest.IsOfferedOn(ExtensionFaces.Cli),
                package.Directory,
            }).ToArray();
            if (options.Json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new { roots = catalog.Roots, extensions = rows, errors = catalog.Errors }));
                return 0;
            }
            foreach (var row in rows)
                await output.WriteLineAsync($"{row.Id,-30} {row.Name,-24} {row.Version,-8} {(row.Enabled ? "on" : "off"),-3}{(row.Explicit is null ? "" : " (explicit)")}");
            foreach (var error in catalog.Errors)
                await output.WriteLineAsync($"! {error.Directory}: {error.Error}");
            return 0;
        }

        var verb = arguments[0].ToLowerInvariant();
        if (verb is "enable" or "disable" or "reset")
        {
            var id = arguments.Count > 1 ? arguments[1] : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException($"Usage: fufucode extensions {verb} <id>");
            var package = catalog.Find(id) ?? throw new ArgumentException($"Unknown extension '{id}'.");

            bool enabledNow;
            var hostUpdated = false;
            if (HostEndpointFile.Read(layout) is not null)
            {
                try
                {
                    var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-ext") { StartHost = false });
                    var snap = verb == "reset"
                        ? await client.ResetExtensionAsync(package.Id, cancellationToken).ConfigureAwait(false)
                        : await client.SetExtensionEnabledAsync(package.Id, verb == "enable", cancellationToken).ConfigureAwait(false);
                    var updated = snap.Extensions.FirstOrDefault(e => string.Equals(e.Id, package.Id, StringComparison.OrdinalIgnoreCase));
                    enabledNow = updated?.Enabled ?? (verb == "enable");
                    hostUpdated = true;
                }
                catch (HostUnavailableException)
                {
                    enabledNow = false;
                }
            }
            else
            {
                enabledNow = false;
            }

            if (!hostUpdated)
            {
                if (verb == "reset") state.Reset(package.Id);
                else state.SetEnabled(package.Id, verb == "enable");
                enabledNow = state.IsEnabled(package.Manifest);
            }

            await output.WriteLineAsync($"extension {package.Id}: {(enabledNow ? "on" : "off")}");
            return 0;
        }

        throw new ArgumentException("Usage: fufucode extensions [status] | enable <id> | disable <id> | reset <id>");
    }
}
