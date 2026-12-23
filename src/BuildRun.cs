using System.Text.RegularExpressions;

namespace McpBuild;

internal sealed record LogLine(long Sequence, string Project, string Stream, string Text);
internal sealed record Diagnostic(string Project, string Code, string Message);
internal sealed record StepResult(string Project, string Target, int ExitCode);
internal sealed record Summary(string RunId, string Status, string Configuration, DateTimeOffset Started,
    DateTimeOffset? Finished, string? CurrentProject, int StepCount, StepResult[] Steps, Diagnostic[] Errors,
    string? Failure, long LastSequence);

internal sealed class BuildRun(Step[] plan, string configuration)
{
    private readonly object sync = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource<Summary> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<StepResult> steps = [];
    private readonly Queue<LogLine> log = [];
    private readonly List<Diagnostic> errors = [];
    private readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    private static readonly Regex CompilerError = new(@"\berror\s+([A-Z]+\d+)\s*:\s*(.*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private int characters;
    private long sequence;
    private string status = "running";
    private string? current;
    private DateTimeOffset? finished;
    private string? failure;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public Task<Summary> Completion => completion.Task;
    public CancellationToken Token => cancellation.Token;
    public event Action<LogLine>? Appended;

    public Summary Snapshot()
    {
        lock (sync) return new(Id, status, configuration, started, finished, current, plan.Length,
            steps.ToArray(), errors.ToArray(), failure, sequence);
    }

    public object Read(long after, int limit)
    {
        if (after < 0 || limit is < 1 or > 200)
            throw new ArgumentException("after must be nonnegative and limit must be 1–200.");
        lock (sync)
        {
            var lines = log.Where(x => x.Sequence > after).Take(limit).ToArray();
            long next = lines.LastOrDefault()?.Sequence ?? after;
            return new { runId = Id, lines, next, hasMore = next < sequence,
                dropped = log.Count != 0 && after < log.Peek().Sequence - 1 };
        }
    }

    public void Append(string project, string stream, string text)
    {
        if (text.Length == 0) return;
        if (text.Length > 4096) text = text[..4095] + "…";
        lock (sync)
        {
            var line = new LogLine(++sequence, project, stream, text);
            log.Enqueue(line);
            characters += text.Length;
            while (log.Count > 2000 || characters > 256 * 1024)
                characters -= log.Dequeue().Text.Length;
            if (errors.Count < 20 && CompilerError.Match(text) is { Success: true } match)
            {
                var error = new Diagnostic(project, match.Groups[1].Value, text);
                if (!errors.Contains(error)) errors.Add(error);
            }
            // A closed progress channel must never prevent completion or lock release.
            try { Appended?.Invoke(line); }
            catch (Exception) { /* Observers are best-effort. */ }
        }
    }

    public void Cancel()
    {
        lock (sync)
        {
            if (status != "running") return;
            status = "cancelling";
            cancellation.Cancel();
        }
    }

    public async Task ExecuteAsync(ProjectLocks leases)
    {
        string final = "succeeded";
        string? reason = null;
        try
        {
            foreach (var step in plan)
            {
                Token.ThrowIfCancellationRequested();
                lock (sync) current = step.Project;
                Append(step.Project, "event", $"Starting {step.Target} ({configuration})");
                var code = await DotNet.RunAsync(step, configuration, this);
                lock (sync) steps.Add(new(step.Project, step.Target, code));
                Token.ThrowIfCancellationRequested();
                Append(step.Project, "event", $"Exited with code {code}");
                if (code != 0)
                {
                    final = "failed";
                    reason = $"{step.Project} exited with code {code}.";
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { final = "cancelled"; }
        catch (Exception ex) { final = "failed"; reason = ex.Message; }
        finally
        {
            leases.Dispose();
            lock (sync)
            {
                if (Token.IsCancellationRequested) final = "cancelled";
                status = final;
                failure = reason;
                finished = DateTimeOffset.UtcNow;
                Append(current ?? "", "event", reason ?? final);
                current = null;
                completion.SetResult(Snapshot());
                cancellation.Dispose();
            }
        }
    }
}
