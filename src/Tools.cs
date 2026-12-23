using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpBuild;

[McpServerToolType]
internal sealed class Tools(Catalog catalog, Runner runner)
{
    private const string Projects = "One or more IDs from build_list_projects.";
    private const string Target = "build or test. Tests require explicit catalog permission.";
    private const string RunId = "ID returned by build_run on this connection.";

    internal static object Validate(Catalog catalog)
    {
        var projects = catalog.Projects;
        foreach (var project in projects)
            if (!File.Exists(project.Path)) throw new ArgumentException($"Missing project file for {project.Id}.");
        return new { valid = true, count = projects.Length };
    }

    [McpServerTool(Name = "build_list_projects", ReadOnly = true, OpenWorld = false)]
    [Description("List trusted projects, allowed targets and explicit dependencies for this session.")]
    public CallToolResult List() => Reply.From(catalog.Projects).Result();

    [McpServerTool(Name = "build_validate_catalog", ReadOnly = true, OpenWorld = false)]
    [Description("Check project files in the catalog validated at startup. Restart to load manifest edits.")]
    public CallToolResult ValidateCatalog() => Reply.From(Validate(catalog)).Result();

    [McpServerTool(Name = "build_plan", ReadOnly = true, OpenWorld = false)]
    [Description("Preview ordered steps and dependencies without running projects.")]
    public CallToolResult Plan([Description(Projects)] string[] projects, [Description(Target)] string target = "build")
        => Reply.From(catalog.Plan(projects, target)).Result();

    [McpServerTool(Name = "build_run", ReadOnly = false, Destructive = true, OpenWorld = true)]
    [Description("Execute trusted .NET projects. Wait with progress by default. Set waitForCompletion=false to get a runId immediately.")]
    public async Task<CallToolResult> Run([Description(Projects)] string[] projects,
        IProgress<ProgressNotificationValue> progress, CancellationToken token,
        [Description(Target)] string target = "build", [Description("Release or Debug")] string configuration = "Release",
        bool waitForCompletion = true)
    {
        token.ThrowIfCancellationRequested();
        Action<LogLine>? listener = waitForCompletion ? Reporter(progress) : null;
        var run = runner.Start(projects, target, configuration, listener);
        if (!waitForCompletion) return Reply.From(run.Snapshot()).Result();
        using var cancel = token.Register(run.Cancel);
        try { return Reply.From(await run.Completion).Result(); }
        finally { run.Appended -= listener; }
    }

    [McpServerTool(Name = "build_get_run", ReadOnly = true, OpenWorld = false)]
    [Description("Get the current state, completed steps and compiler errors for one run.")]
    public CallToolResult Get([Description(RunId)] string runId) => Reply.From(runner.Get(runId).Snapshot()).Result();

    [McpServerTool(Name = "build_get_log", ReadOnly = true, OpenWorld = false)]
    [Description("Read ordered log lines after a sequence number. Use next as the new cursor. Pages contain 1–200 lines.")]
    public CallToolResult Log([Description(RunId)] string runId, long after = 0, int limit = 50)
        => Reply.From(runner.Get(runId).Read(after, limit)).Result();

    [McpServerTool(Name = "build_wait_run", ReadOnly = true, OpenWorld = false)]
    [Description("Wait for a run to finish with progress. Cancelling this wait leaves the run active.")]
    public async Task<CallToolResult> Wait([Description(RunId)] string runId,
        IProgress<ProgressNotificationValue> progress, CancellationToken token)
    {
        var run = runner.Get(runId);
        var listener = Reporter(progress);
        run.Appended += listener;
        try { return Reply.From(await run.Completion.WaitAsync(token)).Result(); }
        finally { run.Appended -= listener; }
    }

    [McpServerTool(Name = "build_cancel", ReadOnly = false, Destructive = true, OpenWorld = false)]
    [Description("Stop only the selected run and wait for its process and project locks to be released.")]
    public async Task<CallToolResult> Cancel([Description(RunId)] string runId)
    {
        var run = runner.Get(runId);
        run.Cancel();
        return Reply.From(await run.Completion).Result();
    }

    private static Action<LogLine> Reporter(IProgress<ProgressNotificationValue> progress)
    {
        long last = 0;
        return line =>
        {
            long now = Environment.TickCount64;
            if (line.Stream != "event" && now - last < 1000) return;
            last = now;
            progress.Report(new ProgressNotificationValue
            {
                Progress = line.Sequence,
                Message = $"[{line.Project}] {line.Text[..Math.Min(300, line.Text.Length)]}"
            });
        };
    }
}
