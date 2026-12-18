#!/usr/bin/env bash
# Local fast feedback only. This mirrors the windows-fast job in verify.yml:
# pure jieqi rules, state and view-model tests that need no display, model file
# or engine.
#
# Everything else (sessions, capture, headless UI, OCR/ONNX) runs in GitHub
# Actions. Do not grow this list with slow or UI-bound classes: the point is a
# signal in well under two minutes so a change can be sanity-checked without a
# full build.
set -euo pipefail

if [[ $# -ne 0 ]]; then
  echo 'Usage: bash scripts/test-fast.sh' >&2
  exit 2
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

classes=(
  JieqiGameTests
  JieqiSideToMoveTests
  JieqiCaptureReconciliationTests
  JieqiTakeoverViewModelTests
  JieqiRecognitionMappingTests
  JieqiBoardTrackerTests
  JieqiInputPlumbingTests
  JieqiHistoryStoreTests
  JieqiSampleStoreTests
  JieqiFrameStabilityTests
  JieqiDiagnosticsTests
  PositionEditorStateTests
  AppDataMigrationTests
)

filter="$(printf 'FullyQualifiedName~%s|' "${classes[@]}")"
filter="${filter%|}"

echo "Fast group: ${#classes[@]} classes (jieqi rules, state, view models)"
dotnet test PaddiChess.Tests/PaddiChess.Tests.csproj \
  --filter "$filter" \
  --logger 'console;verbosity=minimal' \
  "$@"
