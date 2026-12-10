#!/usr/bin/env python3
"""Run regressions against an owned, loopback-only Azurite fixture."""
import base64
from contextlib import contextmanager
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import signal
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
IMAGE = "mcr.microsoft.com/azure-storage/azurite@sha256:647c63a91102a9d8e8000aab803436e1fc85fbb285e7ce830a82ee5d6661cf37"
SERVICES = {"Blob": 10000, "Queue": 10001, "Table": 10002}
DOTNET = ROOT / ".local/dotnet/dotnet"


def command(*args, check=True, **kwargs):
    return subprocess.run(args, cwd=ROOT, check=check, text=True, **kwargs)


def owned_volume(info, name, ident):
    if (not re.fullmatch(r"[a-f0-9]{64}", info["Id"]) or (ident is not None and info["Id"] != ident)
            or info["Name"] != "/" + name or info["Config"]["Labels"].get("radiomanager.storage-test") != name
            or info["Config"]["Image"] != IMAGE):
        raise RuntimeError("Refusing to use or remove a fixture with mismatched ownership")
    # Only the pinned image's implicitly created, anonymous /data volume is ours.
    mounts = info["Mounts"]
    host = info["HostConfig"]
    if (len(mounts) != 1 or any(host.get(k) for k in ("Binds", "Mounts", "VolumesFrom"))
            or mounts[0]["Type"] != "volume" or mounts[0]["Destination"] != "/data" or not mounts[0]["RW"]
            or mounts[0]["Driver"] != "local" or not re.fullmatch(r"[a-f0-9]{64}", mounts[0]["Name"])):
        raise RuntimeError("Refusing to use or remove a fixture with a non-disposable mount")
    return mounts[0]["Name"]


def loopback_ports(info):
    ports = {}
    published = info["NetworkSettings"]["Ports"]
    if not info["State"]["Running"] or set(published) != {f"{n}/tcp" for n in SERVICES.values()}:
        raise RuntimeError("Expected a running fixture with only Blob, Queue and Table published")
    for kind, number in SERVICES.items():
        bindings = published[f"{number}/tcp"]
        if not bindings or len(bindings) != 1 or bindings[0]["HostIp"] != "127.0.0.1":
            raise RuntimeError("Expected exactly one IPv4 loopback binding per service")
        port = bindings[0]["HostPort"]
        if not re.fullmatch(r"[1-9][0-9]{0,4}", port) or int(port) > 65535 or int(port) in ports.values():
            raise RuntimeError("Invalid fixture host port")
        ports[kind] = int(port)
    return ports


def local_daemon():
    # Context inspection only reads CLI metadata. Never contact an unverified endpoint.
    env = {k: os.environ[k] for k in ("PATH", "HOME", "DOCKER_CONFIG", "DOCKER_CONTEXT") if os.environ.get(k)}
    endpoint = os.environ.get("DOCKER_HOST")
    if not endpoint or env.get("DOCKER_CONTEXT"):
        endpoint = command("docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}",
                           env=env, capture_output=True, timeout=10).stdout.strip()
    if not re.fullmatch(r"unix:///(?!/)[^?#\r\n]+", endpoint):
        raise RuntimeError("A local Docker Unix socket is required")
    return endpoint


def inspect(docker, kind, target):
    probe = docker(kind, "inspect", target, check=False)
    if probe.returncode == 0:
        info, = json.loads(probe.stdout)
        return info
    absent = (f"No such container: {target}" if kind == "container" else f"get {target}: no such volume")
    if probe.returncode == 1 and probe.stderr.strip() == f"Error response from daemon: {absent}":
        return None
    raise RuntimeError(f"Unable to verify {kind} {target}")


def cleanup(docker, name, ident, volume):
    # Create may have succeeded even though the CLI never returned its ID.
    info = inspect(docker, "container", ident or name)
    if info is not None:
        current = owned_volume(info, name, ident)
        if volume is not None and current != volume:
            raise RuntimeError(f"Mount changed; refusing cleanup of {name}")
        ident, volume = info["Id"], current
        docker("container", "rm", "--force", "--volumes", ident)
    if ident is None or volume is None:
        raise RuntimeError(f"Create outcome not verified for {name}; cannot confirm disposal")
    if inspect(docker, "container", ident) is not None or inspect(docker, "volume", volume) is not None:
        raise RuntimeError(f"Cleanup incomplete for {name}: container {ident}, volume {volume}")
    print(f"Verified removal of owned container {ident} and anonymous volume {volume}.", flush=True)


def wait_ready(ports):
    deadline = time.monotonic() + 30
    for service, port in ports.items():
        while time.monotonic() < deadline:
            # A direct connection neither uses HTTP proxies nor follows redirects.
            client = http.client.HTTPConnection("127.0.0.1", port, timeout=1)
            try:
                client.request("GET", "/")
                with client.getresponse() as response:
                    if response.getheader("Server", "").startswith(f"Azurite-{service}/"):
                        break
            except (OSError, http.client.HTTPException):
                pass
            finally:
                client.close()
            time.sleep(0.2)
        else:
            raise RuntimeError(f"Owned Azurite {service} endpoint did not become ready")


