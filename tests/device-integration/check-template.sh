#!/usr/bin/env bash
# Generates an adapter from dotnet/integrations/templates/ta-vms-integration and proves that it builds, passes
# its contract tests, and (with --docker) builds its image. Every artifact it creates is removed,
# including the template cache in an isolated DOTNET_CLI_HOME.
#
#   tests/device-integration/check-template.sh
#   tests/device-integration/check-template.sh --docker
set -euo pipefail

usage() {
  echo "usage: $0 [--docker]" >&2
  exit 2
}

docker_mode=false
case "${1:-}" in
  "") ;;
  --docker) docker_mode=true ;;
  *) usage ;;
esac
[[ $# -le 1 ]] || usage

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd "$script_dir/../.." && pwd)
template="$repo/dotnet/integrations/templates/ta-vms-integration"
# A per-run tag: a fixed one would make the trap delete an image the developer already had.
image="acme-integration-smoke:$$"

cli_home=$(mktemp -d)
work_dir=""
out_dir=""

cleanup() {
  if [[ $docker_mode == true ]]; then
    docker image rm -f "$image" >/dev/null 2>&1 || true
    [[ -n "$out_dir" ]] && rm -rf "$out_dir"
  fi
  [[ -n "$work_dir" ]] && rm -rf "$work_dir"
  rm -rf "$cli_home"
}
trap cleanup EXIT

if [[ $docker_mode == true ]]; then
  if ! command -v docker >/dev/null 2>&1 || ! docker info >/dev/null 2>&1; then
    echo "Docker is not available; --docker requires a running daemon" >&2
    exit 1
  fi
  # The generated Dockerfile copies from the checkout root, so it must be generated there. The
  # relative SDK paths are the same on the host and inside the image's /src tree.
  out_dir="$repo/dotnet/integrations/Acme.Integration"
  sdk_root=".."
  sdk_root_tests="../.."
  if [[ -e "$out_dir" ]]; then
    echo "refusing to overwrite $out_dir" >&2
    exit 1
  fi
else
  work_dir=$(mktemp -d)
  out_dir="$work_dir/dotnet/integrations/Acme.Integration"
  sdk_root="$repo/dotnet/integrations"
  sdk_root_tests="$repo/dotnet/integrations"
fi

mkdir -p "$(dirname "$out_dir")"
export DOTNET_CLI_HOME="$cli_home"

dotnet new install "$template" >/dev/null
dotnet new ta-vms-integration \
  -n Acme.Integration \
  -o "$out_dir" \
  --integration acme \
  --kind acme_sensor \
  --port 5161 \
  --sdkRoot "$sdk_root" \
  --sdkRootTests "$sdk_root_tests"

dotnet test "$out_dir/Tests/Acme.Integration.Tests.csproj" --nologo

# A missed substitution is a broken template, not a cosmetic issue: the generated project would
# point at paths or an integration id the author never chose.
if grep -R -n --exclude-dir=bin --exclude-dir=obj \
  -E 'Company\.Integration|__INTEGRATION__|__KIND__|__PORT__|__SDK_ROOT(_TESTS)?__' "$out_dir"; then
  echo "template placeholders remain in $out_dir" >&2
  exit 1
fi

if [[ $docker_mode == true ]]; then
  docker build -f "$out_dir/Dockerfile" -t "$image" "$repo"
fi

echo "template check passed"
