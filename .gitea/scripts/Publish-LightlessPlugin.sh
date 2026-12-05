#!/usr/bin/env bash
set +x
set -euo pipefail

if [[ -z "${SIXLABORS_LICENSE:-}" ]]; then
  echo "SIXLABORS_LICENSE is required for Release builds" >&2
  exit 1
fi

license_file="$(mktemp)"
trap 'rm -f -- "$license_file"' EXIT
printf '%s' "$SIXLABORS_LICENSE" > "$license_file"
unset SIXLABORS_LICENSE
export SixLaborsLicenseFile="$license_file"

dotnet publish LightlessSync/LightlessSync.csproj \
  --configuration Release \
  --no-restore \
  -p:Platform=x64 \
  -p:RunAnalyzers=true \
  -p:RunAnalyzersDuringBuild=true \
  -m:3 \
  "$@"
