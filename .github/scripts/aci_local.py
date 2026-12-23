"""Exercise the ACI bundle, shared loopback and evidence verification using local Docker only."""

import argparse
import re
import tempfile
from pathlib import Path

import azure_aci as aci
from azure_scope import utc, timestamp, require
from container_tests import Containers


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--accept-sql-server-eula", action="store_true", required=True)
    parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory).resolve()
        bundle = aci.build_bundle(root)
        services = Containers(False)
        services.images = {key: aci.FULL[key] for key in aci.SIZES}
        now = utc()
        record = dict(location="uksouth", deployment="ci-1-1", candidate="a" * 40, created=now,
                      expires=now + 1800, release="manual")
        group = aci.specification(record, "", "local", "", "local")
        with services.running():
            sdk = services.start_container("sdk", {}, ("--mount", f"type=bind,source={bundle.parent},target=/results",
                                                      "--workdir", "/tmp"), ("sleep", "infinity"))
            for container in group["properties"]["containers"]:
                name = container["name"]
                props = container["properties"]
                env = {item["name"]: item["secureValue"] for item in props["environmentVariables"]}
                keys = [arg for key in env for arg in ("--env", key)]
                if name == "sdk":
                    services.execute("sdk", "tar", "-xzf", "/results/suite.tar.gz")
                    output = services.docker("exec", *keys, sdk, "sh", "-c",
                                             "dotnet runner/AciRunner.dll || echo FAILED",
                                             variables=env, timeout=1000)
                    if output.endswith("FAILED"):
                        labels = [line for line in output.splitlines()
                                  if re.fullmatch(r"[A-Za-z0-9_. ]{1,120}", line)]
                        raise RuntimeError("Local ACI launcher failed: " + str(list(dict.fromkeys(labels))[-12:]))
                else:
                    cid = services.docker("create", "--network", "container:" + sdk, "--label", services.label,
                                          *keys, services.images[name], *props.get("command", ()), variables=env)
                    require(len(cid) == 64, "Invalid local service")
                    services.created[name] = cid
                    services.docker("start", cid)
        aci.verify_archive(bundle.parent / "evidence.zip", "local", timestamp(now))


if __name__ == "__main__":
    run()
