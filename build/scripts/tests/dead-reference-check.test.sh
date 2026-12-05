#!/usr/bin/env bash
# Tests for dead-reference-check.sh (template switches design): a generated tree must not name a part that a switch removed.
# Each case builds its own throwaway tree, runs the script on it and checks stdout and the exit code.
#
# The cases are independent, so they run side by side: up to DEAD_REFERENCE_TEST_JOBS at a time (default 8; 1 runs them one after
# another). Each check run starts a few greps, which costs milliseconds on Linux but a few seconds under Git Bash on Windows, where
# one case after another takes about four minutes. Each case's output is printed whole, in the order of the list below.
#
# Usage: bash build/scripts/tests/dead-reference-check.test.sh
set -euo pipefail

scripts_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
check="$scripts_dir/dead-reference-check.sh"

failures=0
# Every case tree lives under one root, created here so that the trap (which subshells do not inherit) removes it.
tmp_root="$(mktemp -d)"
trap 'rm -rf "$tmp_root"' EXIT

# must <command...>: runs a setup command and ends the case (it runs in a subshell) when the command fails. A case runs on the
# left of ||, where bash ignores set -e, so a broken setup would otherwise carry on and let the negative cases pass vacuously.
must() {
  "$@" || { echo "FAIL: setup command failed: $*" >&2; exit 1; }
}

# make_tree: creates an empty generated tree and sets tree to its path.
make_tree() {
  tree="$(mktemp -d "$tmp_root/tree.XXXXXX")" || exit 1
}

# put <relative path> <content>: writes a file into the current tree.
put() {
  must mkdir -p "$tree/$(dirname "$1")"
  printf '%s\n' "$2" > "$tree/$1" || exit 1
}

assert_eq() {
  local expected="$1" actual="$2" name="$3"
  if [[ "$expected" == "$actual" ]]; then
    echo "ok: $name"
  else
    echo "FAIL: $name: expected '$expected', got '$actual'" >&2
    failures=$((failures + 1))
  fi
}

assert_contains() {
  local needle="$1" haystack="$2" name="$3"
  if [[ "$haystack" == *"$needle"* ]]; then
    echo "ok: $name"
  else
    echo "FAIL: $name: expected to contain '$needle', got '$haystack'" >&2
    failures=$((failures + 1))
  fi
}

# run_check <notifications> <includeSample> <caching> [files, default true]: runs the script on the current tree; sets out, err and status.
run_check() {
  local errfile
  errfile="$(mktemp)"
  status=0
  out="$(bash "$check" "$tree" "$1" "$2" "$3" "${4:-true}" 2> "$errfile")" || status=$?
  err="$(cat "$errfile")"
  rm -f "$errfile"
}

# Every pattern of every part, one per line.
everything() {
  printf '%s\n' 'Modules.Notifications' 'Mailpit' 'mailpit' 'notify the user' 'notifications.delivery.view' '/api/v1/notifications' \
    'notifications-hub-tickets' 'Factory.EmailSender' 'the delivery worker' \
    'Modules.Sample' 'SampleModule' 'SampleDbContext' 'SampleError' 'modules/sample' 'Sample module' 'LeaveRequest' 'leave request' \
    'Platform.Redis' 'PlatformRedis' 'platform-redis' 'StackExchange.Redis' 'Valkey' 'valkey' \
    'Modules.Files' 'FilesModule' 'FilesDbContext' 'FilesError' 'the Files module' 'docs/modules/files.md' '/api/v1/files' \
    'files.files.view' 'files.not_found' 'files.FileObjects'
}

case_all_switches_on() {
  make_tree
  put src/A.cs "$(everything)"
  put docs/x.md "$(everything)"
  run_check true true redis
  assert_eq "0" "$status" "all_switches_on: exit code"
  assert_eq "" "$out" "all_switches_on: stdout empty"
}

case_notifications_removed_hit() {
  make_tree
  put src/A.cs 'Modules.Notifications'
  run_check false true redis
  assert_eq "1" "$status" "notifications_removed_hit: exit code"
  assert_contains "src/A.cs:1" "$out" "notifications_removed_hit: names file and line"
}

case_notifications_other_patterns() {
  local p
  for p in 'Mailpit' 'mailpit' 'we notify the user'; do
    make_tree
    put src/A.cs "$p"
    run_check false true redis
    assert_eq "1" "$status" "notifications_other_patterns: '$p'"
  done
  # notify is matched as a word only.
  make_tree
  put src/A.cs 'the notifyAll helper'
  run_check false true redis
  assert_eq "0" "$status" "notifications_other_patterns: notifyAll is not the word"
}

