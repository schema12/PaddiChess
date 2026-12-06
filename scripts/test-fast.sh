#!/usr/bin/env bash
# Local fast feedback only. This mirrors the windows-fast job in verify.yml:
# pure rules, state and view-model tests that need no display, model file,
# native rule binary or engine.
#
# Everything else (sessions, capture, headless UI, OCR/ONNX, native components,
# the complete ordinary-chess regression) runs in GitHub Actions. Do not grow
# this list with slow or UI-bound classes: the point is a signal in well under
# two minutes so a change can be sanity-checked without a full build.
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
  XiangqiTests
  BoardVocabularyTests
  PositionEditorStateTests
  PositionSetupOrientationTests
  CustomSetupOrientationTests
  PieceLetteringTests
  GameRecordInsightTests
  GameRecordValidationTests
  OpeningBookFormatTests
  OpeningBookTests
  PreferencesResilienceTests
  AppDataMigrationTests
  SessionArchitectureTests
  ExternalTurnInferenceTests
  ExternalCaptureGeometryTests
  ExternalClickSequenceTests
  ExternalObservationReaderTests
  ControllerRepetitionClientTests
  ExternalInputVerificationTests
  ExternalGameCompletionTests
  ExternalMissedMoveTests
  ExternalHistoryStoreTests
  ExternalBoardTests
  AnimatedMoveConfirmationTests
  TrackerLatencyTests
)

filter="$(printf 'FullyQualifiedName~%s|' "${classes[@]}")"
filter="${filter%|}"

echo "Fast group: ${#classes[@]} classes (rules, state, view models)"
dotnet test PaddiChess.Tests/PaddiChess.Tests.csproj \
  --filter "$filter" \
  --logger 'console;verbosity=minimal' \
  "$@"
