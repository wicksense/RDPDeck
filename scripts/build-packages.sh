#!/usr/bin/env bash
set -euo pipefail

# Cross-compiles and packages RDPDeck portable ZIPs for win-x64 and win-arm64 from Linux.
# Note: Use scripts/build-packages.ps1 on native Windows CI runners for authoritative release builds.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
OUT_DIR="${REPO_ROOT}/artifacts/packages"
PROJECT="${REPO_ROOT}/src/RDPDeck/RDPDeck.csproj"

export PATH="${HOME}/.dotnet:${PATH}"

NUGET_GLOBAL_PACKAGES="$(dotnet nuget locals global-packages --list | sed -E 's/^global-packages:[[:space:]]*//')"
DOTNET_ROOT_DIR="$(dirname "$(command -v dotnet)")"

rm -rf "${OUT_DIR}"
mkdir -p "${OUT_DIR}"

bundle_runtime_licenses() {
    local stage_dir="$1"
    local rid="$2"
    local deps_json="${stage_dir}/RDPDeck.deps.json"
    local licenses_dir="${stage_dir}/licenses"

    mkdir -p "${licenses_dir}"

    python3 - "${deps_json}" "${rid}" "${NUGET_GLOBAL_PACKAGES}" "${DOTNET_ROOT_DIR}" "${licenses_dir}" <<'PYEOF'
import json, os, shutil, sys

deps_path, rid, nuget_root, dotnet_root, licenses_dir = sys.argv[1:6]
with open(deps_path, "r", encoding="utf-8") as f:
    deps = json.load(f)

libraries = deps.get("libraries", {})

def find_pack_version(prefix):
    for key in libraries:
        if key.lower().startswith(prefix.lower() + "/"):
            return key.split("/", 1)[1]
    return None

netcore_ver = find_pack_version(f"runtimepack.Microsoft.NETCore.App.Runtime.{rid}")
desktop_ver = find_pack_version(f"runtimepack.Microsoft.WindowsDesktop.App.Runtime.{rid}")

if not netcore_ver or not desktop_ver:
    sys.stderr.write(f"ERROR: Could not determine redistributed runtime pack versions from {deps_path}\n")
    sys.exit(1)

def locate_pack_file(pack_id, version, candidate_names):
    roots = [
        os.path.join(nuget_root, pack_id.lower(), version),
        os.path.join(dotnet_root, "packs", pack_id, version),
    ]
    for root in roots:
        for name in candidate_names:
            p = os.path.join(root, name)
            if os.path.isfile(p) and os.path.getsize(p) > 0:
                return p
    return None

required = [
    (
        f"Microsoft.NETCore.App.Runtime.{rid}",
        netcore_ver,
        ["LICENSE.TXT", "LICENSE.txt", "LICENSE"],
        "dotnet-runtime-LICENSE.TXT",
    ),
    (
        f"Microsoft.NETCore.App.Runtime.{rid}",
        netcore_ver,
        ["THIRD-PARTY-NOTICES.TXT", "THIRD-PARTY-NOTICES.txt"],
        "dotnet-runtime-THIRD-PARTY-NOTICES.TXT",
    ),
    (
        f"Microsoft.WindowsDesktop.App.Runtime.{rid}",
        desktop_ver,
        ["LICENSE", "LICENSE.TXT", "LICENSE.txt"],
        "windowsdesktop-LICENSE.TXT",
    ),
]

for pack_id, ver, names, dest_name in required:
    src = locate_pack_file(pack_id, ver, names)
    if not src:
        sys.stderr.write(f"ERROR: Missing required runtime license/notice file for {pack_id} {ver} ({names})\n")
        sys.exit(1)
    dst = os.path.join(licenses_dir, dest_name)
    shutil.copy2(src, dst)
    print(f"    Bundled {dest_name} ({os.path.getsize(dst)} bytes) from {pack_id} {ver}")
PYEOF
}

verify_zip_contents() {
    local zip_path="$1"
    local self_contained="$2"

    python3 - "${zip_path}" "${self_contained}" <<'PYEOF'
import sys, zipfile

zip_path, sc_flag = sys.argv[1:3]
is_sc = sc_flag.lower() == "true"

required = ["LICENSE", "THIRD-PARTY-NOTICES.md"]
if is_sc:
    required += [
        "licenses/dotnet-runtime-LICENSE.TXT",
        "licenses/dotnet-runtime-THIRD-PARTY-NOTICES.TXT",
        "licenses/windowsdesktop-LICENSE.TXT",
    ]

forbidden_substrings = ["ScreenshotGenerator", ".Tests.", "xunit"]

with zipfile.ZipFile(zip_path, "r") as zf:
    infos = {i.filename.replace("\\", "/"): i for i in zf.infolist()}
    for req in required:
        if req not in infos or infos[req].file_size == 0:
            sys.stderr.write(f"ERROR: Package {zip_path} is missing non-empty required file '{req}'\n")
            sys.exit(1)
    for name in infos:
        for bad in forbidden_substrings:
            if bad.lower() in name.lower():
                sys.stderr.write(f"ERROR: Package {zip_path} contains forbidden non-production file '{name}'\n")
                sys.exit(1)

print(f"    Verified ZIP notices & isolation for {zip_path} ({len(required)} required notice files present)")
PYEOF
}

package_variant() {
    local rid="$1"
    local self_contained="$2"
    local suffix="$3"

    local stage_dir="${OUT_DIR}/staging/RDPDeck-${rid}${suffix}"
    local zip_path="${OUT_DIR}/RDPDeck-${rid}${suffix}.zip"

    echo ""
    echo "==> Publishing ${rid} (self-contained=${self_contained})..."
    rm -rf "${stage_dir}"

    dotnet publish "${PROJECT}" \
        -c Release \
        -r "${rid}" \
        --self-contained "${self_contained}" \
        -p:PublishTrimmed=false \
        -p:PublishAot=false \
        -p:PublishSingleFile=false \
        -p:DebugSymbols=false \
        -p:DebugType=None \
        -o "${stage_dir}"

    cp "${REPO_ROOT}/LICENSE" "${stage_dir}/LICENSE"
    cp "${REPO_ROOT}/THIRD-PARTY-NOTICES.md" "${stage_dir}/THIRD-PARTY-NOTICES.md"
    if [[ -f "${REPO_ROOT}/README.md" ]]; then
        cp "${REPO_ROOT}/README.md" "${stage_dir}/README.md"
    fi

    if [[ "${self_contained}" == "true" ]]; then
        echo "==> Bundling redistributed .NET runtime license & third-party notice texts (RDP-009)..."
        bundle_runtime_licenses "${stage_dir}" "${rid}"
    fi

    echo "==> Verifying PE architecture for ${rid}${suffix}..."
    python3 "${SCRIPT_DIR}/verify-arch.py" --dir "${stage_dir}" --expected "${rid}"

    echo "==> Creating ZIP package: $(basename "${zip_path}")..."
    (cd "${stage_dir}" && zip -q -r "${zip_path}" .)

    verify_zip_contents "${zip_path}" "${self_contained}"
}

package_variant "win-x64"   "false" ""
package_variant "win-arm64" "false" ""
package_variant "win-x64"   "true"  "-self-contained"
package_variant "win-arm64" "true"  "-self-contained"

echo ""
echo "==> Generating SHA-256 checksums..."
(cd "${OUT_DIR}" && sha256sum RDPDeck-*.zip > SHA256SUMS.txt)
cat "${OUT_DIR}/SHA256SUMS.txt"

rm -rf "${OUT_DIR}/staging"
echo ""
echo "Packages created in: ${OUT_DIR}"
