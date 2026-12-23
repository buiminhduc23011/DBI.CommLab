using System.Diagnostics;
using System.IO;
using static DesktopApp;

internal static class OwnershipSmoke
{
    private static ProcessStartInfo Child(string root, string test)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No executable.");
        var start = new ProcessStartInfo(exe) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(OwnershipSmoke).Assembly.Location);
        start.ArgumentList.Add("--case");
        start.ArgumentList.Add(test);
        return start;
    }

    public static async Task Run(string name)
    {
        if (name != "ownership")
        {
            var nonce = Environment.GetEnvironmentVariable("COMMLAB_TREE_NONCE");
            Require(!string.IsNullOrEmpty(nonce) && File.ReadAllText(".owned") == nonce, "Expected owned fixture");
            if (name == "ownership-child")
            {
                using var grandchild = Process.Start(Child(Environment.CurrentDirectory, "ownership-leaf"))!;
                File.WriteAllText("pid", grandchild.Id.ToString());
                while (!File.Exists("stop")) await Task.Delay(25);
            }
            else await Task.Delay(TimeSpan.FromMinutes(1));
            return;
        }
        var fixture = Directory.CreateTempSubdirectory("CommLab-Tiến trình-");
        var root = fixture.FullName;
        try
        {
            var info = Child(root, "ownership-child");
            File.WriteAllText(Path.Combine(root, ".owned"), info.Environment["COMMLAB_TREE_NONCE"] = Guid.NewGuid().ToString("N"));
            Process leaf;
            using (var tree = OwnedDesktop.Start(info))
            {
                var clock = Stopwatch.StartNew();
                var file = Path.Combine(root, "pid");
                while (!File.Exists(file) || new FileInfo(file).Length == 0)
                {
                    Require(clock.Elapsed < SmokeTime.Start && !tree.Process.HasExited, "Grandchild did not start");
                    await Task.Delay(50);
                }
                leaf = Process.GetProcessById(int.Parse(File.ReadAllText(file)));
                var ids = tree.Pids();
                Require(ids.Contains(tree.Process.Id) && ids.Contains(leaf.Id) && !ids.Contains(Environment.ProcessId),
                    "Job did not account for child and grandchild");
                File.WriteAllText(Path.Combine(root, "stop"), "");
                Require(tree.Process.WaitForExit(SmokeTime.Close) && tree.Process.ExitCode == 0, "Parent exit");
                Require(!tree.Empty && !leaf.HasExited, "Orphan was overlooked");
            }
            using (leaf) Require(leaf.WaitForExit(SmokeTime.Close), "Descendant survived job disposal");
            Console.WriteLine("Child and grandchild accounted for, orphan reclaimed.");
        }
        finally
        {
            var timer = Stopwatch.StartNew();
            for (;;)
            {
                try { fixture.Delete(true); break; }
                catch (IOException) when (timer.Elapsed < SmokeTime.Close) { await Task.Delay(50); }
            }
        }
    }
}
