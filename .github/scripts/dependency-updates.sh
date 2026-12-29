#!/usr/bin/env bash
# Writes the available updates of NuGet packages and GitHub Actions as Markdown, or nothing without any.
set -euo pipefail
cd "$(dirname "$0")/../.."
dotnet restore BuildPane.slnx >&2

packages() {
  dotnet list BuildPane.slnx package "$@" --format json |
    jq -r '[.projects[].frameworks[]? | (.topLevelPackages[]?, .transitivePackages[]?)] | unique_by(.id) | .[]
      | "- `\(.id)` \(.resolvedVersion)" + (if .latestVersion then " to \(.latestVersion)" else "" end) + (if .vulnerabilities then ": " + ([.vulnerabilities[] | "\(.severity) \(.advisoryurl)"] | join(", ")) else "" end)'
}

section() { if [ -n "$2" ]; then printf '## %s\n\n%s\n\n' "$1" "$2"; fi; }

vulnerable=$(packages --vulnerable --include-transitive)
outdated=$(packages --outdated)

actions=$(grep -hoE 'uses: [A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(/[^@ ]+)?@[0-9a-f]{40} # v[0-9.]+' .github/workflows/*.yml | sort -u | while read -r _ use _ current; do
  repository=$(cut -d@ -f1 <<< "$use" | cut -d/ -f1,2)
  latest=$(git ls-remote --tags --refs "https://github.com/$repository" 'v*' | sed 's#.*refs/tags/##' | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | sort -V | tail -n 1)
  # A pin such as v4 stands for every 4.x.
  if [ -n "$latest" ] && [ "$latest" != "$current" ] && [[ "$latest" != "$current".* ]]; then echo "- \`$repository\` $current to $latest"; fi
done)

section 'Packages with known vulnerabilities' "$vulnerable"
section 'Package updates' "$outdated"
section 'GitHub Actions updates' "$actions"
