using System.Text.Json;
using Fufucode.Core.Extensions;

namespace Fufucode.Cli;

/// <summary>
/// 扩展清单与启停。扩展从安装根 <c>ext/</c>（开发态 <c>out/ext/</c>）原地加载；
/// 这里只读清单、改显式启停，不安装载荷。
/// </summary>
internal static class CliExtensionCommands
{
    public static Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        var arguments = options.Arguments;
        var catalog = ExtensionCatalog.ScanDefault();
        using var state = new ExtensionStateStore(new Fufucode.Core.AppDataLayout(options.AppDataRoot).Root, watch: false);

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
                output.WriteLine(JsonSerializer.Serialize(new { roots = catalog.Roots, extensions = rows, errors = catalog.Errors }));
                return Task.FromResult(0);
            }
            foreach (var row in rows)
                output.WriteLine($"{row.Id,-30} {row.Name,-24} {row.Version,-8} {(row.Enabled ? "on" : "off"),-3}{(row.Explicit is null ? "" : " (explicit)")}");
            foreach (var error in catalog.Errors)
                output.WriteLine($"! {error.Directory}: {error.Error}");
            return Task.FromResult(0);
        }

        var verb = arguments[0].ToLowerInvariant();
        if (verb is "enable" or "disable" or "reset")
        {
            var id = arguments.Count > 1 ? arguments[1] : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException($"Usage: fufucode extensions {verb} <id>");
            var package = catalog.Find(id) ?? throw new ArgumentException($"Unknown extension '{id}'.");
            if (verb == "reset") state.Reset(package.Id);
            else state.SetEnabled(package.Id, verb == "enable");
            output.WriteLine($"extension {package.Id}: {(state.IsEnabled(package.Manifest) ? "on" : "off")}");
            return Task.FromResult(0);
        }

        throw new ArgumentException("Usage: fufucode extensions [status] | enable <id> | disable <id> | reset <id>");
    }
}
