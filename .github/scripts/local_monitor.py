"""Verify the candidate receiver, health checks, Prometheus rules and Grafana over loopback."""

from base64 import b64encode
from hashlib import sha256, sha512
import json
from pathlib import Path
import re
import subprocess
import tempfile
from uuid import uuid4

from certification_drills import local_config


BUILD = Path(__file__).resolve().parents[2] / "build"
GUIDE = BUILD.parent / "docs" / "operations"
IMAGES = ("mcr.microsoft.com/dotnet/aspnet:10.0", "prom/prometheus:v3.5.0", "grafana/grafana:12.3.2")
FIRING = ("detectionMs", "faultScrapedMs", "dashboardFaultMs", "ruleActiveAtMs",
          "rulePendingMs", "firingEvaluationMs", "ruleFiringMs", "notificationMs")
CLEARING = ("recoveryMs", "clearScrapedMs", "dashboardClearMs", "ruleInactiveMs", "resolutionMs")
MEASUREMENTS = (*FIRING, "firingMs", *CLEARING, "clearedMs")


def _invoke(env, *args, timeout=90, check=True):
    result = subprocess.run(args, env=env, capture_output=True, text=True, encoding="utf-8",
                            errors="replace", timeout=timeout)
    if check and result.returncode:
        # The tool's error stream can contain host paths, credentials or request bodies.
        raise RuntimeError(f"Local monitor {args[0]} {args[1]} failed with code {result.returncode}")
    return result.stdout.strip()


def _check_engine(env):
    endpoint = env.get("DOCKER_HOST") if not env.get("DOCKER_CONTEXT") else None
    endpoint = endpoint or _invoke(env, "docker", "context", "inspect", "--format",
                                   '{{(index .Endpoints "docker").Host}}')
    if not (endpoint.startswith("unix:///") or endpoint in {
            "npipe:////./pipe/docker_engine", "npipe:////./pipe/dockerDesktopLinuxEngine"}):
        raise ValueError("Monitoring requires a local Docker socket")


def _publish(pack, work, env):
    config = local_config(pack)
    versions = {}
    for component in ("AzureServiceBus", "Operations"):
        prefix = f"Late4dTrain.Route66.{component}.Extensions.Microsoft.DependencyInjection."
        candidates = list((pack / "feed").glob(prefix + "*.nupkg"))
        if len(candidates) != 1:
            raise ValueError("Expected a single version of each monitoring dependency")
        version = candidates[0].stem.removeprefix(prefix)
        if not re.fullmatch(r"\d+\.\d+\.\d+-smoke", version):
            raise ValueError("Expected smoke package versions")
        versions[component] = version
    _invoke(env, "dotnet", "publish", BUILD / "LocalMonitor/LocalMonitor.csproj", "--configuration", "Release",
            "--configfile", config, "--artifacts-path", work / "artifacts", "--output", work / "driver",
            f"-p:RestorePackagesPath={work / 'packages'}", "-p:NuGetAudit=false",
            f"-p:ServiceBusVersion={versions['AzureServiceBus']}", f"-p:OperationsVersion={versions['Operations']}",
            timeout=180)
    # Verify the restored graph against the private feed, including transitive Route66 packages.
    assets = json.loads((work / "artifacts/obj/LocalMonitor/project.assets.json").read_text(encoding="utf-8-sig"))
    for key, library in assets["libraries"].items():
        if key.startswith("Late4dTrain.Route66."):
            package = pack / "feed" / (key.replace("/", ".") + ".nupkg")
            if b64encode(sha512(package.read_bytes()).digest()).decode() != library["sha512"]:
                raise RuntimeError("Restored package differs from the local candidate")
    return versions


