using System.Text.Json;

namespace McpBuild;

internal sealed record Project(string Id, string Path, string[] DependsOn, string[] Targets);
internal sealed record Step(string Project, string Path, string Target);

internal sealed class Catalog
{
    private const string Build = "build";
    private const string Test = "test";

    // IDs have the same portable, case-insensitive identity on every host.
    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly HashSet<string> ProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx"
    };

    private readonly Project[] _projects;
    private readonly Dictionary<string, Project> _byId;
    private readonly Project[] _dependencyOrder;

    private Catalog(Project[] projects, Dictionary<string, Project> byId)
    {
        _projects = projects;
        _byId = byId;
        _dependencyOrder = OrderByDependency(projects, byId);
    }

    public Project[] Projects => _projects.Select(project => project with
    {
        DependsOn = [.. project.DependsOn],
        Targets = [.. project.Targets]
    }).ToArray();

    public static Catalog Load(string file)
    {
        if (string.IsNullOrWhiteSpace(file))
            throw new ArgumentException("A catalog file path is required.", nameof(file));

        string manifest;
        JsonDocument document;
        try
        {
            manifest = Path.GetFullPath(file);
            using var stream = File.OpenRead(manifest);
            document = JsonDocument.Parse(stream);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Catalog '{file}' contains invalid JSON: {ex.Message}", nameof(file), ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException($"Cannot read catalog '{file}': {ex.Message}", nameof(file), ex);
        }

        using (document)
        {
            var root = ReadObject(document.RootElement, "Catalog", "projects");
            var entries = Require(root, "projects", "Catalog");
            if (entries.ValueKind != JsonValueKind.Array)
                throw Invalid("Catalog property 'projects' must be an array.");
            if (entries.GetArrayLength() == 0)
                throw Invalid("Catalog must contain at least one project.");

            var directory = Path.GetDirectoryName(manifest)!;
            var byId = new Dictionary<string, Project>(IdComparer);
            var byPath = new Dictionary<string, string>(PathComparer);
            var projects = new List<Project>();
            foreach (var entry in entries.EnumerateArray())
            {
                var location = $"projects[{projects.Count}]";
                var project = ReadProject(entry, directory, location);
                if (!byId.TryAdd(project.Id, project))
                    throw Invalid($"{location} has a duplicate project id '{project.Id}'.");
                if (!byPath.TryAdd(project.Path, project.Id))
                    throw Invalid($"Projects '{byPath[project.Path]}' and '{project.Id}' reference the same file '{project.Path}'.");
                projects.Add(project);
            }

            foreach (var project in projects)
            {
                foreach (var dependency in project.DependsOn)
                {
                    if (!byId.ContainsKey(dependency))
                        throw Invalid($"Project '{project.Id}' depends on unknown project '{dependency}'.");
                }
            }

            return new Catalog([.. projects], byId);
        }
    }

    public Step[] Plan(string[] projects, string target)
    {
        if (!IsTarget(target))
            throw new ArgumentException("The target must be 'build' or 'test'.", nameof(target));
        if (projects is null || projects.Length == 0)
            throw new ArgumentException("Select at least one project.", nameof(projects));

        var selected = new HashSet<string>(IdComparer);
        for (var index = 0; index < projects.Length; index++)
        {
            var id = projects[index];
            if (!IsId(id))
                throw new ArgumentException($"Project selection at index {index} must be a portable project id.", nameof(projects));
            if (!_byId.ContainsKey(id))
                throw new ArgumentException($"Unknown project '{id}'.", nameof(projects));
            if (!selected.Add(id))
                throw new ArgumentException($"Project '{id}' was selected more than once.", nameof(projects));
        }

        var required = new HashSet<string>(selected, IdComparer);
        var pending = new Stack<string>(selected);
        while (pending.TryPop(out var id))
        {
            foreach (var dependency in _byId[id].DependsOn)
            {
                if (required.Add(dependency))
                    pending.Push(dependency);
            }
        }

        var steps = new List<Step>(required.Count);
        foreach (var project in _dependencyOrder)
        {
            if (!required.Contains(project.Id))
                continue;

            // A selected test also builds its project, so it can satisfy downstream dependencies.
            var isSelected = selected.Contains(project.Id);
            var stepTarget = isSelected ? target : Build;
            if (!project.Targets.Contains(stepTarget, StringComparer.Ordinal))
            {
                if (isSelected)
                    throw new ArgumentException($"Project '{project.Id}' does not support target '{stepTarget}'.", nameof(target));
                throw new ArgumentException($"Dependency '{project.Id}' must support target 'build' when it is not selected.", nameof(projects));
            }

            steps.Add(new Step(project.Id, project.Path, stepTarget));
        }

        return [.. steps];
    }

    private static Project ReadProject(JsonElement entry, string directory, string location)
    {
        var fields = ReadObject(entry, location, "id", "path", "dependsOn", "targets");
        var id = ReadString(Require(fields, "id", location), $"{location}.id");
        if (!IsId(id))
            throw Invalid($"{location}.id '{id}' must start with an ASCII letter or digit and contain only ASCII letters, digits, '-' or '_'.");

        var path = ReadString(Require(fields, "path", location), $"Project '{id}' property 'path'");
        var fullPath = NormalizeProjectPath(path, directory, id);
        var dependencies = fields.TryGetValue("dependsOn", out var dependencyField)
            ? ReadStringArray(dependencyField, $"Project '{id}' property 'dependsOn'", IdComparer)
            : [];
        foreach (var dependency in dependencies)
        {
            if (!IsId(dependency))
                throw Invalid($"Project '{id}' has an invalid dependency id '{dependency}'.");
        }

        // An explicit list is an allowlist; omission opts into build only.
        var targets = fields.TryGetValue("targets", out var targetField)
            ? ReadStringArray(targetField, $"Project '{id}' property 'targets'", StringComparer.Ordinal)
            : [Build];
        if (targets.Length == 0)
            throw Invalid($"Project '{id}' must declare at least one target.");
        foreach (var target in targets)
        {
            if (!IsTarget(target))
                throw Invalid($"Project '{id}' has unsupported target '{target}'; only 'build' and 'test' are allowed.");
        }

        return new Project(id, fullPath, dependencies, targets);
    }

    private static string NormalizeProjectPath(string path, string directory, string id)
    {
        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            throw Invalid($"Project '{id}' path '{path}' must be relative to the catalog or fully qualified.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path, directory);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            throw Invalid($"Project '{id}' has invalid path '{path}': {ex.Message}", ex);
        }

        if (!ProjectExtensions.Contains(Path.GetExtension(fullPath)))
            throw Invalid($"Project '{id}' path '{path}' must end in .csproj, .fsproj, .vbproj, .sln or .slnx.");
        if (!File.Exists(fullPath))
            throw Invalid($"Project '{id}' file '{fullPath}' does not exist or is inaccessible.");

        return fullPath;
    }

    private static Project[] OrderByDependency(Project[] projects, Dictionary<string, Project> byId)
    {
        // Visit manifest entries and their dependency lists in declaration order, without recursion.
        var ordered = new List<Project>(projects.Length);
        var done = new HashSet<string>(IdComparer);
        var active = new HashSet<string>(IdComparer);
        var frames = new Stack<(Project Project, int NextDependency)>();
        foreach (var root in projects)
        {
            if (done.Contains(root.Id))
                continue;

            active.Add(root.Id);
            frames.Push((root, 0));
            while (frames.TryPop(out var frame))
            {
                var (project, next) = frame;
                if (next == project.DependsOn.Length)
                {
                    active.Remove(project.Id);
                    done.Add(project.Id);
                    ordered.Add(project);
                    continue;
                }

                frames.Push((project, next + 1));
                var dependency = byId[project.DependsOn[next]];
                if (done.Contains(dependency.Id))
                    continue;
                if (!active.Add(dependency.Id))
                {
                    var cycle = frames.Reverse().Select(ancestor => ancestor.Project.Id)
                        .SkipWhile(id => !IdComparer.Equals(id, dependency.Id)).Append(dependency.Id);
                    throw Invalid($"Dependency cycle: {string.Join(" -> ", cycle)}.");
                }

                frames.Push((dependency, 0));
            }
        }

        return [.. ordered];
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement element, string location, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid($"{location} must be an object.");

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            string name;
            try
            {
                name = property.Name;
            }
            catch (InvalidOperationException ex)
            {
                throw Invalid($"{location} contains a property name that is not valid Unicode.", ex);
            }

            if (!allowed.Contains(name, StringComparer.Ordinal))
                throw Invalid($"{location} contains unexpected property '{name}'.");
            if (!fields.TryAdd(name, property.Value))
                throw Invalid($"{location} contains duplicate property '{name}'.");
        }

        return fields;
    }

    private static JsonElement Require(Dictionary<string, JsonElement> fields, string name, string location) =>
        fields.TryGetValue(name, out var value) ? value : throw Invalid($"{location} is missing required property '{name}'.");

    private static string ReadString(JsonElement element, string location)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw Invalid($"{location} must be a non-empty string.");

        string? value;
        try
        {
            value = element.GetString();
        }
        catch (InvalidOperationException ex)
        {
            throw Invalid($"{location} must be valid Unicode.", ex);
        }

        if (string.IsNullOrWhiteSpace(value))
            throw Invalid($"{location} must be a non-empty string.");
        return value;
    }

    private static string[] ReadStringArray(JsonElement element, string location, StringComparer comparer)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw Invalid($"{location} must be an array.");

        var values = new List<string>();
        var seen = new HashSet<string>(comparer);
        foreach (var item in element.EnumerateArray())
        {
            var value = ReadString(item, $"{location}[{values.Count}]");
            if (!seen.Add(value))
                throw Invalid($"{location} contains duplicate value '{value}'.");
            values.Add(value);
        }

        return [.. values];
    }

    private static bool IsId(string? value)
    {
        if (string.IsNullOrEmpty(value) || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        foreach (var character in value.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
                return false;
        }

        return true;
    }

    private static bool IsTarget(string? target) => target is Build or Test;

    private static ArgumentException Invalid(string message, Exception? inner = null) => new(message, "file", inner);
}
