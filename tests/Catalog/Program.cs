using System.Text.Json;
using McpBuild;

var tests = new List<(string Name, Action<Fixture> Run)>
{
    ("Read defaults and resolve supported paths", fixture =>
    {
        fixture.CreateFile("src/Core.csproj");
        fixture.CreateFile("Languages/FSharp.fsproj");
        fixture.CreateFile("Languages/VisualBasic.vbproj");
        fixture.CreateFile("Workspace.sln");
        var absolute = fixture.CreateFile("Workspace.SLNX");
        var catalog = fixture.Load(JsonSerializer.Serialize(new
        {
            projects = new[]
            {
                new { id = "core", path = "src/../src/Core.csproj" },
                new { id = "f-sharp_2", path = "Languages/FSharp.fsproj" },
                new { id = "vb", path = "Languages/VisualBasic.vbproj" },
                new { id = "sln", path = "Workspace.sln" },
                new { id = "slnx", path = absolute }
            }
        }));

        EqualSequence(["core", "f-sharp_2", "vb", "sln", "slnx"], catalog.Projects.Select(project => project.Id));
        EqualSequence([fixture.PathFor("src/Core.csproj"), fixture.PathFor("Languages/FSharp.fsproj"),
            fixture.PathFor("Languages/VisualBasic.vbproj"), fixture.PathFor("Workspace.sln"), absolute],
            catalog.Projects.Select(project => project.Path));
        foreach (var project in catalog.Projects)
        {
            EqualSequence<string>([], project.DependsOn);
            EqualSequence(["build"], project.Targets);
        }
        EqualSequence([new Step("core", fixture.PathFor("src/Core.csproj"), "build")], catalog.Plan(["core"], "build"));
    }),
    ("Build shared dependencies once in declaration-driven order", fixture =>
    {
        var catalog = LoadGraph(fixture);
        var expected = new[] { "core:build", "right:build", "left:build", "app:build", "utility:build" };
        EqualSequence(expected, Describe(catalog.Plan(["utility", "app"], "build")));
        EqualSequence(expected, Describe(catalog.Plan(["APP", "utility"], "build")));
    }),
    ("Use selected tests to satisfy build prerequisites", fixture =>
    {
        var catalog = LoadGraph(fixture);
        EqualSequence(["core:test", "right:test", "left:build", "app:test"],
            Describe(catalog.Plan(["APP", "RIGHT", "core"], "test")));
        EqualSequence(["core:build", "right:build", "left:build", "app:test"],
            Describe(catalog.Plan(["app"], "test")));
    }),
    ("Enforce explicit targets on selected and implicit projects", fixture =>
    {
        fixture.CreateFile("base.csproj");
        fixture.CreateFile("outer.csproj");
        var catalog = fixture.Load("""
            {"projects":[{"id":"base","path":"base.csproj","targets":["test"]},
                         {"id":"outer","path":"outer.csproj","dependsOn":["base"],"targets":["build","test"]}]}
            """);
        EqualSequence(["base:test"], Describe(catalog.Plan(["base"], "test")));
        EqualSequence(["base:test", "outer:test"], Describe(catalog.Plan(["outer", "base"], "test")));
        ExpectArgument(() => catalog.Plan(["base"], "build"), "'base' does not support target 'build'", "target");
        ExpectArgument(() => catalog.Plan(["outer"], "test"), "Dependency 'base' must support target 'build'", "projects");
    }),
    ("Require test opt-in", fixture =>
    {
        var catalog = LoadGraph(fixture);
        ExpectArgument(() => catalog.Plan(["utility"], "test"), "'utility' does not support target 'test'", "target");
        ExpectArgument(() => catalog.Plan(["app", "left"], "test"), "'left' does not support target 'test'", "target");
    }),
    ("Reject invalid selections and requested targets", fixture =>
    {
        var catalog = LoadGraph(fixture);
        foreach (var selection in new string[][] { [], null! })
            ExpectArgument(() => catalog.Plan(selection, "build"), "Select at least one project", "projects");
        foreach (var invalid in new[] { null!, "", "  ", "../core" })
            ExpectArgument(() => catalog.Plan(["app", invalid], "build"), "index 1", "projects");
        ExpectArgument(() => catalog.Plan(["core", "CORE"], "build"), "selected more than once", "projects");
        ExpectArgument(() => catalog.Plan(["missing"], "build"), "Unknown project 'missing'", "projects");
        foreach (var target in new[] { null!, "", "Build", "run", "build --no-restore" })
            ExpectArgument(() => catalog.Plan(["core"], target), "must be 'build' or 'test'", "target");
    }),
    ("Keep returned project snapshots isolated", fixture =>
    {
        var catalog = LoadGraph(fixture);
        var snapshot = catalog.Projects;
        snapshot[0].DependsOn[0] = "unknown";
        snapshot[0].Targets[0] = "run";
        snapshot[0] = new Project("fake", "fake", [], []);
        var app = catalog.Projects[0];
        EqualSequence(["right", "left"], app.DependsOn);
        EqualSequence(["build", "test"], app.Targets);
        EqualSequence(["core:build", "right:build", "left:build", "app:build"],
            Describe(catalog.Plan(["app"], "build")));
    }),
    ("Reject missing and empty manifest paths", fixture =>
    {
        ExpectArgument(() => Catalog.Load(fixture.PathFor("missing.json")), "Cannot read catalog");
        ExpectArgument(() => Catalog.Load(" "), "catalog file path is required");
    }),
    ("Reject project directories", fixture =>
    {
        Directory.CreateDirectory(fixture.PathFor("directory.csproj"));
        ExpectArgument(() => fixture.Load("""{"projects":[{"id":"core","path":"directory.csproj"}]}"""), "does not exist or is inaccessible");
    }),
    ("Reject duplicate IDs and absolute/relative file aliases", fixture =>
    {
        var path = fixture.CreateFile("core.csproj");
        fixture.CreateFile("other.fsproj");
        ExpectArgument(() => fixture.Load("""
            {"projects":[{"id":"core","path":"core.csproj"},{"id":"CORE","path":"other.fsproj"}]}
            """), "duplicate project id 'CORE'");
        ExpectArgument(() => fixture.Load(JsonSerializer.Serialize(new
        {
            projects = new[] { new { id = "first", path }, new { id = "second", path = "./core.csproj" } }
        })), "reference the same file");
        if (OperatingSystem.IsWindows())
        {
            ExpectArgument(() => fixture.Load("""
                {"projects":[{"id":"first","path":"core.csproj"},{"id":"second","path":"CORE.CSPROJ"}]}
                """), "reference the same file");
        }
    }),
    ("Detect cycles in disconnected components and report the cyclic path", fixture =>
    {
        fixture.CreateFile("ok.csproj");
        fixture.CreateFile("prefix.csproj");
        fixture.CreateFile("a.csproj");
        fixture.CreateFile("b.csproj");
        ExpectArgument(() => fixture.Load("""
            {"projects":[{"id":"ok","path":"ok.csproj"},
                         {"id":"prefix","path":"prefix.csproj","dependsOn":["a"]},
                         {"id":"a","path":"a.csproj","dependsOn":["b"]},
                         {"id":"b","path":"b.csproj","dependsOn":["A"]}]}
            """), "Dependency cycle: a -> b -> a");
    }),
    ("Plan a deep dependency chain iteratively", fixture =>
    {
        const int length = 1024;
        var entries = Enumerable.Range(0, length).Select(index => new
        {
            id = $"p{index}",
            path = $"p{index}.csproj",
            dependsOn = index + 1 == length ? Array.Empty<string>() : [$"p{index + 1}"]
        }).ToArray();
        foreach (var entry in entries)
            fixture.CreateFile(entry.path);

        var catalog = fixture.Load(JsonSerializer.Serialize(new { projects = entries }));
        EqualSequence(entries.Reverse().Select(entry => new Step(entry.id, fixture.PathFor(entry.path), "build")),
            catalog.Plan(["p0"], "build"));
    })
};