case_hit_line_number() {
  make_tree
  put src/A.cs "$(printf 'one\ntwo\nMailpit here')"
  run_check false true redis
  assert_eq "1" "$status" "hit_line_number: exit code"
  assert_contains "src/A.cs:3:" "$out" "hit_line_number: names line 3"
  assert_contains "Mailpit here" "$out" "hit_line_number: shows the text"
}

case_ignored_paths() {
  local p
  for p in docs/adr/0020-x.md obj/x.cs bin/x.dll.txt src/packages.lock.json src/Deep/obj/y.cs src/Deep/bin/y.txt; do
    make_tree
    put "$p" 'Modules.Notifications'
    run_check false true redis
    assert_eq "0" "$status" "ignored_paths: $p"
  done
}

case_flag_text_line_allowed() {
  make_tree
  put README.md 'Notifications was left out: --notifications false'
  run_check false true redis
  assert_eq "0" "$status" "flag_text_line_allowed: with the flag text"
  make_tree
  put README.md 'Notifications was left out'
  run_check false true redis
  assert_eq "1" "$status" "flag_text_line_allowed: without the flag text"
  assert_contains "README.md:1" "$out" "flag_text_line_allowed: names file and line"
}

case_redis_allowlist() {
  make_tree
  put src/BuildingBlocks/Acme.Infrastructure.Common/Caching/X.cs 'PlatformRedis'
  run_check true true memory
  assert_eq "0" "$status" "redis_allowlist: Caching folder"
  make_tree
  put src/BuildingBlocks/Acme.Web.Common/Security/X.cs 'StackExchange'
  run_check true true memory
  assert_eq "0" "$status" "redis_allowlist: Security folder"
  make_tree
  put src/Host/Acme.Api/Program.cs 'PlatformRedis'
  run_check true true memory
  assert_eq "1" "$status" "redis_allowlist: outside the allowlist"
  assert_contains "src/Host/Acme.Api/Program.cs:1" "$out" "redis_allowlist: names file and line"
  make_tree
  put tests/Acme.IntegrationTests/Caching/CachingProviderWithoutRedisTests.cs 'AddPlatformRedis'
  run_check true true memory
  assert_eq "0" "$status" "redis_allowlist: the test of a project without the Redis project"
  make_tree
  put tests/Acme.IntegrationTests/Caching/CachingProviderTests.cs 'AddPlatformRedis'
  run_check true true memory
  assert_eq "1" "$status" "redis_allowlist: another test in the Caching folder"
}

case_redis_other_patterns() {
  local p
  for p in 'Platform.Redis' 'platform-redis' 'StackExchange.Redis' 'Valkey' 'valkey'; do
    make_tree
    put src/Host/Acme.Api/Program.cs "$p"
    run_check true true memory
    assert_eq "1" "$status" "redis_other_patterns: '$p'"
  done
}

case_notifications_allowlist() {
  make_tree
  put src/BuildingBlocks/Acme.Infrastructure.Common/Jobs/BatchedCleanupJob.cs 'Notifications'
  run_check false true redis
  assert_eq "0" "$status" "notifications_allowlist: BatchedCleanupJob"
  make_tree
  put src/BuildingBlocks/Acme.Infrastructure.Common/Jobs/OtherJob.cs 'Notifications'
  run_check false true redis
  assert_eq "1" "$status" "notifications_allowlist: another job"
  make_tree
  put tests/Acme.UnitTests/Infrastructure/OutboxAbandonedGaugeTests.cs '_sut.Set("Notifications", 2, job);'
  put tests/Acme.UnitTests/Web/AccessTokenRedactionTests.cs '[InlineData("/hubs/notifications")]'
  run_check false true redis
  assert_eq "0" "$status" "notifications_allowlist: building-block tests with the module as test data"
  make_tree
  put tests/Acme.UnitTests/Web/OtherTests.cs '[InlineData("/hubs/notifications")]'
  run_check false true redis
  assert_eq "1" "$status" "notifications_allowlist: another web test"
}

