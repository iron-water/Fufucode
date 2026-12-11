using FuFuCode.Core;

static string FindRepoRoot()
{
    foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return dir.FullName;
    }
    throw new InvalidOperationException("Cannot locate repository root (FuFuCode.sln).");
}
var root = FindRepoRoot();
// The host that runs this test: <dotnet root>/shared/Microsoft.NETCore.App/<version>/ is the runtime directory.
var dotnet = Path.Combine(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..")),
    OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
if (args.Contains("--cli-ui-only")) { await CliTests.RunUiAsync(root); return; }
if (args.Contains("--cli-contract-only")) { await CliTests.RunContractsAsync(root); return; }
if (args.Contains("--cli-only")) { await CliTests.RunAsync(root, dotnet); await CliUpdateTests.RunAsync(); return; }
if (args.Contains("--a13-only")) { await A13ContractTests.RunAsync(root); return; }
if (args.Contains("--adoption-only")) { SessionAdoptionTests.Run(root); ReviewRegressionTests.Run(root); return; }
if (args.Contains("--import-only")) { ClaudeImportTests.Run(root); return; }
if (args.Contains("--review-fixes-only")) { ReviewRegressionTests.Run(root); return; }
if (args.Contains("--settings-only")) { await SettingsAndDiagnosticsTests.RunSettingsAsync(root); return; }
if (args.Contains("--update-only")) { await CliUpdateTests.RunAsync(); return; }
HistoryMappingTests.Run();
ClaudeImportTests.Run(root);
SessionAdoptionTests.Run(root);
ReviewRegressionTests.Run(root);
await CliTests.RunAsync(root, dotnet);
await CliUpdateTests.RunAsync();
await A13ContractTests.RunAsync(root);
await SettingsAndDiagnosticsTests.RunAsync(root);
