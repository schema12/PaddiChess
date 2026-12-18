#!/usr/bin/env bash
# Full local/CI gate. Native-input opt-in only targets test-owned windows.
# Does not start a real game or package releases; native macOS builds are ad-hoc signed.
set -euo pipefail

if [[ $# -ne 0 ]]; then
  echo 'Usage: bash scripts/verify.sh (always runs the complete test project)' >&2
  exit 2
fi
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
for tool in dotnet python3 clang++; do
  command -v "$tool" >/dev/null || { echo "Missing required tool: $tool" >&2; exit 1; }
done
case "$(uname -s):$(uname -m)" in
  Darwin:arm64|Darwin:x86_64)
    command -v xcrun >/dev/null || { echo 'Xcode Command Line Tools are required.' >&2; exit 1; }
    ;;
  Linux:x86_64)
    ;;
  *)
    echo 'This verification entry point supports macOS arm64/x64 and Linux x64.' >&2
    exit 1
    ;;
esac

python3 - <<'PY'
from pathlib import Path
import hashlib

assets = {
    'PaddiChess/Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx': 1024 * 1024,
    'AB-JChess.20261127/abjchess-windows-x86-64.exe': 1024 * 1024,
    'AB-JChess.20261127/abjchess-20261127.nnue': 1024 * 1024,
    'PaddiChess.Tests/Fixtures/jieqi-ttxq-01.png': 1024,
    'PaddiChess.Tests/Fixtures/pawn-rook-correction.png': 1024,
}
missing = [str(path) for name, minimum in assets.items()
           if not (path := Path(name)).is_file() or path.stat().st_size < minimum]
if missing:
    raise SystemExit('Missing/truncated resources (including possible Git LFS pointers):\n  ' +
                     '\n  '.join(missing) +
                     '\nRestore the matching release assets before verification; no tests have run.')
model = Path('PaddiChess/Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx')
if hashlib.sha256(model.read_bytes()).hexdigest() != '5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5':
    raise SystemExit('OCR model checksum differs from Assets/Ocr/SOURCE.md; review the model before verification.')
engine = Path('AB-JChess.20261127/abjchess-windows-x86-64.exe')
if hashlib.sha256(engine.read_bytes()).hexdigest() != 'bd89336a25c51b79fff7cdbfe82f8026526a6e22df2e5867ca1f322e6760e0da':
    raise SystemExit('AB-JChess engine checksum differs from Packaging/runtime-assets.json.')
PY
python3 scripts/verify-dependency-inventory.py

run_id="$(date -u +%Y%m%dT%H%M%SZ)-$$"
results="$repo_root/artifacts/verification/$run_id"
mkdir -p "$results"
dotnet --info > "$results/dotnet-info.txt"
printf 'Verification evidence: %s\n' "$results"
dotnet restore PaddiChess.slnx --locked-mode 2>&1 | tee "$results/restore.log"
dotnet build PaddiChess.slnx --configuration Release --no-restore -warnaserror 2>&1 | tee "$results/build.log"
dotnet test PaddiChess.Tests/PaddiChess.Tests.csproj --configuration Release --no-build --no-restore \
  --logger 'trx;LogFileName=verification.trx' --results-directory "$results" 2>&1 | tee "$results/test.log"
printf 'Verification completed. Review platform-specific skips in %s/verification.trx\n' "$results"
