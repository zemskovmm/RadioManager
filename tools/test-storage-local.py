#!/usr/bin/env python3
"""Run regressions with owned loopback Storage and, for migration, MySQL fixtures."""
import base64
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
IMAGE = "mcr.microsoft.com/azure-storage/azurite@sha256:647c63a91102a9d8e8000aab803436e1fc85fbb285e7ce830a82ee5d6661cf37"
MYSQL_IMAGE = "mysql@sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902"
NAME = "radiomanager-storage-" + secrets.token_hex(6)
LABEL = "radiomanager.storage-test=" + NAME
DOTNET = ROOT / ".local/dotnet/dotnet"


def command(*args, **kwargs):
    return subprocess.run(args, cwd=ROOT, check=True, text=True, **kwargs)


def main():
    if sys.argv[1:] not in ([], ["foundation"], ["queue"], ["editorial"], ["processing"], ["search"], ["telegram"],
                            ["review"], ["runtime"], ["backup"], ["telegram-migration"], ["maintenance"], ["web"], ["web-console"]):
        raise SystemExit("Use no arguments for all suites, or a single named suite.")
    temp = ROOT / ".AI/artifacts/storage-cloud/tmp"
    command("git", "check-ignore", "--quiet", str(temp))
    temp.mkdir(parents=True, exist_ok=True)
    environment = os.environ.copy()
    environment.pop("RADIOMANAGER_TEST_MYSQL", None)
    key = base64.b64encode(secrets.token_bytes(32)).decode("ascii")
    environment["AZURITE_ACCOUNTS"] = "radiotest:" + key
    containers = []
    try:
        container = command("docker", "run", "--detach", "--rm", "--name", NAME, "--label", LABEL,
            "--env", "AZURITE_ACCOUNTS", "--publish", "127.0.0.1::10000", "--publish", "127.0.0.1::10001",
            "--publish", "127.0.0.1::10002", IMAGE, "azurite", "--blobHost", "0.0.0.0", "--queueHost",
            "0.0.0.0", "--tableHost", "0.0.0.0", "--skipApiVersionCheck", "--silent",
            env=environment, capture_output=True).stdout.strip()
        containers.append(container)
        info = json.loads(command("docker", "inspect", container, capture_output=True).stdout)[0]
        if info["Config"]["Labels"].get("radiomanager.storage-test") != NAME:
            raise RuntimeError("Fixture ownership mismatch")
        ports = {kind: info["NetworkSettings"]["Ports"][f"{port}/tcp"][0]["HostPort"]
                 for kind, port in (("Blob", 10000), ("Queue", 10001), ("Table", 10002))}
        for _ in range(60):
            try:
                urllib.request.urlopen(f"http://127.0.0.1:{ports['Blob']}/", timeout=1)
            except urllib.error.HTTPError:
                break
            except OSError:
                time.sleep(0.2)
        else:
            raise RuntimeError("Owned Azurite fixture did not become ready")
        environment["RADIOMANAGER_TEST_STORAGE"] = ";".join(["DefaultEndpointsProtocol=http", "AccountName=radiotest",
            "AccountKey=" + key] + [f"{kind}Endpoint=http://127.0.0.1:{port}/radiotest" for kind, port in ports.items()])
        environment["TMPDIR"] = str(temp)
        environment.pop("AZURITE_ACCOUNTS", None)
        if sys.argv[1:] in ([], ["backup"], ["telegram-migration"], ["maintenance"]):
            password = secrets.token_hex(32)
            mysql_environment = os.environ.copy()
            mysql_environment.update(MYSQL_ROOT_PASSWORD=password, MYSQL_ROOT_HOST="%", MYSQL_PWD=password)
            mysql = command("docker", "run", "--detach", "--rm", "--name", NAME + "-mysql", "--label", LABEL,
                "--env", "MYSQL_ROOT_PASSWORD", "--env", "MYSQL_ROOT_HOST", "--publish", "127.0.0.1::3306",
                "--tmpfs", "/var/lib/mysql", MYSQL_IMAGE, "--mysqlx=OFF", "--skip-log-bin",
                env=mysql_environment, capture_output=True).stdout.strip()
            containers.append(mysql)
            info = json.loads(command("docker", "inspect", mysql, capture_output=True).stdout)[0]
            if info["Id"] != mysql or info["Config"]["Labels"].get("radiomanager.storage-test") != NAME:
                raise RuntimeError("MySQL fixture ownership mismatch")
            port = info["NetworkSettings"]["Ports"]["3306/tcp"][0]["HostPort"]
            for _ in range(90):
                ready = subprocess.run(["docker", "exec", "--env", "MYSQL_PWD", mysql, "mysql",
                    "--protocol=TCP", "--host=127.0.0.1", "--user=root", "--connect-timeout=2", "--batch", "--skip-column-names",
                    "--execute", "SELECT 1"], cwd=ROOT, env=mysql_environment, capture_output=True, text=True, timeout=5)
                if ready.returncode == 0 and ready.stdout.strip() == "1":
                    break
                time.sleep(1)
            else:
                raise RuntimeError("Owned MySQL fixture did not become ready")
            environment["RADIOMANAGER_TEST_MYSQL"] = (
                f"Server=127.0.0.1;Port={port};User ID=root;Password={password};SSL Mode=None;AllowPublicKeyRetrieval=True")
            print("Owned disposable MySQL fixture ready; original databases are not used.", flush=True)
        print("Running isolated Azure Storage suite: " + (sys.argv[1] if len(sys.argv) > 1 else "all"), flush=True)
        if sys.argv[1:] in (["web"], ["web-console"]):
            mode = "--cloud" if sys.argv[1] == "web" else "--cloud-console"
            command(str(DOTNET), "run", "--project", "tests/RadioManager.Web.Tests", "--", mode, env=environment)
        else:
            command(str(DOTNET), "run", "--project", "tests/RadioManager.Storage.Tests", "--", *sys.argv[1:], env=environment)
    finally:
        errors = []
        for container in reversed(containers):
            try:
                info = json.loads(command("docker", "inspect", container, capture_output=True).stdout)[0]
                if info["Id"] != container or info["Config"]["Labels"].get("radiomanager.storage-test") != NAME:
                    raise RuntimeError("Refusing cleanup: fixture ownership changed")
                command("docker", "stop", "--time", "5", container, capture_output=True)
            except Exception as error:
                errors.append(error)
        if errors:
            raise RuntimeError("Owned fixture cleanup incomplete; preserve remaining evidence.") from errors[0]
        if containers:
            print("Removed all owned disposable Storage/MySQL fixtures.", flush=True)


if __name__ == "__main__":
    main()