case_notifications_kept_names() {
  local p
  for p in 'await DispatchNotificationsAsync();' 'protected Task DispatchNotificationsAsync() => DispatchNotificationsAsync(Factory.Services);' \
    'throw new InvalidOperationException($"Notifications were still being dispatched after {MaxRounds} rounds.");'; do
    make_tree
    put tests/Acme.IntegrationTests/Auth/X.cs "$p"
    run_check false true redis
    assert_eq "0" "$status" "notifications_kept_names: '$p'"
  done
  local q
  for q in 'await DispatchNotificationsAsync(); // then read the Notifications inbox' 'DispatchNotifications(); NotificationsDbContext' \
    'await DispatchNotificationsAsync(); Mailpit'; do
    make_tree
    put tests/Acme.IntegrationTests/Auth/X.cs "$q"
    run_check false true redis
    assert_eq "1" "$status" "notifications_kept_names: '$q' names the module too"
  done
}

case_notifications_schema() {
  local p
  for p in 'schemas.ShouldContain("notify");' '{ "notify.OutboxMessages", "ProcessedAt", true },' "WHERE TABLE_SCHEMA = 'notify'" \
    'await SignInAsync("notifications.delivery.view");' 'await client.GetAsync("/api/v1/notifications/inbox", Ct);' \
    '"notifications-hub-tickets"' 'see docs/modules/notifications.md'; do
    make_tree
    put tests/Acme.IntegrationTests/Host/X.cs "$p"
    run_check false true redis
    assert_eq "1" "$status" "notifications_schema: '$p'"
  done
  local q
  for q in 'the notifications scope of a commit' 'send notifications to users' 'docs/modules/auth.md'; do
    make_tree
    put tests/Acme.IntegrationTests/Host/X.cs "$q"
    run_check false true redis
    assert_eq "0" "$status" "notifications_schema: '$q' is not the module"
  done
}

case_notifications_email_transport_and_worker() {
  local p
  for p in 'Factory.EmailSender.Sent.ShouldBeEmpty();' '`RecordingEmailSender` keeps the messages' 'the delivery worker sends the emails'; do
    make_tree
    put docs/x.md "$p"
    run_check false true redis
    assert_eq "1" "$status" "notifications_email_transport_and_worker: '$p'"
  done
  local q
  for q in 'a delivery of the same event' 'the sender of an email' 'a background worker'; do
    make_tree
    put docs/x.md "$q"
    run_check false true redis
    assert_eq "0" "$status" "notifications_email_transport_and_worker: '$q' is not the module"
  done
}

case_sample_removed() {
  make_tree
  put tests/T.cs 'LeaveRequest'
  run_check true false redis
  assert_eq "1" "$status" "sample_removed: LeaveRequest"
  assert_contains "tests/T.cs:1" "$out" "sample_removed: names file and line"
  make_tree
  put src/Tracing.cs 'Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>'
  run_check true false redis
  assert_eq "0" "$status" "sample_removed: the tracing sampler is not the module"
}

case_sample_other_patterns() {
  local p
  for p in 'Modules.Sample' 'SampleModule' 'SampleDbContext' 'SampleError' 'modules/sample' 'Sample module' 'leave request'; do
    make_tree
    put src/A.cs "$p"
    run_check true false redis
    assert_eq "1" "$status" "sample_other_patterns: '$p'"
  done
}

case_sample_allowlist() {
  make_tree
  put docs/coding-conventions.md "$(printf 'SampleDbContext\nLeaveRequest')"
  run_check true false redis
  assert_eq "0" "$status" "sample_allowlist: the naming conventions"
  make_tree
  put docs/building-blocks/shared-kernel.md 'LeaveRequest'
  run_check true false redis
  assert_eq "0" "$status" "sample_allowlist: an example aggregate"
  make_tree
  put docs/building-blocks/shared-kernel.md 'SampleModule'
  run_check true false redis
  assert_eq "1" "$status" "sample_allowlist: the module's name on a page that only borrows its aggregate"
  make_tree
  put tests/Acme.IntegrationTests/Audit/AuditTrailEndpointTests.cs 'LeaveRequest'
  run_check true false redis
  assert_eq "0" "$status" "sample_allowlist: test data of the audit trail"
  make_tree
  put tests/Acme.IntegrationTests/Audit/AuditTrailEndpointTests.cs 'using Acme.Modules.Sample.Domain;'
  run_check true false redis
  assert_eq "1" "$status" "sample_allowlist: the module's namespace in a test of the audit trail"
  make_tree
  put tests/Acme.IntegrationTests/Audit/AuditTrailEndToEndTests.cs 'LeaveRequest'
  run_check true false redis
  assert_eq "1" "$status" "sample_allowlist: another audit test"
  make_tree
  put docs/building-blocks/application-common.md "$(printf 'services.AddApplicationHandlers(typeof(SampleModule).Assembly);\n// schema "sample"')"
  run_check true false redis
  assert_eq "0" "$status" "sample_allowlist: a building-block code example"
  make_tree
  put docs/building-blocks/application-common.md 'the Sample module is the worked example'
  run_check true false redis
  assert_eq "1" "$status" "sample_allowlist: a building-block page saying the module exists"
  make_tree
  put tests/Acme.IntegrationTests/Audit/AuditTrailEndpointTests.cs "$(printf 'string module = "sample",\nVALUES (NEWID(), '"'sample'"')')"
  run_check true false redis
  assert_eq "0" "$status" "sample_allowlist: the schema as test data of the audit trail"
  # The Conventional Commit examples are written for a module every project has, so the contributing guide is not allowed.
  make_tree
  put CONTRIBUTING.md 'feat: add leave request cancellation'
  run_check true false redis
  assert_eq "1" "$status" "sample_allowlist: the contributing guide is not an exception"
}

