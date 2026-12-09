#!/usr/bin/env bash
set -euo pipefail

# Build Nop.Plugin.Payments.Paymos against a real nopCommerce 4.80 checkout
# and produce a clean, nopCommerce Marketplace-ready ZIP with root uploadedItems.json.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
NOP_DIR="${1:-}"
OUTPUT_ZIP="${2:-${REPO_ROOT}/dist/paymos-nopcommerce-4.80.zip}"

if [[ -z "${NOP_DIR}" ]]; then
  echo "Usage: $0 <path-to-nopCommerce-4.80-checkout> [output-zip-path]" >&2
  exit 1
fi

if [[ ! -f "${NOP_DIR}/src/Presentation/Nop.Web/Nop.Web.csproj" ]]; then
  echo "Error: '${NOP_DIR}' does not look like a nopCommerce 4.80 checkout (missing src/Presentation/Nop.Web/Nop.Web.csproj)." >&2
  exit 1
fi

PLUGINS_DIR="${NOP_DIR}/src/Plugins"
rm -rf "${PLUGINS_DIR}/Paymos.Nop.Core" "${PLUGINS_DIR}/Nop.Plugin.Payments.Paymos"
cp -R "${REPO_ROOT}/src/Paymos.Nop.Core" "${PLUGINS_DIR}/Paymos.Nop.Core"
cp -R "${REPO_ROOT}/src/Nop.Plugin.Payments.Paymos" "${PLUGINS_DIR}/Nop.Plugin.Payments.Paymos"

# Clean any local bin/obj artifacts from copied source before building.
rm -rf "${PLUGINS_DIR}/Paymos.Nop.Core/bin" "${PLUGINS_DIR}/Paymos.Nop.Core/obj" \
       "${PLUGINS_DIR}/Nop.Plugin.Payments.Paymos/bin" "${PLUGINS_DIR}/Nop.Plugin.Payments.Paymos/obj"

echo "Building Nop.Web (Release) for plugin assembly deduplication..."
dotnet build "${NOP_DIR}/src/Presentation/Nop.Web/Nop.Web.csproj" --configuration Release

echo "Building Nop.Plugin.Payments.Paymos (Release) against nopCommerce 4.80..."
dotnet build "${PLUGINS_DIR}/Nop.Plugin.Payments.Paymos/Nop.Plugin.Payments.Paymos.csproj" --configuration Release

BUILT_PLUGIN_DIR="${NOP_DIR}/src/Presentation/Nop.Web/Plugins/Payments.Paymos"
if [[ ! -f "${BUILT_PLUGIN_DIR}/Nop.Plugin.Payments.Paymos.dll" ]]; then
  echo "Error: Built plugin DLL not found at ${BUILT_PLUGIN_DIR}/Nop.Plugin.Payments.Paymos.dll" >&2
  exit 1
fi
if [[ ! -f "${BUILT_PLUGIN_DIR}/Paymos.Nop.Core.dll" ]]; then
  echo "Error: Paymos.Nop.Core.dll not found at ${BUILT_PLUGIN_DIR}/Paymos.Nop.Core.dll" >&2
  exit 1
fi

STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "${STAGE_DIR}"' EXIT

mkdir -p "${STAGE_DIR}/4.80/Payments.Paymos/Views"
cp "${REPO_ROOT}/uploadedItems.json" "${STAGE_DIR}/uploadedItems.json"
cp "${BUILT_PLUGIN_DIR}/plugin.json" "${STAGE_DIR}/4.80/Payments.Paymos/plugin.json"
cp "${BUILT_PLUGIN_DIR}/logo.jpg" "${STAGE_DIR}/4.80/Payments.Paymos/logo.jpg"
cp "${BUILT_PLUGIN_DIR}/Nop.Plugin.Payments.Paymos.dll" "${STAGE_DIR}/4.80/Payments.Paymos/Nop.Plugin.Payments.Paymos.dll"
cp "${BUILT_PLUGIN_DIR}/Paymos.Nop.Core.dll" "${STAGE_DIR}/4.80/Payments.Paymos/Paymos.Nop.Core.dll"
if [[ -f "${BUILT_PLUGIN_DIR}/Nop.Plugin.Payments.Paymos.deps.json" ]]; then
  cp "${BUILT_PLUGIN_DIR}/Nop.Plugin.Payments.Paymos.deps.json" "${STAGE_DIR}/4.80/Payments.Paymos/Nop.Plugin.Payments.Paymos.deps.json"
fi
cp -R "${BUILT_PLUGIN_DIR}/Views/." "${STAGE_DIR}/4.80/Payments.Paymos/Views/"

mkdir -p "$(dirname "${OUTPUT_ZIP}")"
rm -f "${OUTPUT_ZIP}"

python3 - "${STAGE_DIR}" "${OUTPUT_ZIP}" <<'PY'
import pathlib, sys, zipfile

stage = pathlib.Path(sys.argv[1])
out_zip = pathlib.Path(sys.argv[2])

with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for p in sorted(stage.rglob("*")):
        if p.is_file():
            rel = p.relative_to(stage).as_posix()
            zf.write(p, arcname=rel)

with zipfile.ZipFile(out_zip, "r") as zf:
    names = set(zf.namelist())

required = {
    "uploadedItems.json",
    "4.80/Payments.Paymos/plugin.json",
    "4.80/Payments.Paymos/Nop.Plugin.Payments.Paymos.dll",
    "4.80/Payments.Paymos/Paymos.Nop.Core.dll",
    "4.80/Payments.Paymos/logo.jpg",
    "4.80/Payments.Paymos/Views/Configure.cshtml",
    "4.80/Payments.Paymos/Views/PaymentInfo.cshtml",
    "4.80/Payments.Paymos/Views/_ViewImports.cshtml",
}
missing = sorted(required - names)
if missing:
    raise SystemExit(f"Marketplace ZIP missing required files: {missing}")

unexpected = sorted(n for n in names if n.startswith("4.80/Payments.Paymos/Nop.Web") or "/refs/" in n or n.endswith(".pdb"))
if unexpected:
    raise SystemExit(f"Marketplace ZIP contains unwanted host/debug files: {unexpected}")

print(f"Verified marketplace ZIP: {out_zip} ({len(names)} entries, {out_zip.stat().st_size} bytes)")
for entry in sorted(names):
    print(f"  {entry}")
PY
