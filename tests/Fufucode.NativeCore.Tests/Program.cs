using Fufucode.NativeCore.Tests;

// Explicit opt-in; the normal suite never contacts a model or times a benchmark.
if (args is ["--bench-grep"]) return await NativeTaskBench.MeasureGrepAsync();
if (args is ["--bench-grep-tree", var benchRoot, var benchArgs]) return await NativeTaskBench.MeasureGrepTreeAsync(benchRoot, benchArgs);
if (args is ["--live-subagent-handoff", var routerModel]) return await SubagentHandoffLiveProbe.RunAsync(routerModel);
if (args is ["--live-task-bench", var model, var sample] && int.TryParse(sample, out var seed) && seed >= 0)
    return await NativeTaskBench.RunLiveAsync(model, seed);

// Usage: dotnet run -- [--case NN|shared] [--all]
var requested = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--all")
    {
        requested.AddRange(Enumerable.Range(1, 20).Select(n => n.ToString("00")));
        requested.Add("shared");
        requested.Add("kernel");
        requested.Add("services");
        requested.Add("scheduler");
        requested.Add("scripts");
        requested.Add("csharp");
        requested.Add("sandbox");
        requested.Add("read");
        requested.Add("output");
        requested.Add("sources");
        requested.Add("microkernel");
        continue;
    }
    if (args[i] == "--case" && i + 1 < args.Length)
    {
        requested.Add(args[++i]);
        continue;
    }
    Console.Error.WriteLine($"Unknown argument: {args[i]}");
    return 2;
}
if (requested.Count == 0) requested.Add("12");

var implemented = new HashSet<string>(StringComparer.Ordinal)
{
    "01", "02", "03", "04", "05", "06", "07", "08", "09", "10", "11", "12", "13", "14", "15", "16", "17", "18", "19", "20", "shared", "kernel",
    "services",
    "scheduler",
    "scripts",
    "csharp",
    "sandbox",
    "read",
    "output",
    "sources",
    "microkernel",
};
var failures = 0;
var passed = new HashSet<string>(StringComparer.Ordinal);
foreach (var name in requested.Distinct(StringComparer.Ordinal))
{
    if (!implemented.Contains(name))
    {
        Console.Error.WriteLine(name is "03" or "06"
            ? $"CASE {name}: not implemented (pending final source)"
            : $"CASE {name}: unknown");
        failures++;
        continue;
    }

    var checks = new Checks();
    try
    {
        await RunCaseAsync(name, checks);
        passed.Add(name);
        Console.WriteLine($"CASE {name}: PASS ({checks.Passed} assertions)");
    }
    catch (Exception error)
    {
        failures++;
        Console.WriteLine($"CASE {name}: FAIL {error.Message}");
        Console.WriteLine(error);
    }
}

if (args.Contains("--all"))
{
    var cases = passed.Where(name => name != "shared").Count();
    if (cases < 20) failures = Math.Max(failures, 1);
}
return failures == 0 ? 0 : 1;

static Task RunCaseAsync(string name, Checks checks) => name switch
{
    "01" => Case01InvalidJsonTests.RunAsync(checks),
    "02" => Case02CompactionTests.RunAsync(checks),
    "03" => Case03PlanGuardTests.RunAsync(checks),
    "04" => Case04HandoffTests.RunAsync(checks),
    "06" => Case06TailBudgetTests.RunAsync(checks),
    "05" => Case05HistoryIdentityTests.RunAsync(checks),
    "07" => Case07FactoryChainTests.RunAsync(checks),
    "08" => Case08ForkHistoryTests.RunAsync(checks),
    "09" => Case09DispatcherLockTests.RunAsync(checks),
    "10" => Case10ShutdownTests.RunAsync(checks),
    "11" => Case11TimeoutTests.RunAsync(checks),
    "12" => SseBoundaryTests.RunAsync(checks),
    "13" => Case13LedgerTests.RunAsync(checks),
    "14" => Case14RoundRecorderTests.RunAsync(checks),
    "15" => Case15BatchEditTests.RunAsync(checks),
    "16" => Case16ReasoningTests.RunAsync(checks),
    "17" => Case17GrepEvidenceTests.RunAsync(checks),
    "18" => Case18SubagentEvidenceTests.RunAsync(checks),
    "19" => Case19CommandDirectoryTests.RunAsync(checks),
    "20" => Case20CacheRecordTests.RunAsync(checks),
    "shared" => RunSharedAsync(checks),
    "kernel" => KernelContractTests.RunAsync(checks),
    "services" => ServiceRegistryTests.RunAsync(checks),
    "scheduler" => ExecutionSchedulerTests.RunAsync(checks),
    "scripts" => ScriptLimitsTests.RunAsync(checks),
    "csharp" => DynamicCSharpTests.RunAsync(checks),
    "sandbox" => WindowsSandboxTests.RunAsync(checks),
    "read" => ReadToolTests.RunAsync(checks),
    "output" => OutputToolsTests.RunAsync(checks),
    "sources" => DynamicSourcesTests.RunAsync(checks),
    "microkernel" => KernelMicrokernelBoundaryTests.RunAsync(checks),
    _ => throw new InvalidOperationException("unknown case " + name),
};

static Task RunSharedAsync(Checks checks)
{
    GroupBoundaryTests.Run(checks);
    return Task.CompletedTask;
}