def run_suite(lane, env, connection, key):
    if lane in ("web", "web-console"):
        project, args = "Web.Tests", ["--cloud" if lane == "web" else "--cloud-console"]
    elif lane in ("preparation", "preparation-stories"):
        project, args = "Backend.IntegrationTests", ["--storage", "stories"] if lane == "preparation-stories" else ["--storage"]
    else:
        project, args = "Storage.Tests", [lane] if lane else []
    project = "tests/RadioManager." + project
    packages = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages")).resolve()
    tools = {k: os.environ[k] for k in ("LANG", "RADIOMANAGER_TEST_FFMPEG", "PLAYWRIGHT_CHROMIUM_EXECUTABLE") if k in os.environ}
    tools.update(env, DOTNET_ROOT=str(DOTNET.parent), PATH=str(DOTNET.parent) + os.pathsep + env["PATH"],
                 DOTNET_CLI_HOME=env["HOME"], DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
                 DOTNET_GENERATE_ASPNET_CERTIFICATE="false", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true",
                 NUGET_PACKAGES=str(packages))
    # Keep restore, package audit and build separate from the credentialed test process.
    command(str(DOTNET), "restore", project, "--locked-mode", env=tools)
    command(str(DOTNET), "build", project, "--disable-build-servers", "--no-restore", env=tools)
    print(f"Running isolated Azure Storage suite: {lane or 'all'}", flush=True)
    result = command(str(DOTNET), "run", "--project", project, "--no-build", "--no-launch-profile", "--", *args,
                     env={**tools, "RADIOMANAGER_TEST_STORAGE": connection}, stdout=subprocess.PIPE,
                     stderr=subprocess.STDOUT, errors="replace", check=False)
    print(result.stdout.replace(connection, "[fixture connection]").replace(key, "[fixture key]"), end="", flush=True)
    if result.returncode:
        raise SystemExit(result.returncode if result.returncode > 0 else 128 - result.returncode)


@contextmanager
def defer_interrupts():
    # Do not race a CLI create still in flight, or abandon unverified disposal.
    previous = signal.pthread_sigmask(signal.SIG_BLOCK, {signal.SIGINT, signal.SIGTERM})
    try:
        yield
    finally:
        signal.pthread_sigmask(signal.SIG_SETMASK, previous)


def with_fixture(lane, endpoint, env):
    name = "radiomanager-storage-" + secrets.token_hex(16)
    key = base64.b64encode(secrets.token_bytes(32)).decode("ascii")

    def docker(*args, check=True, **overrides):
        return command("docker", "--host", endpoint, *args, check=check, capture_output=True, timeout=60,
                       env={**env, **overrides}, start_new_session=True)

    ident = volume = None
    try:
        with defer_interrupts():
            candidate = docker("create", "--pull=missing", "--name", name, "--label", "radiomanager.storage-test=" + name,
                "--env", "AZURITE_ACCOUNTS", "--publish", "127.0.0.1::10000", "--publish", "127.0.0.1::10001",
                "--publish", "127.0.0.1::10002", IMAGE, "azurite", "--location", "/data", "--blobHost", "0.0.0.0",
                "--queueHost", "0.0.0.0", "--tableHost", "0.0.0.0", "--skipApiVersionCheck", "--silent", "--disableTelemetry",
                AZURITE_ACCOUNTS="radiotest:" + key).stdout.strip()
            if not re.fullmatch(r"[a-f0-9]{64}", candidate):
                raise RuntimeError("Invalid created container ID")
            ident = candidate
        info = inspect(docker, "container", ident)
        volume = owned_volume(info, name, ident)
        docker("start", ident)
        info = inspect(docker, "container", ident)
        if owned_volume(info, name, ident) != volume:
            raise RuntimeError("Mount changed on startup")
        ports = loopback_ports(info)
        wait_ready(ports)
        connection = ";".join(["DefaultEndpointsProtocol=http", "AccountName=radiotest", "AccountKey=" + key]
            + [f"{kind}Endpoint=http://127.0.0.1:{port}/radiotest" for kind, port in ports.items()])
        run_suite(lane, env, connection, key)
    finally:
        with defer_interrupts():
            cleanup(docker, name, ident, volume)


def main():
    if sys.argv[1:] not in ([], ["foundation"], ["queue"], ["editorial"], ["processing"], ["search"], ["telegram"],
                            ["review"], ["runtime"], ["backup"], ["team-access"], ["maintenance"], ["web"], ["web-console"], ["preparation"],
                            ["telegram-links"], ["preparation-stories"]):
        raise SystemExit("Use no arguments for the full Storage suite, or a single named lane.")
    endpoint = local_daemon()
    path = os.environ.get("PATH", os.defpath)
    temp = ROOT / ".AI/artifacts/storage-cloud/tmp"
    command("git", "check-ignore", "--quiet", str(temp), env={"PATH": path})
    temp.mkdir(parents=True, exist_ok=True)

    def interrupted(signum, _frame):
        raise SystemExit(128 + signum)

    with tempfile.TemporaryDirectory(prefix="rm-", dir=temp) as root:
        home, tmp = Path(root) / "home", Path(root) / "tmp"
        home.mkdir(mode=0o700)
        tmp.mkdir(mode=0o700)
        previous = signal.signal(signal.SIGTERM, interrupted)
        try:
            with_fixture(next(iter(sys.argv[1:]), None), endpoint, {"PATH": path, "HOME": str(home), "TMPDIR": str(tmp)})
        finally:
            signal.signal(signal.SIGTERM, previous)


if __name__ == "__main__":
    main()
