#!/usr/bin/env bash
set -euo pipefail

# Run the plugin's store tests against a real nopCommerce 4.80 checkout: its services, SQLite database and sample data.
# Without a path the latest release-4.80.* is cloned into a temporary folder, which is left for the system to clean up.

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NOP_DIR="${1:-}"

if [[ -z "${NOP_DIR}" ]]; then
  NOP_DIR="$(mktemp -d)/nopCommerce"
  TAG="$(git ls-remote --tags --refs https://github.com/nopSolutions/nopCommerce.git 'refs/tags/release-4.80.*' \
    | awk -F/ '{print $NF}' | grep -E '^release-4\.80\.[0-9]+$' | sort -V | tail -n 1)"
  git -c advice.detachedHead=false clone --quiet --depth 1 --branch "${TAG}" \
    https://github.com/nopSolutions/nopCommerce.git "${NOP_DIR}"
fi

if [[ ! -f "${NOP_DIR}/src/Tests/Nop.Tests/Nop.Tests.csproj" ]]; then
  echo "Error: '${NOP_DIR}' does not look like a nopCommerce 4.80 checkout (missing src/Tests/Nop.Tests/Nop.Tests.csproj)." >&2
  exit 1
fi
NOP_DIR="$(cd "${NOP_DIR}" && pwd)"

copy_project() { # <source folder> <parent folder inside the checkout>
  local target="${NOP_DIR:?}/src/${2:?}/$(basename "${1:?}")"
  rm -rf "${target:?}"
  mkdir -p "${target}"
  tar -C "$1" --exclude=./bin --exclude=./obj -cf - . | tar -C "${target}" -xf -
}
copy_project "${REPO_ROOT}/src/Paymos.Nop.Core" Plugins
copy_project "${REPO_ROOT}/src/Nop.Plugin.Payments.Paymos" Plugins
copy_project "${REPO_ROOT}/tests/Nop.Plugin.Payments.Paymos.Tests" Tests

# nopCommerce 4.80 targets .NET 9. Accept a newer SDK and runtime too: run outside the checkout, whose global.json
# pins the SDK, and let its build tools and the test host roll forward.
export DOTNET_ROLL_FORWARD=Major
cd "${REPO_ROOT}"
RESULTS="$(mktemp -d)"
dotnet test "${NOP_DIR}/src/Tests/Nop.Plugin.Payments.Paymos.Tests/Nop.Plugin.Payments.Paymos.Tests.csproj" \
  --configuration Release -p:SkipNopClear=true --results-directory "${RESULTS}" --logger "trx;LogFileName=results.trx"

# dotnet test exits with 0 when it finds no tests at all.
EXECUTED="$(grep -oE 'executed="[0-9]+"' "${RESULTS}/results.trx" | head -n 1 | tr -dc '0-9')"
if [[ "${EXECUTED:-0}" -eq 0 ]]; then
  echo "Error: no nopCommerce store tests were executed." >&2
  exit 1
fi
echo "nopCommerce store tests executed: ${EXECUTED}"
