#!/usr/bin/env bash
# Run from the trusted base checkout. Only the final container sees the merge archive.
set -euo pipefail

image=$(docker build --quiet - <<'DOCKERFILE'
FROM python:3.12-slim-bookworm@sha256:632b142d1919e68b62ff253ce73cec78dc0ea7ae7809f096f50e36311ac3d0b2 AS python
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e
COPY --from=python /usr/local/ /usr/local/
RUN ldconfig && python3 -c 'import ssl, xml.etree.ElementTree, subprocess'
RUN curl -fsSL --retry 3 -o age.tar.gz https://github.com/FiloSottile/age/releases/download/v1.4.0/age-v1.4.0-linux-amd64.tar.gz \
    && echo '63d2f666efd5456eff86c956449ecb322f2b6eb6c5a5af4714ebb318650867cd  age.tar.gz' | sha256sum -c - \
    && tar -xzf age.tar.gz -C /usr/local/bin --strip-components=1 age/age age/age-keygen
DOCKERFILE
)

# No socket, repository bind, runner environment, service credentials or host-side reporting script.
# Only fixed host-side labels can reach the workflow log, even on a candidate failure.
status=0
docker run --rm -i --init --user 1654:1654 --cap-drop ALL --security-opt no-new-privileges \
  --log-driver none --workdir /tmp -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=true \
  -e DOTNET_PROCESSOR_COUNT=2 \
  "$image" bash -ec '
    test ! -e /var/run/docker.sock
    test ! -e /run/docker.sock
    test -z "${DOCKER_HOST:-}"
    test "$(id -u)" != 0
    mkdir candidate
    cd candidate
    tar xf -
    python3 -B .github/scripts/release.py check || exit 10
    python3 -B -m unittest discover -s .github/scripts -p "test_*.py" || exit 11
    dotnet build build/aci-runner/AciRunner.csproj --configuration Release || exit 15
    dotnet test src/Route66.slnx --configuration Release -m:2 --filter "Category!=Integration" --logger trx --results-directory test-results || exit 12
    python3 -B .github/scripts/summarize_tests.py test-results || exit 13
    python3 -B .github/scripts/smoke_packages.py --audit-report artifacts/dependency-audit.json || exit 14
  ' >/dev/null 2>&1 || status=$?
case "$status" in
  0) echo "Isolated component, tooling and package checks passed." ;;
  10) echo "Package graph check failed." ;;
  11) echo "Python tests failed." ;;
  12|13) echo "Component tests or results check failed." ;;
  14) echo "Consumer smoke tests or dependency audit failed." ;;
  15) echo "ACI test launcher build failed." ;;
  *) echo "Isolated test setup or execution failed." ;;
esac
exit "$status"
