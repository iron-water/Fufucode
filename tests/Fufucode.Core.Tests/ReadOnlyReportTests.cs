using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Fufucode.Core;

internal static class ReadOnlyReportTests
{
    public static async Task RunAsync(string root)
    {
        // Outside the source worktree: Git discovery would otherwise inherit its ancestor repository.
        var stage = Path.Combine(Path.GetTempPath(), "fufucode-a8-contract-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(stage, "project space"); Directory.CreateDirectory(project);
        var records = new List<object>();
        async Task<(int Code, JsonElement Json, string Error)> Run(string[] command, string? session = null, string? work = null, string? data = null)
        {
            using var output = new StringWriter(); using var error = new StringWriter();
            var savedOut = Console.Out; var savedError = Console.Error;
            var args = new List<string> { "--project", work ?? project, "--app-data", data ?? Path.Combine(stage, "data"), "--json" };
            if (session is not null) { args.Add("--session"); args.Add(session); }
            args.AddRange(command); int code;
            try { Console.SetOut(output); Console.SetError(error); code = await Fufucode.Cli.Program.Main(args.ToArray()); }
            finally { Console.SetOut(savedOut); Console.SetError(savedError); }
            var text = output.ToString();
            records.Add(new { command = args, exitCode = code, stdout = text, stderr = error.ToString() });
            return (code, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), error.ToString());
        }
        static void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine("PASS " + name); }
        async Task Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-C", project }.Concat(args)) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync(); await output;
            if (child.ExitCode != 0) throw new Exception(await error);
            await error;
        }
        static byte[] Fingerprint(string path) => SHA256.HashData(File.ReadAllBytes(path));
        try
        {
            var absent = await Run(["usage", "show"]);
            Check(absent.Code == 0 && absent.Json.GetProperty("report").GetProperty("session").GetProperty("totalTokens").GetProperty("value").ValueKind == JsonValueKind.Null &&
                !Directory.Exists(Path.Combine(stage, "data")), "A8 empty read-only usage preserves unknown and creates no metadata");
            var nongit = await Run(["changes", "list"]);
            Check(nongit.Code == 3 && !nongit.Json.GetProperty("report").GetProperty("available").GetBoolean(),
                "A8 no Git repository is unavailable, not a successful empty diff");
            // New isolated fixture only: no commit/merge/push, never initialize the source repository.
            await Git("init", "--quiet");
            var empty = await Run(["changes", "list"]);
            Check(empty.Code == 0 && empty.Json.GetProperty("report").GetProperty("files").GetArrayLength() == 0,
                "A8 empty Git worktree remains distinguishable from unavailable");
            var textName = "new file 中文.txt";
            await File.WriteAllTextAsync(Path.Combine(project, textName), "written");
            await File.WriteAllBytesAsync(Path.Combine(project, "deleted.bin"), [1, 0, 2]);
            await Git("add", "--", "deleted.bin");
            File.Delete(Path.Combine(project, "deleted.bin"));
            await File.WriteAllBytesAsync(Path.Combine(project, "new.bin"), [3, 0, 4]);
            var index = Path.Combine(project, ".git", "index"); var beforeIndex = Fingerprint(index);
            var workspace = await Run(["changes", "list"]);
            var files = workspace.Json.GetProperty("report").GetProperty("files").EnumerateArray().ToArray();
            Check(workspace.Code == 0 && files.Any(f => f.GetProperty("path").GetString() == textName && f.GetProperty("isNew").GetBoolean() && !f.GetProperty("isBinary").GetBoolean()) &&
                files.Any(f => f.GetProperty("path").GetString() == "new.bin" && f.GetProperty("isBinary").GetBoolean()) &&
                files.Any(f => f.GetProperty("path").GetString() == "deleted.bin" && f.GetProperty("isDeleted").GetBoolean() && f.GetProperty("isBinary").GetBoolean()) &&
                beforeIndex.SequenceEqual(Fingerprint(index)), "A8 Git ranges preserve Unicode/new/deleted/binary flags without modifying index");
        }
        finally { await File.WriteAllTextAsync(Path.Combine(stage, "report.json"), JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true })); Console.WriteLine("A8 artifacts: " + stage); }
    }
}
