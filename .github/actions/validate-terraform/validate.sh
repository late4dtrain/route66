#!/usr/bin/env bash
set -euo pipefail
test "$(git -C candidate rev-parse HEAD)" = "$GITHUB_SHA"
test "$(id -u)" != 0
image=hashicorp/terraform:1.16.6@sha256:bfffc1ded5fbf0a17beaaf22eb4793980abdb19d0761ff6a3a0efb2ab4d9b316
sandbox=(--rm --init -i --user "$(id -u):$(id -g)" --cap-drop ALL --security-opt no-new-privileges
         --read-only --log-driver none --pids-limit 256 --memory 2g --cpus 2
         --tmpfs /tmp:rw,exec,nosuid,nodev,size=1g,mode=1777 --workdir /tmp
         -e HOME=/tmp -e CHECKPOINT_DISABLE=1 -e TF_IN_AUTOMATION=true --entrypoint /bin/sh)

# Only fixed provider declarations reach the networked downloader. The candidate roots
# never run on the host or in this container, including during Terraform initialization.
mirror="$(mktemp "$RUNNER_TEMP/terraform-providers.XXXXXXXX")"
docker run "${sandbox[@]}" "$image" -ec '
  cat > versions.tf
  terraform providers mirror -platform=linux_amd64 mirror >&2
  tar cf - mirror
' > "$mirror" <<'PROVIDERS'
terraform {
  required_providers {
    azurerm = { source = "hashicorp/azurerm", version = "= 5.10.0" }
    azapi   = { source = "Azure/azapi", version = "= 2.14.0" }
  }
}
PROVIDERS

# Feed only the selected revision and root. Keep all candidate output, including any
# workflow commands emitted by tests, out of runner logs.
for root in deploy/azure/terraform deploy/azure/bootstrap deploy/azure/access; do
  echo "Validating $root"
  git -C candidate archive "$GITHUB_SHA:$root" |
    docker run "${sandbox[@]}" --network none \
      --mount "type=bind,source=$mirror,target=/providers.tar,readonly" "$image" -ec '
      test "$(id -u)" != 0
      test ! -e /var/run/docker.sock
      test ! -e /run/docker.sock
      test -z "${DOCKER_HOST:-}"
      test -z "${GITHUB_TOKEN:-}"
      test -z "${ACTIONS_ID_TOKEN_REQUEST_TOKEN:-}"
      tar xf /providers.tar
      mkdir source
      cd source
      tar xf -
      test -f .terraform.lock.hcl
      test ! -e .terraform
      test -f tests/scope.tftest.hcl || test -f tests/boundary.tftest.hcl
      terraform fmt -check -recursive || exit 10
      terraform init -backend=false -input=false -lockfile=readonly -plugin-dir=/tmp/mirror || exit 11
      terraform validate -no-color || exit 12
      terraform test -no-color || exit 13
    ' >/dev/null 2>&1 || {
      case "$?" in
        10) echo "Formatting failed for $root" ;;
        11) echo "Offline provider initialization failed for $root" ;;
        12) echo "Configuration validation failed for $root" ;;
        13) echo "Mocked Terraform tests failed for $root" ;;
        *) echo "Isolation or input check failed for $root" ;;
      esac
      exit 1
    }
  echo "Formatting, offline validation and tests passed for $root"
done
