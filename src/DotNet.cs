using System.Diagnostics;
using System.Text;

namespace McpBuild;

internal static class DotNet
{
    public static async Task<int> RunAsync(Step step, string configuration, BuildRun run)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(step.Path)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { step.Target, step.Path, "--configuration", configuration, "--nologo",
            "--disable-build-servers", "-p:UseSharedCompilation=false" })
            info.ArgumentList.Add(arg);
        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["MSBUILDTERMINALLOGGER"] = "off";

        run.Token.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Failed to start dotnet.");
        child.StandardInput.Close();
        using var drain = new CancellationTokenSource();
        var output = Task.WhenAll(Pump(child.StandardOutput, "stdout"), Pump(child.StandardError, "stderr"));
        try
        {
            await child.WaitForExitAsync(run.Token);
        }
        catch (OperationCanceledException)
        {
            // The Process handle belongs to this step. Never target a compiler by name.
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (child.HasExited) { }
            await child.WaitForExitAsync();
            throw;
        }
        finally
        {
            // Detached descendants can hold copies of the pipes after dotnet exits.
            drain.CancelAfter(TimeSpan.FromSeconds(3));
            try { await output; }
            catch (OperationCanceledException) when (drain.IsCancellationRequested)
            {
                run.Append(step.Project, "event", "Output pipe remained open after process exit.");
            }
        }
        return child.ExitCode;

        async Task Pump(StreamReader reader, string stream)
        {
            // Bound even the memory used by a single unterminated line.
            var buffer = new char[2048];
            var line = new StringBuilder();
            int length;
            while ((length = await reader.ReadAsync(buffer.AsMemory(), drain.Token)) != 0)
            {
                for (int i = 0; i < length; i++)
                {
                    if (buffer[i] is '\n' or '\r')
                    {
                        if (line.Length > 0) run.Append(step.Project, stream, line.ToString());
                        line.Clear();
                    }
                    else if (line.Length <= 4096) line.Append(buffer[i]);
                }
            }
            if (line.Length > 0) run.Append(step.Project, stream, line.ToString());
        }
    }
}