(string Name, string Json, string Error)[] invalidManifests =
[
    ("Malformed JSON", "{", "invalid JSON"),
    ("JSON comment", """{"projects":/* comment */[]}""", "invalid JSON"),
    ("Trailing comma", """{"projects":[],}""", "invalid JSON"),
    ("Non-object root", "[]", "Catalog must be an object"),
    ("Empty catalog", """{"projects":[]}""", "at least one project"),
    ("Missing projects", "{}", "missing required property 'projects'"),
    ("Null projects", """{"projects":null}""", "'projects' must be an array"),
    ("Unexpected root property", """{"projects":[],"commands":[]}""", "unexpected property 'commands'"),
    ("Repeated root property", """{"projects":[],"projects":[]}""", "duplicate property 'projects'"),
    ("Invalid Unicode in property name", """{"projects":[],"\uD800":null}""", "not valid Unicode"),
    ("Non-object entry", """{"projects":[null]}""", "projects[0] must be an object"),
    ("Unexpected project property", """{"projects":[{"id":"core","path":"core.csproj","command":"run"}]}""", "unexpected property 'command'"),
    ("Case-sensitive property name", """{"projects":[{"Id":"core","path":"core.csproj"}]}""", "unexpected property 'Id'"),
    ("Repeated escaped project property", """{"projects":[{"id":"core","\u0069d":"other","path":"core.csproj"}]}""", "duplicate property 'id'"),
    ("Missing ID", """{"projects":[{"path":"core.csproj"}]}""", "missing required property 'id'"),
    ("Invalid ID type", """{"projects":[{"id":42,"path":"core.csproj"}]}""", "id must be a non-empty string"),
    ("Invalid Unicode in ID", """{"projects":[{"id":"\uD800","path":"core.csproj"}]}""", "id must be valid Unicode"),
    ("Traversal-like ID", """{"projects":[{"id":"../core","path":"core.csproj"}]}""", "must start with an ASCII letter or digit"),
    ("Non-ASCII ID", """{"projects":[{"id":"café","path":"core.csproj"}]}""", "contain only ASCII letters"),
    ("Missing path", """{"projects":[{"id":"core"}]}""", "missing required property 'path'"),
    ("Blank path", """{"projects":[{"id":"core","path":" "}]}""", "'path' must be a non-empty string"),
    ("Invalid path", """{"projects":[{"id":"core","path":"bad\u0000.csproj"}]}""", "invalid path"),
    ("Unsupported file extension", """{"projects":[{"id":"core","path":"core.txt"}]}""", "must end in .csproj"),
    ("Missing project file", """{"projects":[{"id":"core","path":"missing.csproj"}]}""", "does not exist or is inaccessible"),
    ("Non-array dependencies", """{"projects":[{"id":"core","path":"core.csproj","dependsOn":"other"}]}""", "'dependsOn' must be an array"),
    ("Invalid dependency ID", """{"projects":[{"id":"core","path":"core.csproj","dependsOn":["core/other"]}]}""", "invalid dependency id"),
    ("Duplicate dependency", """{"projects":[{"id":"core","path":"core.csproj","dependsOn":["other","OTHER"]}]}""", "duplicate value 'OTHER'"),
    ("Missing dependency", """{"projects":[{"id":"core","path":"core.csproj","dependsOn":["other"]}]}""", "depends on unknown project 'other'"),
    ("Self-dependency", """{"projects":[{"id":"core","path":"core.csproj","dependsOn":["Core"]}]}""", "Dependency cycle: core -> core"),
    ("Null targets", """{"projects":[{"id":"core","path":"core.csproj","targets":null}]}""", "'targets' must be an array"),
    ("Empty targets", """{"projects":[{"id":"core","path":"core.csproj","targets":[]}]}""", "must declare at least one target"),
    ("Non-string target", """{"projects":[{"id":"core","path":"core.csproj","targets":[false]}]}""", "'targets'[0] must be a non-empty string"),
    ("Duplicate target", """{"projects":[{"id":"core","path":"core.csproj","targets":["build","build"]}]}""", "duplicate value 'build'"),
    ("Case-sensitive target", """{"projects":[{"id":"core","path":"core.csproj","targets":["Build"]}]}""", "unsupported target 'Build'"),
    ("Command-like target", """{"projects":[{"id":"core","path":"core.csproj","targets":["test --no-build"]}]}""", "unsupported target 'test --no-build'")
];
foreach (var (name, json, error) in invalidManifests)
{
    tests.Add((name, fixture =>
    {
        fixture.CreateFile("core.csproj");
        fixture.CreateFile("core.txt");
        ExpectArgument(() => fixture.Load(json), error);
    }));
}

var failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        using var fixture = new Fixture();
        run(fixture);
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"FAIL: {name}\n{ex}");
    }
}

Console.WriteLine($"Catalog: {tests.Count - failed}/{tests.Count} tests passed.");
return failed == 0 ? 0 : 1;

static Catalog LoadGraph(Fixture fixture)
{
    foreach (var id in new[] { "app", "utility", "core", "left", "right", "unrelated" })
        fixture.CreateFile($"{id}.csproj");

    return fixture.Load("""
        {"projects":[{"id":"app","path":"app.csproj","dependsOn":["right","left"],"targets":["build","test"]},
                     {"id":"utility","path":"utility.csproj","dependsOn":[]},
                     {"id":"core","path":"core.csproj","targets":["build","test"]},
                     {"id":"left","path":"left.csproj","dependsOn":["core"]},
                     {"id":"right","path":"right.csproj","dependsOn":["CORE"],"targets":["build","test"]},
                     {"id":"unrelated","path":"unrelated.csproj"}]}
        """);
}

static IEnumerable<string> Describe(IEnumerable<Step> steps) => steps.Select(step => $"{step.Project}:{step.Target}");

static void EqualSequence<T>(IEnumerable<T> expected, IEnumerable<T> actual)
{
    if (!expected.SequenceEqual(actual))
        throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
}

static void ExpectArgument(Action action, string message, string parameter = "file")
{
    try
    {
        action();
    }
    catch (ArgumentException ex) when (ex.ParamName == parameter && ex.Message.Contains(message, StringComparison.Ordinal))
    {
        return;
    }

    throw new InvalidOperationException($"Expected ArgumentException for '{parameter}' containing '{message}'.");
}

internal sealed class Fixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcp-build-catalog-");

    public string PathFor(string relative) => Path.GetFullPath(relative, _root.FullName);

    public string CreateFile(string relative)
    {
        var path = PathFor(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "This fixture is not a buildable project.");
        return path;
    }

    public Catalog Load(string json)
    {
        var manifest = PathFor("catalog.json");
        File.WriteAllText(manifest, json);
        return Catalog.Load(manifest);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