def _configure(work, extended):
    prom = work / "prometheus"
    prom.mkdir()
    rules = (GUIDE / "alerts.yml").read_bytes()
    if not extended:
        rules = rules.replace(b"interval: 30s", b"interval: 1s").replace(b"interval: 10s", b"interval: 1s")
        rules = rules.replace(b"for: 1m", b"for: 3s").replace(b"keep_firing_for: 2m", b"keep_firing_for: 4s")
    (prom / "alerts.yml").write_bytes(rules)
    (prom / "config.yml").write_text(f"""global:
  scrape_interval: {'15s' if extended else '1s'}
  scrape_timeout: 1s
rule_files: [/settings/alerts.yml]
scrape_configs:
  - job_name: route66
    static_configs:
      - targets: ['127.0.0.1:8080']
alerting:
  alertmanagers:
    - static_configs:
        - targets: ['127.0.0.1:8080']
""", encoding="utf-8")
    grafana = work / "grafana"
    for directory in ("dashboards", "datasources", "panels"):
        (grafana / directory).mkdir(parents=True)
    (grafana / "datasources/source.yaml").write_text("""apiVersion: 1
datasources:
  - name: Local
    uid: local
    access: proxy
    type: prometheus
    url: http://127.0.0.1:9090
    isDefault: true
""", encoding="utf-8")
    (grafana / "dashboards/provider.yaml").write_text("""apiVersion: 1
providers:
  - name: Route66
    type: file
    options:
      path: /settings/panels
""", encoding="utf-8")
    model = (GUIDE / "dashboard.json").read_text(encoding="utf-8")
    (grafana / "panels/dashboard.json").write_text(model.replace("${DS_PROMETHEUS}", "local"), encoding="utf-8")
    return {key: sha256(p.read_bytes()).hexdigest() for key, p in (
        ("sourceRules", GUIDE / "alerts.yml"), ("sourceDashboard", GUIDE / "dashboard.json"),
        ("loadedRules", prom / "alerts.yml"), ("loadedDashboard", grafana / "panels/dashboard.json"))}


def _evidence(raw, extended, failure_path=None):
    try:
        result = json.loads(raw)
    except ValueError:
        raise RuntimeError("Monitoring host returned no valid result") from None
    if not isinstance(result, dict):
        raise RuntimeError("Monitoring host returned no valid result")
    observed = result.get("timings")
    timings = {key: observed[key] for key in MEASUREMENTS
               if isinstance(observed, dict) and type(observed.get(key)) is int and 0 < observed[key] <= 600_000}

    def fail(stage, message):
        # A timeout can leave useful partial observations. Never retain arbitrary host output.
        if failure_path is not None:
            with failure_path.open("x", encoding="utf-8") as stream:
                json.dump({"status": "failed", "profile": "default" if extended else "accelerated",
                           "stage": stage, **timings}, stream, indent=2)
                stream.write("\n")
        raise RuntimeError(message)

    if result.get("status") != "passed":
        stage = result.get("stage")
        if stage not in ("startup", "dashboard", "baseline", "inject", "firing",
                         "deliver", "clearing", "shutdown"):
            stage = "unknown"
        fail(stage, "Local monitor failed at " + stage)
    if len(timings) != len(MEASUREMENTS):
        fail("measurements", "Missing monitoring timings")
    if (max(timings[k] for k in FIRING) > timings["firingMs"]
            or max(timings[k] for k in CLEARING) > timings["clearedMs"]
            or timings["rulePendingMs"] > timings["ruleFiringMs"]):
        fail("measurements", "Inconsistent monitoring timings")
    if extended and (timings["detectionMs"] > 74_000 or timings["firingMs"] > 149_000):
        fail("bound", "Default readiness or alert detection exceeded the documented bound")
    return timings


