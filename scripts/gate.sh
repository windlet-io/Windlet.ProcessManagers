#!/usr/bin/env bash
# The local gate (Windlet.Api/SDLC.md section 4), the shape CI runs: build and test the solution in Release. Ends in GATE GREEN or stops
# at the first red step with a non-zero exit code. A component has no manifest, so there is no best-validate here.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
solution="$root/src/Windlet.ProcessManagers.slnx"

red() { echo "GATE RED: $1"; exit 1; }

echo "== build"
dotnet build "$solution" --configuration Release --nologo -v q || red "build failed"
echo "== test"
dotnet test "$solution" --configuration Release --no-build --nologo -v q --logger "console;verbosity=minimal" || red "tests failed"

echo "GATE GREEN"