case_sample_schema() {
  local p
  for p in 'schemas.ShouldContain("sample");' '{ "sample.OutboxMessages", "ProcessedAt", true },' "WHERE TABLE_SCHEMA = 'sample'" \
    'await SignInAsync("sample.leave_request.create");'; do
    make_tree
    put tests/Acme.IntegrationTests/Host/X.cs "$p"
    run_check true false redis
    assert_eq "1" "$status" "sample_schema: '$p'"
  done
  local q
  for q in 'a sample of the rows' 'Sample.verified.json' 'the sampler'; do
    make_tree
    put tests/Acme.IntegrationTests/Host/X.cs "$q"
    run_check true false redis
    assert_eq "0" "$status" "sample_schema: '$q' is not the schema"
  done
}

# The commit scope of a removed module must be gone from the list of the commit-message check (a|sample|b), from the scopes table
# of CONTRIBUTING.md (`sample`) and from its example headers (feat(sample): ...).
case_commit_scopes() {
  local p q bt='`'
  for p in 'ALLOWED_SCOPES="web|sample|auth"' 'OPTIONAL_SCOPES="$OPTIONAL_SCOPES|sample"' "| Modules | ${bt}sample${bt}, ${bt}auth${bt} |" \
    "| ${bt}feat(sample): add a thing${bt} | x |" 'revert: fix(sample)!: undo a thing'; do
    make_tree
    put CONTRIBUTING.md "$p"
    run_check true false redis
    assert_eq "1" "$status" "commit_scopes: sample: '$p'"
    assert_contains "CONTRIBUTING.md:1" "$out" "commit_scopes: sample: '$p' names file and line"
    run_check true true redis
    assert_eq "0" "$status" "commit_scopes: sample kept: '$p'"
  done
  for p in 'ALLOWED_SCOPES="web|notifications|auth"' 'OPTIONAL_SCOPES="$OPTIONAL_SCOPES|notifications"' \
    "| Modules | ${bt}auth${bt}, ${bt}notifications${bt} |" "| ${bt}fix(notifications): retry a delivery${bt} | x |"; do
    make_tree
    put build/scripts/check-commit-msg.sh "$p"
    run_check false true redis
    assert_eq "1" "$status" "commit_scopes: notifications: '$p'"
    run_check true true redis
    assert_eq "0" "$status" "commit_scopes: notifications kept: '$p'"
  done
  # Not a scope: the word in prose, a longer name, a table cell with spaces; the naming conventions give `sample` as a schema name,
  # and the ADR tables of the document index and the architecture overview name the switch `notifications`.
  for q in 'a|sampler|b' 'take a (sample of the) rows' '| sample | rows |' "${bt}sample-rate${bt}"; do
    make_tree
    put docs/x.md "$q"
    run_check true false redis
    assert_eq "0" "$status" "commit_scopes: '$q' is not the scope"
  done
  make_tree
  put docs/coding-conventions.md "| DB schema | lower-case module name | ${bt}sample${bt}, ${bt}auth${bt} |"
  run_check true false redis
  assert_eq "0" "$status" "commit_scopes: the naming conventions give sample as a schema name"
  make_tree
  put docs/README.md "| 0035 | three generation switches (${bt}notifications${bt}, ${bt}includeSample${bt}) |"
  put docs/architecture/overview.md "| 0035 | three generation switches (${bt}notifications${bt}, ${bt}includeSample${bt}) |"
  run_check false true redis
  assert_eq "0" "$status" "commit_scopes: the ADR tables name the switch"
  make_tree
  put docs/modules/auth.md "the ${bt}notifications${bt} scope"
  run_check false true redis
  assert_eq "1" "$status" "commit_scopes: the scope on any other page"
}