def _exercise(work, env, images, extended):
    label = "route66.monitor=" + uuid4().hex

    def docker(*args, **kwargs):
        return _invoke(env, "docker", *args, **kwargs)

    def start(image, network, mount, options, *args):
        target = "/driver" if mount == "driver" else "/settings"
        return docker("run", "--detach", "--label", label, "--network", network, "--read-only",
                      "--cap-drop", "ALL", "--tmpfs", "/tmp:rw,noexec,nosuid,size=64m",
                      "--mount", f"type=bind,source={work / mount},target={target},readonly", *options,
                      images[image], *args)

    try:
        host = start(IMAGES[0], "none", "driver", ["--workdir", "/driver"], "dotnet", "LocalMonitor.dll",
                     "extended" if extended else "quick")
        network = "container:" + host
        start(IMAGES[1], network, "prometheus", ["--tmpfs", "/prometheus:rw,noexec,nosuid,size=96m,mode=1777"],
              "--config.file=/settings/config.yml", "--web.listen-address=127.0.0.1:9090",
              "--storage.tsdb.path=/prometheus")
        start(IMAGES[2], network, "grafana", [
            "--tmpfs", "/var/lib/grafana:rw,nosuid,size=96m,mode=1777",
            "--env", "GF_SERVER_HTTP_ADDR=127.0.0.1", "--env", "GF_PATHS_PROVISIONING=/settings",
            "--env", "GF_ANALYTICS_REPORTING_ENABLED=false", "--env", "GF_ANALYTICS_CHECK_FOR_UPDATES=false",
            "--env", "GF_PLUGINS_PREINSTALL_DISABLED=true", "--env", "GF_PLUGINS_PUBLIC_KEY_RETRIEVAL_DISABLED=true",
            "--env", "GF_ANALYTICS_CHECK_FOR_PLUGIN_UPDATES=false", "--env", "GF_AUTH_ANONYMOUS_ENABLED=true",
            "--env", "GF_AUTH_BASIC_ENABLED=false", "--env", "GF_AUTH_DISABLE_LOGIN_FORM=true",
            "--env", "GF_AUTH_ANONYMOUS_ORG_ROLE=Viewer"])
        code = docker("wait", host, timeout=600 if extended else 300)
        evidence = _evidence(docker("logs", "--tail", "1", host), extended, work.parent / "timing-failure.json")
        if code != "0":
            raise RuntimeError("Monitor did not shut down successfully")
        return evidence
    finally:
        # Also handle Ctrl+C after Docker created a container but before it returned the ID.
        def owned():
            return docker("ps", "--all", "--quiet", "--no-trunc", "--filter", "label=" + label).splitlines()
        for container in owned():
            try:
                docker("rm", "--force", "--volumes", container, check=False)
            except (OSError, subprocess.TimeoutExpired):
                # A timed-out removal may have succeeded. Check the label again
                # after attempting all other containers belonging to this run.
                continue
        if owned():
            raise RuntimeError("Local monitoring containers still exist for " + label)


def run(pack_root: Path, output: Path, env: dict[str, str], *, extended: bool = False) -> dict:
    """Run a private monitoring stack and return only counters, hashes and local timings."""
    if any(output.iterdir()):
        raise ValueError("Use a fresh monitoring output directory")
    _check_engine(env)
    images = {}
    for image in IMAGES:
        args = ("docker", "image", "inspect", "--format", "{{.Id}}", image)
        image_id = _invoke(env, *args, check=False)
        if not image_id:
            _invoke(env, "docker", "pull", image, timeout=300)
            image_id = _invoke(env, *args)
        if not re.fullmatch(r"sha256:[a-f0-9]{64}", image_id):
            raise RuntimeError("Unable to pin a monitoring image")
        images[image] = image_id

    with tempfile.TemporaryDirectory(dir=output.resolve()) as tmp:
        work = Path(tmp)
        versions = _publish(pack_root.resolve(), work, env)
        hashes = _configure(work, extended)
        timings = _exercise(work, env, images, extended)
    result = {"status": "passed", "profile": "default" if extended else "accelerated",
              "images": images, "packages": versions, "sha256": hashes,
              "fault": "sdk_receive_callbacks", "notification": "local_firing_and_resolved",
              "dashboard": "route66-operations", **timings}
    return result
