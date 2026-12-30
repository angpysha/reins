#!/usr/bin/env bash
# The test suite in parts, one CI job per part, so that every job ends well within its time limit.
#
#   test-parts.sh matrix             the matrix of the CI test job, as JSON
#   test-parts.sh filter OS PART     the `dotnet test --filter` of one part
#   test-parts.sh check OS           fails unless the parts of OS together list every test exactly once
#
# A part but the last names its test classes (a name takes the class and the modules inside it). The last part takes
# everything not named here, so a new test class runs without a change to this file. Each part is a machine of its own.
# To balance the parts again, move names between them; `check` says whether the result is still whole.
set -euo pipefail

PROJECT=tests/Agentic.Tool.Tests/Agentic.Tool.Tests.fsproj
CONFIGURATION="${CONFIGURATION:-Release}"
ALL_OS="ubuntu-latest windows-latest macos-latest"

# Test classes that hold time limits stay together in the first part, away from the heaviest ones.
LIMITS="RepoChecksTests UsageTests WorktreeTests"

# sets NAMED: the parts that name their classes; one more part, the rest, follows them
named_parts() {
  case "$1" in
    ubuntu-latest)
      NAMED=(
        "$LIMITS"
        "PaceTests ReviewPushTests ReviewSinceTests AnswerRecordTests ReviewPartsTests WindowTests DiagramTests
         CopilotSessionsTests ReviewMarksTests ReviewGitTests SpecKitTasksTests KeysTests QueueTests SemanticTests
         CopilotHostTests ReposTests"
      ) ;;
    # fewer cores (macOS) and a slower process start (Windows): more parts
    windows-latest | macos-latest)
      NAMED=(
        "$LIMITS"
        "ReviewPushTests ReviewFixTests SignedAnswerTests WayBackTests ReviewGitTests RoutingTests ReviewStoreTests"
        "ChatOriginTests ReviewSinceTests WindowTests DiagramTests BrokenFilesTests ReviewGateTests CodePlacesTests
         ReviewPackageTests"
        "RepoReviewTests CommittedOtherwiseTests UnreadTests ReviewMarksTests KeysTests ReviewTriageTests SemanticTests
         ReposTests"
      )
      # a slow macOS machine takes twice the time, and parts ran into the limit: SignedAnswerTests and WayBackTests go to
      # the last part there, and two of its heaviest classes are a part of their own
      if [ "$1" = macos-latest ]; then
        NAMED[1]="ReviewPushTests ReviewFixTests ReviewGitTests RoutingTests ReviewStoreTests"
        NAMED+=("PaceTests ReviewPartsTests")
      fi ;;
    *)
      echo "test-parts: unknown OS '$1'" >&2
      exit 2 ;;
  esac
}

part_count() {
  named_parts "$1"
  echo $((${#NAMED[@]} + 1))
}

# `.Tests.X.` is the class X, `.Tests.X+` a module inside it
filter_of() {
  local os="$1" part="$2" count name out=""
  count="$(part_count "$os")"
  named_parts "$os"
  if ! [[ "$part" =~ ^[1-9][0-9]*$ ]] || ((part > count)); then
    echo "test-parts: $os has parts 1 to $count, not '$part'" >&2
    exit 2
  fi
  if ((part < count)); then
    for name in ${NAMED[part - 1]}; do
      out="$out${out:+|}FullyQualifiedName~.Tests.$name.|FullyQualifiedName~.Tests.$name+"
    done
  else
    for name in ${NAMED[*]}; do
      out="$out${out:+&}FullyQualifiedName!~.Tests.$name.&FullyQualifiedName!~.Tests.$name+"
    done
  fi
  printf '%s\n' "$out"
}

matrix() {
  local os count part out=""
  for os in $ALL_OS; do
    count="$(part_count "$os")"
    for ((part = 1; part <= count; part++)); do
      out="$out${out:+,}{\"os\":\"$os\",\"part\":$part,\"parts\":$count}"
    done
  done
  printf '{"include":[%s]}\n' "$out"
}

# the tests `dotnet test` lists, one a line; arguments go to it
listed() {
  dotnet test "$PROJECT" --configuration "$CONFIGURATION" --no-build --list-tests "$@" |
    tr -d '\r' | { grep '^    ' || true; }
}

check() {
  local os="$1" count part filter name bad=0
  count="$(part_count "$os")"
  named_parts "$os"
  # not local: the trap runs after the function has returned
  CHECK_DIR="$(mktemp -d)"
  trap 'rm -rf "$CHECK_DIR"' EXIT
  listed >"$CHECK_DIR/all"
  if ! [ -s "$CHECK_DIR/all" ]; then
    echo "test-parts: no test is listed" >&2
    exit 1
  fi
  # a name that matches nothing: a class was renamed or removed, and its part is lighter than it reads
  for name in ${NAMED[*]}; do
    if ! grep -qF -e ".Tests.$name." -e ".Tests.$name+" "$CHECK_DIR/all"; then
      echo "test-parts: no test of '$name'" >&2
      bad=1
    fi
  done
  : >"$CHECK_DIR/parts"
  for ((part = 1; part <= count; part++)); do
    filter="$(filter_of "$os" "$part")"
    listed --filter "$filter" >"$CHECK_DIR/part"
    echo "$os part $part of $count: $(wc -l <"$CHECK_DIR/part" | tr -d ' ') tests"
    if ! [ -s "$CHECK_DIR/part" ]; then
      echo "test-parts: part $part lists no test" >&2
      bad=1
    fi
    cat "$CHECK_DIR/part" >>"$CHECK_DIR/parts"
  done
  LC_ALL=C sort "$CHECK_DIR/all" >"$CHECK_DIR/all.sorted"
  LC_ALL=C sort "$CHECK_DIR/parts" >"$CHECK_DIR/parts.sorted"
  # not `uniq`: a test in two parts must show as a difference
  if ! diff "$CHECK_DIR/all.sorted" "$CHECK_DIR/parts.sorted"; then
    echo "test-parts: the parts are not the full list (< in no part, > in more than one)" >&2
    bad=1
  fi
  echo "$os: $(wc -l <"$CHECK_DIR/all" | tr -d ' ') tests in all"
  return "$bad"
}

case "${1:-}" in
  matrix) matrix ;;
  filter) filter_of "${2:?OS}" "${3:?PART}" ;;
  check) check "${2:?OS}" ;;
  *)
    echo "usage: test-parts.sh matrix | filter OS PART | check OS" >&2
    exit 2 ;;
esac
