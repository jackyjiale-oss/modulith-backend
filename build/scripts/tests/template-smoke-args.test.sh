#!/usr/bin/env bash
# Tests for template-smoke.sh's argument checks, above all those of --from-release (cross-version module check design, section 4.2).
# Every case passes arguments the script must refuse. The refusal comes before anything is downloaded, generated or installed, so no
# network, no dotnet and no Docker are needed and a case takes well under a second. The script must exit 2 with a message that starts
# with `template-smoke:` and names the problem.
#
# Not covered here: a run that passes the checks (it downloads a package from nuget.org); the module-compat job covers that.
#
# Usage: bash build/scripts/tests/template-smoke-args.test.sh
set -euo pipefail

scripts_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
smoke="$scripts_dir/template-smoke.sh"

failures=0
tmp_root="$(mktemp -d)"
trap 'rm -rf "$tmp_root"' EXIT

# If a check ever stops refusing, the script would go on to download a package and build a project. Stub programs first on the PATH
# turn that into an immediate failure (exit 99) instead of a long, networked run: no case below may reach curl or dotnet.
mkdir "$tmp_root/bin"
for stub in curl dotnet; do
  printf '#!/bin/sh\necho "template-smoke-args test: the script got past its argument checks and ran %s" >&2\nexit 99\n' "$stub" > "$tmp_root/bin/$stub"
  chmod +x "$tmp_root/bin/$stub"
done

# refuse NAME WORD ARGS...: the script must exit 2 and its stderr must start with `template-smoke:` and contain WORD.
refuse() {
  local name="$1" word="$2" status=0 err
  shift 2
  PATH="$tmp_root/bin:$PATH" bash "$smoke" "$@" > /dev/null 2> "$tmp_root/stderr" || status=$?
  err="$(cat "$tmp_root/stderr")"
  if [[ "$status" != "2" || "$err" != "template-smoke:"*"$word"* ]]; then
    echo "FAIL: $name: expected exit 2 and 'template-smoke: ...$word...', got exit $status and: $err" >&2
    failures=$((failures + 1))
  fi
}

# A control: the helper itself sees an argument check that existed before --from-release.
refuse "unknown argument" "unknown argument" --bogus

refuse "--from-release without a value" "needs a value" --from-release
refuse "version without a patch number" "x.y.z" --from-release 1.0 --add-module Billing
refuse "pre-release version" "x.y.z" --from-release 1.0.0-rc.1 --add-module Billing
refuse "version with a v prefix" "x.y.z" --from-release v1.0.0 --add-module Billing
refuse "version with a fourth part" "x.y.z" --from-release 1.0.0.1 --add-module Billing
refuse "no module to add" "--add-module" --from-release 1.0.0
refuse "with --from-package" "cannot be combined" --from-release 1.0.0 --add-module Billing --from-package
refuse "with --generate-only" "cannot be combined" --from-release 1.0.0 --add-module Billing --generate-only
refuse "with --integration" "cannot be combined" --from-release 1.0.0 --add-module Billing --integration
refuse "with --gates" "cannot be combined" --from-release 1.0.0 --add-module Billing --gates

# --files (ADR 0044): a value is required and only true or false is accepted. "Accepts" is shown by a command line that passes
# --files false and is then refused for another reason (the version): had --files been unknown, the message would say so instead.
refuse "--files without a value" "needs a value" --files
refuse "--files maybe" "--files must be" --files maybe
refuse "--files False" "--files must be" --files False
refuse "--files false is a known option" "x.y.z" --files false --from-release 1.0 --add-module Billing
refuse "--files true is a known option" "x.y.z" --files true --from-release 1.0 --add-module Billing
refuse "--files false with --from-release" "--files" --files false --from-release 1.0.0 --add-module Billing

if (( failures > 0 )); then
  echo "template-smoke-args tests: $failures failure(s)" >&2
  exit 1
fi
echo "template-smoke-args tests passed"