case_files_removed() {
  make_tree
  put docs/modules/auth.md 'See [Files](files.md) and docs/modules/files.md for uploads.'
  run_check true true redis false
  assert_eq "1" "$status" "files_removed: a docs page names the Files module without a marker"
  assert_contains "docs/modules/auth.md:1" "$out" "files_removed: names file and line"
  run_check true true redis true
  assert_eq "0" "$status" "files_removed: the same page is clean while Files is kept"
  make_tree
  put docs/modules/auth.md 'The Files module was left out: --files false'
  run_check true true redis false
  assert_eq "0" "$status" "files_removed: a line that quotes the switch is allowed"
  make_tree
  put docs/adr/0044-file-storage-module.md 'Modules.Files'
  run_check true true redis false
  assert_eq "0" "$status" "files_removed: a decision record keeps the history"
}

case_files_other_patterns() {
  local p
  for p in 'Modules.Files' 'FilesModule' 'FilesDbContext' 'FilesError' 'the Files module' 'modules/files' 'src/Modules/Files' '/api/v1/files' \
    'await SignInAsync("files.files.view");' '{ "files.FileObjects", "ProcessedAt", true },' "WHERE TABLE_SCHEMA = 'files'" 'schemas.ShouldContain("files");' \
    'Error.NotFound("files.not_found")' 'var key = "files.files.delete";'; do
    make_tree
    put src/A.cs "$p"
    run_check true true redis false
    assert_eq "1" "$status" "files_other_patterns: '$p'"
  done
  local q
  for q in 'var missing = files.Where(file => !File.Exists(file)).ToList();' 'the files of the project' 'copy the files.' 'the list of files in a folder' 'a profiles module' 'docs/modules/auth.md'; do
    make_tree
    put src/A.cs "$q"
    run_check true true redis false
    assert_eq "0" "$status" "files_other_patterns: '$q' is not the module"
  done
}

case_files_commit_scope() {
  local p q bt='`'
  for p in 'OPTIONAL_SCOPES="$OPTIONAL_SCOPES|files"' 'ALLOWED_SCOPES="web|files|auth"' "| Files module | ${bt}files${bt} |" \
    "| ${bt}feat(files): add a thing${bt} | x |"; do
    make_tree
    put CONTRIBUTING.md "$p"
    run_check true true redis false
    assert_eq "1" "$status" "files_commit_scope: '$p'"
    run_check true true redis true
    assert_eq "0" "$status" "files_commit_scope: files kept: '$p'"
  done
}

case_files_checked_independently() {
  make_tree
  put src/A.cs 'Modules.Files'
  run_check false false memory true
  assert_eq "0" "$status" "files_checked_independently: other switches off, Files kept"
  make_tree
  put src/A.cs 'Modules.Sample'
  run_check true true redis false
  assert_eq "0" "$status" "files_checked_independently: Files off does not check the Sample patterns"
}

case_each_part_checked_only_when_removed() {
  make_tree
  put src/A.cs "$(everything)"
  run_check true true redis
  assert_eq "0" "$status" "only_when_removed: nothing removed"
  run_check false true redis
  assert_eq "1" "$status" "only_when_removed: notifications removed"
  assert_contains "src/A.cs:2" "$out" "only_when_removed: notifications line (Mailpit)"
  run_check true false memory
  assert_eq "1" "$status" "only_when_removed: sample and redis removed"
}

case_caching_redis_never_checked() {
  make_tree
  put src/Host/Acme.Api/Program.cs 'Platform.Redis'
  run_check true true redis
  assert_eq "0" "$status" "caching_redis_never_checked: exit code"
}

