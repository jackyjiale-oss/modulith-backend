#!/usr/bin/env bash
# Prints which published releases the cross-version module check runs against (cross-version module check design, section 4.3): the
# oldest and the newest stable release of the checkout's major, as a JSON array on one line.
#
# Usage: bash build/scripts/resolve-compat-versions.sh [--props FILE] [--index FILE_OR_URL]
#   --props defaults to Version.props at the repository root (its <Version> gives the major).
#   --index defaults to nuget.org's flat container list of Modulith.Backend.Templates; a local file can stand in for the URL (the tests
#   do), so nothing here needs the network then.
# Output: ["1.0.0","1.1.0"], ["1.0.0"] when the oldest and the newest are the same release, or [] when the major has no stable
#   release yet (the check then skips). Release candidates and other majors are left out; the order is numeric (1.10 is newer than 1.9).
# Exit 1 on every failure (message on stderr starting `resolve-compat-versions:`): no <Version> in the props file, an index that
#   cannot be read or fetched, or an index that is not the version list (an error page, an empty body). A failure never prints [] because
#   an empty array means "skip", which would look like a pass. Exit 2 on a usage error.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
props="$root/Version.props"
index="https://api.nuget.org/v3-flatcontainer/modulith.backend.templates/index.json"

fail() {
  echo "resolve-compat-versions: $*" >&2
  exit 1
}

while (( $# > 0 )); do
  case "$1" in
    --props) (( $# >= 2 )) || { echo "resolve-compat-versions: --props needs a file" >&2; exit 2; }; props="$2"; shift 2 ;;
    --index) (( $# >= 2 )) || { echo "resolve-compat-versions: --index needs a file or URL" >&2; exit 2; }; index="$2"; shift 2 ;;
    *) echo "resolve-compat-versions: unknown argument '$1'. Usage: resolve-compat-versions.sh [--props FILE] [--index FILE_OR_URL]" >&2; exit 2 ;;
  esac
done

[[ -f "$props" ]] || fail "Version.props '$props' not found."
major="$(sed -n 's:.*<Version>\([0-9][0-9]*\)\.[0-9][0-9]*\.[0-9][0-9]*[^<]*</Version>.*:\1:p' "$props" | head -n 1)"
[[ -n "$major" ]] || fail "no <Version> of the form x.y.z in Version.props '$props'."

if [[ "$index" =~ ^https?:// ]]; then
  text="$(curl --fail --silent --show-error --location --retry 5 --retry-all-errors "$index")" \
    || fail "the version index could not be fetched from $index."
else
  [[ -f "$index" ]] || fail "the version index file '$index' does not exist."
  text="$(cat "$index")"
fi
# The flat container's list is {"versions":["1.0.0",...]}: require the member and its array, not just the word, so a page that merely
# mentions "versions" cannot read as "no release" ([], which means skip).
versions_member='"versions"[[:space:]]*:[[:space:]]*\['
[[ "$text" =~ $versions_member ]] || fail "the index is not a version list (no \"versions\" array); an error page or an empty body?"

# Stable versions of this major, oldest first, each once.
versions="$(printf '%s\n' "$text" | grep -oE "\"$major\.[0-9]+\.[0-9]+\"" | tr -d '"' | sort -t. -k1,1n -k2,2n -k3,3n -u || true)"
if [[ -z "$versions" ]]; then
  echo "[]"
  exit 0
fi

oldest="$(head -n 1 <<< "$versions")"
newest="$(tail -n 1 <<< "$versions")"
if [[ "$oldest" == "$newest" ]]; then
  printf '["%s"]\n' "$oldest"
else
  printf '["%s","%s"]\n' "$oldest" "$newest"
fi
