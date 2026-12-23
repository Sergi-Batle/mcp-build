"""Black-box CLI, MCP stdio and owned process tests. Requires Python 3.12 and .NET 10."""
from contextlib import contextmanager
import json
from pathlib import Path
from queue import Queue
import shutil
import subprocess
import sys
import tempfile
from threading import Thread
import time
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "src/bin/Release/net10.0/McpBuild.dll"
TOOLS = {"build_" + verb for verb in
         ("list_projects", "validate_catalog", "plan", "run", "get_run", "get_log", "wait_run", "cancel")}


def cli(file, operation, *args, fail=False):
    p = subprocess.run(["dotnet", DLL, operation, "--catalog", file, *args], cwd=file.parent,
                       capture_output=True, timeout=90)
    result = json.loads(p.stdout)
    assert bool(p.returncode) == fail and result["ok"] != fail, (result, p.stderr)
    return result["error" if fail else "data"]


class Client:
    def __init__(self, process):
        self.p = process
        self.queue = Queue()
        self.progress = []
        self.counter = 0

        def read():
            for line in process.stdout:
                self.queue.put(line)
            self.queue.put(None)

        self.reader = Thread(target=read, daemon=True)
        self.reader.start()
        init = self.request("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                         "clientInfo": {"name": "build-test", "version": "1"}})
        assert init["serverInfo"]["name"] == "mcp-build"
        self.send("notifications/initialized", {})

    def send(self, method, params, message_id=None):
        body = {"jsonrpc": "2.0", "method": method, "params": params}
        if message_id is not None:
            body["id"] = message_id
        self.p.stdin.write((json.dumps(body) + "\n").encode())
        self.p.stdin.flush()

    def request(self, method, params):
        self.counter += 1
        self.send(method, params, self.counter)
        while True:
            line = self.queue.get(timeout=90)
            assert line is not None, "Unexpected EOF"
            msg = json.loads(line)
            if msg.get("method") == "notifications/progress":
                self.progress.append(msg["params"])
                continue
            assert msg["id"] == self.counter and "result" in msg, msg
            return msg["result"]

    def call(self, operation, *, fail=False, progress=None, **args):
        params = dict(name="build_" + operation, arguments=args)
        if progress:
            params["_meta"] = {"progressToken": progress}
        result = self.request("tools/call", params)
        assert bool(result.get("isError")) == fail, result
        data = result["structuredContent"]
        assert json.loads(result["content"][0]["text"]) == data and data["ok"] != fail
        return data


@contextmanager
def server(file):
    with subprocess.Popen(["dotnet", DLL, "serve", "--catalog", file], cwd=file.parent,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as p:
        try:
            client = Client(p)
            yield client
            p.stdin.close()
            assert p.wait(timeout=15) == 0, p.stderr.read()
            client.reader.join(timeout=3)
            stderr = p.stderr.read()
            assert stderr == b"", stderr
        finally:
            if p.poll() is None:
                p.kill()
                p.wait(timeout=5)


def fixtures(root):
    shutil.copytree(ROOT / "examples", root, ignore=shutil.ignore_patterns("bin", "obj", "TestResults"))
    file = root / "catalog.json"
    manifest = json.loads(file.read_text())
    for name in ("broken", "slow"):
        folder = root / name
        folder.mkdir()
        manifest["projects"].append({"id": name, "path": f"{name}/Test.csproj"})
    (root / "broken/Test.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk" />')
    (root / "broken/Invalid.cs").write_text("public class MissingBrace {")
    executable = escape(sys.executable, {'"': "&quot;"})
    (root / "slow/Test.csproj").write_text(f"""
        <Project Sdk="Microsoft.NET.Sdk">
          <Target Name="Delay" BeforeTargets="CoreCompile" Condition="!Exists('skip')">
            <Exec Command="&quot;{executable}&quot; child.py" />
          </Target>
        </Project>""")
    (root / "slow/child.py").write_text("""
from pathlib import Path
import time
for _ in range(600):
    with Path("ticks").open("a") as out:
        out.write(".")
    time.sleep(0.1)
""")
    file.write_text(json.dumps(manifest))
    return file


def wait_for_child(ticks):
    deadline = time.monotonic() + 30
    while not ticks.exists() or ticks.stat().st_size < 2:
        if time.monotonic() > deadline:
            raise TimeoutError("Child did not start")
        time.sleep(0.1)


def assert_stopped(ticks):
    size = ticks.stat().st_size
    time.sleep(0.6)
    assert ticks.stat().st_size == size, "Child survived cancellation"


def cancel_foreground(client, ticks):
    client.counter += 1
    request_id = client.counter
    client.send("tools/call", {"name": "build_run", "arguments": {"projects": ["slow"]}}, request_id)
    wait_for_child(ticks)
    client.send("notifications/cancelled", {"requestId": request_id, "reason": "test stop"})
    # A client can receive a cancellation error, final summary or no response
    # to the cancelled request. Ensure a fresh request on the same connection works.
    client.counter += 1
    client.send("tools/list", {}, client.counter)
    while True:
        message = json.loads(client.queue.get(timeout=15))
        if message.get("id") == client.counter:
            assert message["result"]["tools"]
            break
    time.sleep(1)
    assert_stopped(ticks)


def verify(file):
    root = file.parent
    args = ["--project", "cart-tests", "--target", "test"]
    assert cli(file, "validate")["count"] == 4
    plan = cli(file, "plan", *args)
    assert [(s["project"], s["target"]) for s in plan] == [("cart", "build"), ("cart-tests", "test")]
    assert not (root / "Cart/obj").exists()
    cli(file, "run", "--project", "cart", "--target", "test", fail=True)
    cli(file, "run", "--project", "cart", "--configuration", "other", fail=True)
    assert not (root / "Cart/obj").exists()
    ticks = root / "slow/ticks"
    with server(file) as c:
        tools = c.request("tools/list", {})["tools"]
        assert {tool["name"] for tool in tools} == TOOLS
        assert len(c.call("list_projects")["data"]) == 4
        assert c.call("validate_catalog")["data"]["valid"]
        assert c.call("plan", projects=["cart-tests"], target="test")["data"] == plan
        c.call("run", fail=True, projects=["cart"], command="unexpected")
        c.call("run", fail=True, projects=["unknown"])
        c.call("run", fail=True, projects=["cart"], target="test")
        c.call("get_run", fail=True, runId="unknown")
        job = c.call("run", projects=["cart-tests"], target="test", progress="test")["data"]
        assert job["status"] == "succeeded" and len(job["steps"]) == 2, job
        assert any(p["progressToken"] == "test" for p in c.progress), c.progress
        page = c.call("get_log", runId=job["runId"], limit=1)["data"]
        assert page["hasMore"] and page["next"] == 1
        rest = c.call("get_log", runId=job["runId"], after=page["next"])["data"]
        assert rest["lines"][0]["sequence"] == 2
        bad = c.call("run", projects=["broken"], fail=True)["data"]
        assert bad["status"] == "failed" and bad["errors"][0]["code"] == "CS1513", bad
        delayed = c.call("run", projects=["slow"], waitForCompletion=False)["data"]["runId"]
        wait_for_child(ticks)
        assert c.call("get_run", runId=delayed)["data"]["status"] == "running"
        c.call("run", projects=["slow"], waitForCompletion=False, fail=True)
        assert "lock" in cli(file, "run", "--project", "slow", fail=True).lower()
        parallel = c.call("run", projects=["cart"], waitForCompletion=False)["data"]["runId"]
        assert c.call("wait_run", runId=parallel)["data"]["status"] == "succeeded"
        assert c.call("cancel", runId=delayed)["data"]["status"] == "cancelled"
        assert_stopped(ticks)
        (root / "slow/skip").touch()
        assert c.call("run", projects=["slow"])["data"]["status"] == "succeeded"
        (root / "slow/skip").unlink()
        ticks.unlink()
        c.call("run", projects=["slow"], waitForCompletion=False)
        wait_for_child(ticks)
    assert_stopped(ticks)
    ticks.unlink()
    with server(file) as c:
        cancel_foreground(c, ticks)
    (root / "slow/skip").touch()
    assert cli(file, "run", "--project", "slow")["status"] == "succeeded"


if __name__ == "__main__":
    if not __debug__ or not DLL.is_file():
        raise SystemExit("Build src in Release and run Python without -O.")
    with tempfile.TemporaryDirectory(prefix="build verification ") as tmp:
        verify(fixtures(Path(tmp) / "sample with spaces"))
    print("CLI, MCP progress, tests, diagnostics, concurrent jobs, cancellation, EOF and restart passed.")
