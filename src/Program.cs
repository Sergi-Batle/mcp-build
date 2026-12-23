using McpBuild;

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.WriteLine("""
        dotnet McpBuild.dll <command> --catalog FILE [options]

        serve      Start a local MCP stdio server with this catalog
        validate   Check the manifest, dependency graph and project files
        list       List projects and allowed targets
        plan       Preview ordered steps without starting dotnet
        run        Execute the plan, stream output to stderr and print a JSON summary

        plan and run require --project ID (repeatable) and accept --target build|test.
        run accepts --configuration Debug|Release. Defaults are build and Release.
        """);
    return 0;
}

bool serve = args[0] == "serve";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var projects = new List<string>();
    var options = new Dictionary<string, string>();
    bool selected = args[0] is "plan" or "run";
    for (int i = 1; i < args.Length; i += 2)
    {
        var key = args[i];
        if (i + 1 == args.Length || args[i+1].StartsWith("--"))
            throw new ArgumentException($"Missing value for {key}.");
        if (key == "--project" && selected) projects.Add(args[i+1]);
        else if (key == "--catalog" || key == "--target" && selected || key == "--configuration" && args[0] == "run")
        {
            if (!options.TryAdd(key, args[i+1])) throw new ArgumentException($"Duplicate option {key}.");
        }
        else throw new ArgumentException($"Invalid option {key}.");
    }
    if (!options.TryGetValue("--catalog", out var file)) throw new ArgumentException("--catalog FILE is required.");
    var catalog = Catalog.Load(file);
    await using var runner = new Runner(catalog);
    if (serve)
    {
        await Server.RunAsync(catalog, runner, stop.Token);
        return 0;
    }
    var target = options.GetValueOrDefault("--target", "build");
    object data;
    switch (args[0])
    {
        case "validate": data = Tools.Validate(catalog); break;
        case "list": data = catalog.Projects; break;
        case "plan": data = catalog.Plan(projects.ToArray(), target); break;
        case "run":
            var run = runner.Start(projects.ToArray(), target, options.GetValueOrDefault("--configuration", "Release"),
                line => Console.Error.WriteLine($"[{line.Project}] {line.Text}"));
            using (stop.Token.Register(run.Cancel)) data = await run.Completion;
            break;
        default: throw new ArgumentException("Unknown command. See --help.");
    }
    var reply = Reply.From(data);
    Console.WriteLine(reply.Json());
    return stop.IsCancellationRequested ? 130 : reply.Ok ? 0 : 1;
}
catch (OperationCanceledException) { return 130; }
catch (Exception e)
{
    (serve ? Console.Error : Console.Out).WriteLine(new Reply(false, null, e.Message).Json());
    return 2;
}
