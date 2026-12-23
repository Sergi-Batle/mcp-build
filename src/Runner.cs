using System.Security.Cryptography;
using System.Text;

namespace McpBuild;

// Cooperating CLI and server processes take a lease on every explicit step in a plan.
internal sealed class ProjectLocks : IDisposable
{
    private readonly List<FileStream> handles = [];

    public ProjectLocks(Step[] steps)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "mcp-build", "locks");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var step in steps)
            {
                string key = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? step.Path.ToUpperInvariant() : step.Path;
                string file = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".lock";
                try
                {
                    handles.Add(new FileStream(Path.Combine(root, file), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
                }
                catch (IOException)
                {
                    throw new ArgumentException($"Cannot lock project '{step.Project}'. Check for an overlapping run.");
                }
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var handle in handles) handle.Dispose();
    }
}

internal sealed class Runner(Catalog catalog) : IAsyncDisposable
{
    private readonly object sync = new();
    private readonly List<BuildRun> history = [];
    private bool stopping;

    public BuildRun Start(string[] projects, string target, string configuration, Action<LogLine>? progress = null)
    {
        if (configuration is not ("Debug" or "Release"))
            throw new ArgumentException("configuration must be Debug or Release.");
        var plan = catalog.Plan(projects, target);
        foreach (var step in plan)
            if (!File.Exists(step.Path)) throw new ArgumentException($"Missing project file for {step.Project}.");
        lock (sync)
        {
            if (stopping) throw new ArgumentException("Server is closing.");
            if (history.Count(r => !r.Completion.IsCompleted) >= 4)
                throw new ArgumentException("Four runs are already active.");
            var locks = new ProjectLocks(plan);
            var run = new BuildRun(plan, configuration);
            if (progress != null) run.Appended += progress;
            history.Add(run);
            if (history.Count > 32) history.RemoveAt(history.FindIndex(r => r.Completion.IsCompleted));
            _ = Task.Run(() => run.ExecuteAsync(locks));
            return run;
        }
    }

    public BuildRun Get(string runId)
    {
        lock (sync) return history.Find(r => r.Id == runId)
            ?? throw new ArgumentException("Unknown or expired runId for this server.");
    }

    public void Stop()
    {
        BuildRun[] active;
        lock (sync)
        {
            stopping = true;
            active = history.Where(r => !r.Completion.IsCompleted).ToArray();
        }
        foreach (var run in active) run.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        BuildRun[] active;
        lock (sync) active = history.ToArray();
        await Task.WhenAll(active.Select(r => r.Completion));
    }
}
