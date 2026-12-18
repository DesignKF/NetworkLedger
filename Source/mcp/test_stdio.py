"""Exercise the actual stdio executable with disposable synthetic data."""
import datetime as dt
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

exe = Path(sys.argv[1]).resolve()
env = os.environ.copy()

def exercise(root):
    assert subprocess.run([exe], env=env, input=b"", timeout=10).returncode == 1
    assert not root.exists()
    root.mkdir()
    history = root / "History"
    networks = root / "Networks"
    history.mkdir()
    networks.mkdir()
    grant = root / "mcp.enabled"
    grant.write_bytes(os.urandom(32))
    now = dt.datetime.now().astimezone()
    secret = "SENSITIVE"
    app = r"C:\SENSITIVE\example.exe"
    for i in range(1, 5):
        day = now.date() - dt.timedelta(i)
        (history / f"{day}.json").write_text(json.dumps({
            app: dict(ExternalUp=2000000 if i == 1 else 1, ExternalDown=0, LocalUp=0, LocalDown=0)}))
    (root / "access.json").write_text(json.dumps([
        dict(Path=app, Scope="All", Block=True, Network=""),
        dict(Path=app, Scope="Internet", Block=False, Network="Private")]))
    (networks / "sample.json").write_text(json.dumps(dict(
        Clients=[dict(Mac=secret, First=now.isoformat(), Events=[])],
        Gaps=[dict(Time=now.isoformat(), Text="Recording gap · " + secret)])))
    (root / "limits-v3.json").write_text(json.dumps([
        dict(Path="@Computer", Download=250, Upload=0),
        dict(Path=app, Download=500, Upload=0, Address=secret)]))
    saved = {p:p.read_bytes() for p in root.rglob("*.json")}
    for p in saved:
        p.chmod(0o444)
    try:
        with subprocess.Popen([exe], env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              text=True, encoding="utf-8") as proc:
            def rpc(method, params, notify=False):
                packet = dict(jsonrpc="2.0", method=method, params=params)
                if not notify:
                    packet["id"] = 1
                print(json.dumps(packet), file=proc.stdin, flush=True)
                if not notify:
                    line = proc.stdout.readline()
                    assert secret not in line and len(line)<65536
                    return json.loads(line)["result"]

            def call(name, **args):
                return rpc("tools/call", dict(name=name, arguments=args))

            def report(name):
                result = call(name)
                assert not result.get("isError"), result
                return json.loads(result["content"][0]["text"])["report"]

            assert rpc("initialize", dict(protocolVersion="2025-06-18", capabilities={},
                       clientInfo=dict(name="test", version="1")))["capabilities"]["tools"] is not None
            rpc("notifications/initialized", {}, True)
            assert {x["name"] for x in rpc("tools/list", {})["tools"]} == {"access","devices","usage","limits"}
            if os.name=="nt":
                import ctypes as ct
                def cpu():
                    times = [ct.c_ulonglong() for _ in range(4)]
                    assert ct.windll.kernel32.GetProcessTimes(ct.c_void_p(int(proc._handle)),
                                                             *(ct.byref(t) for t in times))
                    return (times[2].value+times[3].value)/10000
                time.sleep(1)
                before = cpu()
                time.sleep(5)
                print("Connected MCP idle CPU over 5 s (ms):", cpu()-before)
            usage = report("usage")
            assert usage["apps"][0]["unusual"] and len(usage["missingOrUnreadable"]) == 4
            limits = report("limits")["rows"]
            assert limits[0]["inheritedByMatchingApps"] and limits[1]["endpointRestricted"]
            assert limits[1]["subject"] == usage["apps"][0]["app"]
            rows = report("access")["rows"]
            assert rows[0]["app"] == usage["apps"][0]["app"]
            assert any(r["inherited"] and r["action"]=="block" for r in rows)
            assert any(not r["inherited"] and r["action"]=="allow" for r in rows)
            assert len(report("devices")["timeline"]) == 2
            assert call("usage", path="../SENSITIVE", sql="SENSITIVE")["isError"]
            assert call("write_SENSITIVE")["isError"]
            for _ in range(6):
                report("usage")
            assert "Rate limit" in call("usage")["content"][0]["text"]
            grant.unlink()
            assert "revoked" in call("usage")["content"][0]["text"]
            grant.write_bytes(os.urandom(32))
            assert not rpc("tools/list", {})["tools"]
            proc.stdin.close()
            assert proc.wait(timeout=10)==0
        assert secret not in (root / "mcp.activity").read_text()
        assert all(p.read_bytes()==data for p,data in saved.items())
    finally:
        for p in saved:
            p.chmod(0o644)

if os.name=="nt":
    if env.get("GITHUB_ACTIONS")!="true" or env.get("RUNNER_ENVIRONMENT")!="github-hosted":
        raise SystemExit("Windows fixtures require a disposable GitHub-hosted runner")
    root = Path(env["LOCALAPPDATA"]) / "NetworkLedger"
    if root.exists():
        raise SystemExit("Expected empty test profile")
    exercise(root)
    shutil.rmtree(root)
else:
    with tempfile.TemporaryDirectory() as folder:
        env["XDG_DATA_HOME"] = env["HOME"] = folder
        exercise(Path(folder) / "NetworkLedger")
print("PASS disabled startup, MCP handshake, reports, privacy, read-only, abuse limits and revocation")
