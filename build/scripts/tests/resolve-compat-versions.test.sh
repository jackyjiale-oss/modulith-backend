#!/usr/bin/env bash
# Tests for resolve-compat-versions.sh (cross-version module check design, section 4.3).
# Each case writes a Version.props and an index file in the flat container's own layout, runs the script with --props and --index
# pointing at them and compares stdout and the exit status. No network is needed.
#
# Usage: bash build/scripts/tests/resolve-compat-versions.test.sh
set -euo pipefail

scripts_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
resolve="$scripts_dir/resolve-compat-versions.sh"

failures=0
tmp_root="$(mktemp -d)"
trap 'rm -rf "$tmp_root"' EXIT

write_props() {
  printf '<Project>\n  <PropertyGroup>\n    <Version>%s</Version>\n  </PropertyGroup>\n</Project>\n' "$1" > "$tmp_root/Version.props"
}

# write_index "v1 v2 ...": the flat container's index.json layout, one quoted version per line.
write_index() {
  local out="$tmp_root/index.json" v first=1
  printf '{\n  "versions": [\n' > "$out"
  for v in $1; do
    if (( first )); then first=0; else printf ',\n' >> "$out"; fi
    printf '    "%s"' "$v" >> "$out"
  done
  printf '\n  ]\n}\n' >> "$out"
}

# run_script ARGS...: sets $actual_out, $actual_err and $actual_status.
run_script() {
  actual_status=0
  actual_out="$(bash "$resolve" "$@" 2> "$tmp_root/stderr")" || actual_status=$?
  actual_err="$(cat "$tmp_root/stderr")"
}

# case_expect NAME PROPS_VERSION INDEX_VERSIONS EXPECTED_STDOUT EXPECTED_STATUS
case_expect() {
  local name="$1" props="$2" versions="$3" expected="$4" status="$5"
  write_props "$props"
  write_index "$versions"
  run_script --props "$tmp_root/Version.props" --index "$tmp_root/index.json"
  if [[ "$actual_out" != "$expected" || "$actual_status" != "$status" ]]; then
    echo "FAIL: $name: expected '$expected' (exit $status), got '$actual_out' (exit $actual_status): $actual_err" >&2
    failures=$((failures + 1))
  fi
}

# fail_expect NAME EXPECTED_WORD ARGS...: exit 1, nothing on stdout, stderr names the word.
fail_expect() {
  local name="$1" word="$2"
  shift 2
  run_script "$@"
  if [[ "$actual_status" != "1" || -n "$actual_out" || "$actual_err" != *"resolve-compat-versions:"*"$word"* ]]; then
    echo "FAIL: $name: expected exit 1, empty stdout and stderr naming '$word', got exit $actual_status, stdout '$actual_out', stderr '$actual_err'" >&2
    failures=$((failures + 1))
  fi
}

case_expect "release candidates are left out" 1.0.0 "1.0.0-rc.1 1.0.0-rc.11 1.0.0" '["1.0.0"]' 0
case_expect "another major is left out (1)" 1.0.0 "1.0.0 2.0.0" '["1.0.0"]' 0
case_expect "another major is left out (2)" 2.0.0 "1.0.0 2.0.0" '["2.0.0"]' 0
case_expect "numeric order" 1.0.0 "1.9.0 1.10.0 1.2.0" '["1.2.0","1.10.0"]' 0
case_expect "oldest and newest" 1.0.0 "1.0.0 1.0.1 1.1.0" '["1.0.0","1.1.0"]' 0
case_expect "one version" 1.0.0 "1.0.0" '["1.0.0"]' 0
case_expect "no release of this major" 2.0.0 "1.0.0 1.1.0" '[]' 0
case_expect "a major with only pre-releases" 2.0.0 "1.0.0 2.0.0-rc.1" '[]' 0
case_expect "a pre-release checkout version still has its major" 1.1.0-rc.2 "1.0.0" '["1.0.0"]' 0

# The failures: each must be loud, never an empty array.
write_index "1.0.0"
printf '<Project />\n' > "$tmp_root/no-version.props"
fail_expect "Version.props without a <Version>" "Version.props" --props "$tmp_root/no-version.props" --index "$tmp_root/index.json"

write_props 1.0.0
printf '<html><body>502 Bad Gateway</body></html>\n' > "$tmp_root/html.json"
fail_expect "an index that is an HTML page" "versions" --props "$tmp_root/Version.props" --index "$tmp_root/html.json"

: > "$tmp_root/empty.json"
fail_expect "an empty index file" "versions" --props "$tmp_root/Version.props" --index "$tmp_root/empty.json"

fail_expect "an index file that does not exist" "index" --props "$tmp_root/Version.props" --index "$tmp_root/missing.json"

# The index must hold a "versions" array, not merely the word: a page that mentions it would otherwise read as "no release" ([]),
# which means skip and looks like a pass.
printf '<html><body>The "versions" service is down for maintenance.</body></html>\n' > "$tmp_root/mentions.json"
fail_expect "an HTML page that mentions \"versions\"" "versions" --props "$tmp_root/Version.props" --index "$tmp_root/mentions.json"

printf '{"versions": "1.0.0"}\n' > "$tmp_root/not-array.json"
fail_expect "a versions member that is not an array" "versions" --props "$tmp_root/Version.props" --index "$tmp_root/not-array.json"

# Controls that must keep working: the flat container's real, minified shape, and an empty array (a major with no release: skip).
printf '{"versions":["1.0.0-rc.1","1.0.0","1.1.0"]}' > "$tmp_root/minified.json"
run_script --props "$tmp_root/Version.props" --index "$tmp_root/minified.json"
if [[ "$actual_out" != '["1.0.0","1.1.0"]' || "$actual_status" != "0" ]]; then
  echo "FAIL: the minified index: expected [\"1.0.0\",\"1.1.0\"] (exit 0), got '$actual_out' (exit $actual_status): $actual_err" >&2
  failures=$((failures + 1))
fi

printf '{"versions":[]}' > "$tmp_root/empty-array.json"
run_script --props "$tmp_root/Version.props" --index "$tmp_root/empty-array.json"
if [[ "$actual_out" != '[]' || "$actual_status" != "0" ]]; then
  echo "FAIL: an empty versions array: expected [] (exit 0), got '$actual_out' (exit $actual_status): $actual_err" >&2
  failures=$((failures + 1))
fi

# Usage: an unknown argument exits 2.
run_script --bogus
if [[ "$actual_status" != "2" ]]; then
  echo "FAIL: an unknown argument must exit 2, got $actual_status" >&2
  failures=$((failures + 1))
fi

if (( failures > 0 )); then
  echo "resolve-compat-versions tests: $failures failure(s)" >&2
  exit 1
fi
echo "resolve-compat-versions tests passed"
