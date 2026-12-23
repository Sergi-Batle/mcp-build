using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpBuild;

internal sealed record Reply(bool Ok, object? Data, string? Error = null)
{
    private static readonly JsonSerializerOptions Settings = new(JsonSerializerDefaults.Web);

    public static Reply From(object data) => data is Summary { Status: "failed" } run
        ? new(false, data, run.Failure) : new(true, data);
    public string Json() => JsonSerializer.Serialize(this, Settings);

    public CallToolResult Result()
    {
        var json = JsonSerializer.SerializeToElement(this, Settings);
        return new CallToolResult
        {
            IsError = !Ok,
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }
}

internal static class Server
{
    public static async Task RunAsync(Catalog catalog, Runner runner, CancellationToken token)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // The SDK logs a normally cancelled tools/call with a warning and stack trace.
        builder.Logging.AddFilter("ModelContextProtocol.Server.McpServer", LogLevel.Error);
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton(runner);
        builder.Services.AddMcpServer(options => options.ServerInfo = new Implementation
            { Name = "mcp-build", Version = "0.1.0" })
            .WithStdioServerTransport()
            .WithTools<Tools>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(ValidateArguments));

        var host = builder.Build();
        using var shutdown = host.Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStopping.Register(runner.Stop);
        await host.RunAsync(token);
    }

    private static McpRequestHandler<CallToolRequestParams, CallToolResult> ValidateArguments(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, token) =>
    {
        if (context.MatchedPrimitive is not McpServerTool tool) return await next(context, token);
        var schema = tool.ProtocolTool.InputSchema;
        var args = context.Params?.Arguments;
        if (args != null)
            foreach (var (key, value) in args)
                if (value.ValueKind == JsonValueKind.Null || !schema.TryGetProperty("properties", out var props) ||
                    !props.TryGetProperty(key, out _))
                    return new Reply(false, null, "Unknown or null argument. Check the tool schema.").Result();
        if (schema.TryGetProperty("required", out var required))
            foreach (var key in required.EnumerateArray())
                if (args == null || !args.ContainsKey(key.GetString()!))
                    return new Reply(false, null, "Missing a required argument. Check the tool schema.").Result();
        try { return await next(context, token); }
        catch (ArgumentException ex) { return new Reply(false, null, ex.Message).Result(); }
        catch (JsonException) { return new Reply(false, null, "Invalid argument type.").Result(); }
    };
}
