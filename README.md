# mcp-build

Build and test .NET projects from an MCP client or the command line. Choose projects by ID, preview the ordered steps, then run them with live progress, compiler diagnostics and cancellation. The local stdio server accepts only the projects and targets declared in its startup catalog.

## Try it

Install the .NET 10 SDK and make sure `dotnet` is on PATH. The first restore needs access to NuGet or a populated package cache. From the repository root in PowerShell, run

```powershell
dotnet build src -c Release
$dll = (Resolve-Path ./src/bin/Release/net10.0/McpBuild.dll).Path
$catalog = (Resolve-Path ./examples/catalog.json).Path
dotnet $dll validate --catalog $catalog
dotnet $dll list --catalog $catalog
dotnet $dll plan --catalog $catalog --project cart-tests --target test
dotnet $dll run --catalog $catalog --project cart-tests --target test
```

The example builds the cart library, then runs two xUnit tests. `plan` only reads the catalog and checks file paths. `run` sends project output to stderr and writes one JSON result to stdout. Press Ctrl+C to cancel. Exit codes are 0 for success, 1 for a failed step, 2 for a usage or startup error and 130 for cancellation.

Repeat `--project ID` to select more projects. The default target is `build`. Use `--configuration Debug` to override the default `Release` on a run.

## Connect a client

Run `dotnet publish src -c Release -o out`, keep the entire publish directory, then replace the absolute paths in this stdio configuration. Start a new server after editing the manifest. The [companion skill](skills/mcp-build/SKILL.md) describes the workflow for agents.

```json
{
  "mcpServers": {
    "mcp-build": {
      "command": "dotnet",
      "args": ["/absolute/path/out/McpBuild.dll", "serve", "--catalog", "/absolute/path/catalog.json"]
    }
  }
}
```

| MCP tool | Purpose |
| --- | --- |
| `build_list_projects` | Read project IDs, paths, dependencies and allowed targets |
| `build_validate_catalog` | Check that the files in the loaded catalog still exist |
| `build_plan` | Resolve a selection into ordered build or test steps |
| `build_run` | Execute a selection with progress or return a background run ID |
| `build_get_run` | Read status, step exit codes and compiler errors |
| `build_get_log` | Page through output using a sequence cursor |
| `build_wait_run` | Wait for a background run in one call |
| `build_cancel` | Cancel a run and wait for cleanup |

Call `build_plan` and then `build_run` with `{"projects":["cart-tests"],"target":"test"}`. The latter accepts `configuration` and `waitForCompletion`. It waits by default. Supply an MCP progress token to receive step events and sampled output. To return immediately, use `"waitForCompletion":false` and pass the resulting `data.runId` to `build_wait_run` on the same connection.

The CLI and MCP tools return `ok`, `data` and `error`. A run's `data.status` is `running`, `cancelling`, `cancelled`, `failed` or `succeeded`. Check this field even when a cancellation request succeeded. A nonzero step exit stops the plan and returns the partial summary with `ok:false`. For failures without a compiler code, inspect `build_get_log`.

### Catalog

Start with [examples/catalog.json](examples/catalog.json).

```json
{
  "projects": [
    { "id": "cart", "path": "Cart/Cart.csproj" },
    { "id": "cart-tests", "path": "Cart.Tests/Cart.Tests.csproj",
      "dependsOn": ["cart"], "targets": ["build", "test"] }
  ]
}
```

- Paths resolve relative to the manifest. Absolute paths are allowed. Each path must name an existing `.csproj`, `.fsproj`, `.vbproj`, `.sln` or `.slnx` file. Each step runs in the file's directory.
- IDs are case-insensitive ASCII letters, digits, underscores and hyphens, beginning with a letter or digit. Unknown properties, repeated keys, duplicate paths, missing dependencies and cycles fail validation.
- Omitted `targets` enables only `build`. An explicit list replaces that default. `test` runs `dotnet test`. Enable it only on a project or solution that actually runs tests. Success follows the command exit code.
- Dependencies run first, once per plan, in deterministic catalog and dependency order. Dependencies outside the selection require `build`. A selected test step also builds its project. MSBuild may independently traverse project references.

### Execution and scope

Only use trusted projects and catalogs. A build or test can execute project code, access the network, restore packages and inherit process credentials. The catalog limits which commands a client can request. It does not sandbox MSBuild. Run with a dedicated low-privilege account and keep secrets out of build output.

- Up to four disjoint runs can be active per server. Overlapping explicit project paths are rejected across cooperating processes using the same local application data directory. Declare shared dependencies explicitly. Path locks do not identify aliases through links or discover project references hidden inside solutions.
- Cancellation of a foreground `build_run` stops its process tree. Cancelling a `build_wait_run` call only stops waiting. Use `build_cancel` to stop a background run. Normal stdin closure stops remaining runs. Forced termination or a detached external service can outlive the parent.
- The server keeps up to 32 runs in memory and evicts completed entries first. No daemon or persistent log store is required. Each log retains the most recent 2,000 lines or 262,144 characters, whichever is reached first. Lines are clipped at 4,096 characters. The summary includes up to 20 distinct compiler errors.
- For `build_get_log`, start with `{"runId":"<id>","after":0,"limit":50}`. Follow `next` while `hasMore` is true. `dropped` means older entries have expired. Page sizes are 1–200.

## Verification

```powershell
dotnet build src -c Release
dotnet run --project tests/Catalog -c Release
python tests/integration.py
```

The catalog tests use temporary files. The Python 3.12 standard-library suite copies the demo into a temporary directory, runs a real MCP client and CLI, and checks compiler failures, progress, concurrency, cross-process locks, cancellation of a child process, disconnection and restart. Tested on Windows with .NET 10.
