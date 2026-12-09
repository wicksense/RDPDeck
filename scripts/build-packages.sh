#!/usr/bin/env bash
set -euo pipefail

# Cross-compiles and packages RDPDeck portable ZIPs for win-x64 and win-arm64 from Linux.
# Note: Use scripts/build-packages.ps1 on native Windows CI runners for authoritative release builds.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
OUT_DIR="${REPO_ROOT}/artifacts/packages"
PROJECT="${REPO_ROOT}/src/RDPDeck/RDPDeck.csproj"

export PATH="${HOME}/.dotnet:${PATH}"

rm -rf "${OUT_DIR}"
mkdir -p "${OUT_DIR}"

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

    echo "==> Verifying PE architecture for ${rid}${suffix}..."
    python3 "${SCRIPT_DIR}/verify-arch.py" --dir "${stage_dir}" --expected "${rid}"

    echo "==> Creating ZIP package: $(basename "${zip_path}")..."
    (cd "${stage_dir}" && zip -q -r "${zip_path}" .)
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
