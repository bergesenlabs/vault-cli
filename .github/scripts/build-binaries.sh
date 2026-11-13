#!/usr/bin/env bash
# Builds both release targets twice from the checked-out commit, each round
# from a clean bin/ and obj/, and fails on any byte of difference between the
# rounds (ADR 0015, "Packaging and distribution": what ships must be
# reproducible, and if it cannot be, that reopens the decision rather than
# shipping it).
#
#   build-binaries.sh VERSION OUTPUT
#
# VERSION is the tag's MAJOR.MINOR.PATCH, stamped into the assembly so that
# `vault --version` and the user agent name the release. OUTPUT receives
# first/<rid>/ and second/<rid>/; keep it outside the checkout, so the tree
# stays clean for the guard that runs after this.
#
# The targets' settings live in src/Vault.Cli/Vault.Cli.csproj, keyed on the
# runtime identifier: linux-x64 is native AOT, win-x64 the self-contained
# trimmed single file. Restore is locked to each target's own lock file.
set -euo pipefail

version="${1:?usage: build-binaries.sh VERSION OUTPUT}"
output="${2:?usage: build-binaries.sh VERSION OUTPUT}"

if [[ ! "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
  echo "::error::'${version}' is not MAJOR.MINOR.PATCH" >&2
  exit 1
fi

project=src/Vault.Cli/Vault.Cli.csproj
targets=(linux-x64 win-x64)

publish() {
  local rid="$1" destination="$2"
  rm -rf src/Vault.Cli/bin src/Vault.Cli/obj
  dotnet publish "$project" \
    --configuration Release \
    --runtime "$rid" \
    --output "$destination" \
    -p:Version="$version" \
    -p:ContinuousIntegrationBuild=true \
    -p:RestoreLockedMode=true
}

rm -rf "$output"
for round in first second; do
  for rid in "${targets[@]}"; do
    echo "::group::${round} build, ${rid}"
    publish "$rid" "${output}/${round}/${rid}"
    echo "::endgroup::"
  done
done
rm -rf src/Vault.Cli/bin src/Vault.Cli/obj

status=0
for rid in "${targets[@]}"; do
  first="${output}/first/${rid}"
  second="${output}/second/${rid}"
  # The same set of files, then the same bytes in each.
  if ! diff --recursive --brief "$first" "$second"; then
    echo "::error::${rid}: the two builds of one commit differ" >&2
    status=1
    continue
  fi
  while IFS= read -r -d '' file; do
    relative="${file#"${first}/"}"
    if cmp -- "$file" "${second}/${relative}"; then
      echo "${rid}/${relative}: identical across both builds ($(sha256sum < "$file" | cut -d' ' -f1))"
    else
      echo "::error::${rid}/${relative} differs between two builds of one commit" >&2
      status=1
    fi
  done < <(find "$first" -type f -print0 | sort -z)
done
exit "$status"
