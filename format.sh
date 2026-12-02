#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" >/dev/null 2>&1 && pwd -P)"
cd "$SCRIPT_DIR"

ROOT_SOLUTION="SharpSense.sln"
FIXTURE_DIR="tests/SharpSense.IntegrationTests/Assets/CommandPipelineFixture"
FIXTURE_SOLUTION="$FIXTURE_DIR/CommandPipelineFixture.sln"
SOLUTIONS=("$ROOT_SOLUTION" "$FIXTURE_SOLUTION")
STYLE_DIAGNOSTICS=(IDE0005 IDE0011 IDE0036 IDE0049 IDE0065 IDE0161 IDE2003)

show_help() {
  cat <<'HELP'
Usage: ./format.sh [--changed | --check]

  ./format.sh             Format all C# files in SharpSense.sln and CommandPipelineFixture.sln
  ./format.sh --changed   Format current Git changes (staged, unstaged and untracked C# files)
  ./format.sh --check     Verify Roslyn and JetBrains formatting produce no changes (CI/clean tree)

--changed formats whole files in the working tree without staging them, skips
deleted files, and does not select changes already committed.

--check requires no uncommitted C# changes in the working tree so it never
mixes formatter drift checks with local edits.

Runs dotnet format style plus JetBrains Reformat Code without compiling the
solutions. Generated files and EF migrations are excluded via .editorconfig.
Run from Bash on macOS/Linux or Git Bash on Windows.
HELP
}

format_jetbrains() {
  dotnet tool run jb -- cleanupcode "$@" \
    --profile="Built-in: Reformat Code" \
    --no-buildin-settings \
    --no-build \
    --no-updates
}

CHANGED=false
CHECK=false

while [[ $# -gt 0 ]]; do
  case "$1" in
    --changed)
      CHANGED=true
      shift
      ;;
    --check)
      CHECK=true
      shift
      ;;
    --help|-h)
      show_help
      exit 0
      ;;
    *)
      echo "Error: unknown option '$1'. See ./format.sh --help." >&2
      exit 1
      ;;
  esac
done

if [[ "$CHANGED" == true && "$CHECK" == true ]]; then
  echo "Error: --changed and --check cannot be combined." >&2
  exit 1
fi

if [[ "$CHECK" == true ]]; then
  git rev-parse --show-toplevel >/dev/null
  if ! git diff --quiet -- '*.cs' || ! git diff --cached --quiet -- '*.cs' ||
    [[ -n "$(git ls-files --others --exclude-standard -- '*.cs')" ]]; then
    echo "Error: --check requires a clean C# working tree. Commit, stash, or revert C# changes first." >&2
    exit 1
  fi

  echo "Restoring dotnet tools"
  dotnet tool restore

  for solution in "${SOLUTIONS[@]}"; do
    echo "Checking Roslyn formatting in solution: $solution"
    dotnet format "$solution" --severity warn --verify-no-changes

    echo "Checking JetBrains formatting in solution: $solution"
    format_jetbrains "$solution" "--include=**/*.cs"
  done

  if ! git diff --quiet -- '*.cs'; then
    echo "Error: JetBrains formatting drift detected in the following files:" >&2
    git diff --stat -- '*.cs' >&2
    echo "Run ./format.sh to apply formatting." >&2
    exit 1
  fi

  echo "Formatting check passed"
  exit 0
fi

FILES=()
if [[ "$CHANGED" == true ]]; then
  git rev-parse --show-toplevel >/dev/null
  if [[ -n "$(git ls-files --unmerged -- '*.cs')" ]]; then
    echo "Error: resolve C# merge conflicts before formatting." >&2
    exit 1
  fi

  while IFS= read -r -d '' file; do
    [[ -f "$file" ]] || continue
    # A file may be both staged and unstaged.
    for ((INDEX = 0; INDEX < ${#FILES[@]}; INDEX++)); do
      [[ "${FILES[INDEX]}" != "$file" ]] || continue 2
    done
    FILES+=("$file")
  done < <(
    git diff --name-only --diff-filter=ACMR -z -- '*.cs'
    git diff --cached --name-only --diff-filter=ACMR -z -- '*.cs'
    git ls-files --others --exclude-standard -z -- '*.cs'
  )

  if [[ ${#FILES[@]} -eq 0 ]]; then
    echo "No C# files to format in the selected scope."
    exit 0
  fi
fi

echo "Restoring dotnet tools"
dotnet tool restore

if [[ "$CHANGED" == true ]]; then
  ROOT_FILES=()
  FIXTURE_FILES=()

  for file in "${FILES[@]}"; do
    if [[ "$file" == "$FIXTURE_DIR/"* ]]; then
      FIXTURE_FILES+=("$file")
    else
      ROOT_FILES+=("$file")
    fi
  done

  if [[ ${#ROOT_FILES[@]} -gt 0 ]]; then
    echo "Formatting selected files in solution: $ROOT_SOLUTION"
    for ((OFFSET = 0; OFFSET < ${#ROOT_FILES[@]}; OFFSET += 50)); do
      dotnet format style "$ROOT_SOLUTION" --severity warn --diagnostics "${STYLE_DIAGNOSTICS[@]}" \
        --include "${ROOT_FILES[@]:OFFSET:50}"
    done
  fi

  if [[ ${#FIXTURE_FILES[@]} -gt 0 ]]; then
    echo "Formatting selected files in solution: $FIXTURE_SOLUTION"
    for ((OFFSET = 0; OFFSET < ${#FIXTURE_FILES[@]}; OFFSET += 50)); do
      dotnet format style "$FIXTURE_SOLUTION" --severity warn --diagnostics "${STYLE_DIAGNOSTICS[@]}" \
        --include "${FIXTURE_FILES[@]:OFFSET:50}"
    done
  fi

  echo "Formatting selected C# files with JetBrains"
  for ((OFFSET = 0; OFFSET < ${#FILES[@]}; OFFSET += 50)); do
    format_jetbrains "${FILES[@]:OFFSET:50}"
  done
else
  for solution in "${SOLUTIONS[@]}"; do
    echo "Formatting solution: $solution"
    dotnet format style "$solution" --severity warn --diagnostics "${STYLE_DIAGNOSTICS[@]}"
    format_jetbrains "$solution" "--include=**/*.cs"
  done
fi

echo "Formatting finished"