case_usage_errors() {
  make_tree
  local rc=0
  bash "$check" > /dev/null 2>&1 || rc=$?
  assert_eq "2" "$rc" "usage_errors: no arguments"
  rc=0
  bash "$check" "$tree" true true > /dev/null 2>&1 || rc=$?
  assert_eq "2" "$rc" "usage_errors: three arguments"
  rc=0
  bash "$check" "$tree" true true redis > /dev/null 2>&1 || rc=$?
  assert_eq "2" "$rc" "usage_errors: four arguments (files is required)"
  rc=0
  bash "$check" "$tree" true true redis true extra > /dev/null 2>&1 || rc=$?
  assert_eq "2" "$rc" "usage_errors: six arguments"
  run_check maybe true redis
  assert_eq "2" "$status" "usage_errors: notifications=maybe"
  run_check true maybe redis
  assert_eq "2" "$status" "usage_errors: includeSample=maybe"
  run_check true true valkey
  assert_eq "2" "$status" "usage_errors: caching=valkey"
  run_check true true redis maybe
  assert_eq "2" "$status" "usage_errors: files=maybe"
  rc=0
  bash "$check" "$tree/missing" true true redis true > /dev/null 2>&1 || rc=$?
  assert_eq "2" "$rc" "usage_errors: directory missing"
}

# A grep that cannot read the tree exits 2; the check must stop with exit 2, not report the tree clean. A grep on PATH that always
# exits 2 stands in for an unreadable file, which file permissions cannot produce on every platform.
case_grep_error() {
  make_tree
  put src/A.cs 'Modules.Notifications'
  local fake_bin="$tmp_root/fake-grep"
  must mkdir -p "$fake_bin"
  printf '#!/usr/bin/env bash
echo "grep: simulated read error" >&2
exit 2
' > "$fake_bin/grep" || exit 1
  must chmod +x "$fake_bin/grep"
  PATH="$fake_bin:$PATH" run_check false true redis
  assert_eq "2" "$status" "grep_error: exit code"
  assert_eq "" "$out" "grep_error: stdout empty"
  assert_contains "grep failed (exit 2)" "$err" "grep_error: names the failure"
}

# Each case runs in a subshell so that its tree and variables do not leak into the next. The subshell reports its failures through
# its exit code, since variables do not cross the boundary, and runs on the left of || (where bash ignores set -e, as must expects).
# run_case <index> <name>: runs one case in the background; its stdout, stderr and exit code go to files named by the index.
case_dir="$tmp_root/cases"
mkdir -p "$case_dir"
run_case() {
  local index="$1" name="$2"
  {
    rc=0
    ( failures=0; "$name"; exit $(( failures > 0 ? 1 : 0 )) ) || rc=$?
    echo "$rc" > "$case_dir/$index.rc"
  } > "$case_dir/$index.out" 2> "$case_dir/$index.err" &
}

max_jobs="${DEAD_REFERENCE_TEST_JOBS:-8}"
[[ "$max_jobs" =~ ^[1-9][0-9]*$ ]] || { echo "DEAD_REFERENCE_TEST_JOBS must be a positive integer, got '$max_jobs'" >&2; exit 2; }
cases=(
  case_all_switches_on case_notifications_removed_hit case_notifications_other_patterns case_hit_line_number
  case_ignored_paths case_flag_text_line_allowed case_redis_allowlist case_redis_other_patterns
  case_notifications_allowlist case_notifications_kept_names case_notifications_schema case_notifications_email_transport_and_worker case_sample_removed case_sample_other_patterns case_sample_allowlist case_sample_schema case_commit_scopes
  case_files_removed case_files_other_patterns case_files_commit_scope case_files_checked_independently
  case_each_part_checked_only_when_removed case_caching_redis_never_checked case_usage_errors case_grep_error
)
for index in "${!cases[@]}"; do
  while (( $(jobs -rp | wc -l) >= max_jobs )); do wait -n || true; done
  run_case "$index" "${cases[$index]}"
done
wait || true

# A case whose exit code file is missing died before it could write it; that counts as a failure.
for index in "${!cases[@]}"; do
  cat "$case_dir/$index.out"
  cat "$case_dir/$index.err" >&2
  rc="$(cat "$case_dir/$index.rc" 2> /dev/null || echo missing)"
  if [[ "$rc" != 0 ]]; then
    failures=$((failures + 1))
    [[ "$rc" == missing ]] && echo "FAIL: ${cases[$index]} ended without an exit code" >&2
  fi
done

if (( failures > 0 )); then
  echo "dead-reference-check: $failures failure(s)" >&2
  exit 1
fi
echo "dead-reference-check: passed"
