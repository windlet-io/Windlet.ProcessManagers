# The local gate (Windlet.Api/SDLC.md section 4): build and test the solution in Release. Ends in GATE GREEN or stops at the first red
# step with a non-zero exit code. Run from anywhere: `pwsh scripts/gate.ps1`. A component has no manifest, so there is no
# best-validate here: that is the API's gate.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'src' 'Windlet.ProcessManagers.slnx'

function Step($name, [scriptblock]$run) {
    Write-Host "== $name" -ForegroundColor Cyan
    & $run
    if ($LASTEXITCODE -ne 0) { Write-Host "GATE RED: $name failed" -ForegroundColor Red; exit 1 }
}

Step 'build' { dotnet build $solution --configuration Release --nologo -v q }
Step 'test' { dotnet test $solution --configuration Release --no-build --nologo -v q --logger 'console;verbosity=minimal' }

Write-Host 'GATE GREEN' -ForegroundColor Green
exit 0
