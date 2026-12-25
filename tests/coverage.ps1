<#
.SYNOPSIS
  Per-project test coverage for the whole repository, each with its own report and gate.

.DESCRIPTION
  Runs (or reuses) each project's tests with coverage and enforces its threshold through
  tests/coverage.py. One report per project:

    agent    dotnet test agent/PhoneBox.Agent.Tests + tests/agent/coverage.runsettings
             -> coverage/agent/coverage.cobertura.xml           (Cobertura)
    android  ./gradlew :app:jacocoDebugUnitTestReport (android/)
             -> coverage/android/jacocoDebugUnitTestReport.xml  (JaCoCo)
    python   the Python scripts in tools/ under `coverage run`
             -> coverage/python/coverage.json                   (coverage json)
    ui       Playwright specs instrumented by tools/ui-tests/coverage.js
             -> coverage/ui/ui-coverage.json                    (V8, per line)

  The aggregate gate at the end fails when any project fails its threshold or could not be
  measured. Thresholds start where each project stands and move up as tests are added: a
  gate only ever goes up, so coverage cannot quietly drop.

  Not measured here, each for a stated reason: the Android instrumented tests and the
  Playwright suite in full need a device/emulator or a long browser run (the UI specs are
  instrumented, but the full 279-spec run is over the local resource budget); the Unix-only
  Python scripts (test-unix-*.py, test-linux-packages.py) run only on Linux/macOS.

.PARAMETER Project
  agent, android, python, ui (a prefix is enough: -Project ag), or all (the default).

.PARAMETER SkipTests
  Reuse the report already in coverage/<project>/ instead of running that project's tests.

.PARAMETER NoGate
  Write the reports without enforcing the thresholds (never in CI).

.EXAMPLE
  .\coverage.ps1 -Project agent
  .\coverage.ps1 -SkipTests
#>
param(
  [string]$Project = 'all',
  [switch]$SkipTests,
  [switch]$NoGate,
  [int]$AgentThreshold = 79,
  [int]$AndroidThreshold = 5,
  [int]$PythonThreshold = 84,
  [int]$UiThreshold = 80,
  # extra arguments for the UI run, e.g. -PlaywrightArgs panel.spec.js navigation.spec.js
  [string[]]$PlaywrightArgs = @()
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$out = Join-Path $root 'coverage'
$gate = Join-Path $PSScriptRoot 'coverage.py'
$results = [ordered]@{}

function Want([string]$name) {
  return $Project -eq 'all' -or $name.StartsWith($Project, [StringComparison]::OrdinalIgnoreCase)
}

function Gate([string]$name, [string]$kind, [string]$file, [int]$threshold) {
  if (-not (Test-Path $file)) { Write-Host "FAIL ${name}: no report at $file"; $script:results[$name] = 'FAIL (no report)'; return }
  if ($NoGate) {
    python $gate --kind $kind --file $file --threshold 0 --name $name | ForEach-Object { Write-Host $_ }
    $script:results[$name] = 'measured'
    return
  }
  python $gate --kind $kind --file $file --threshold $threshold --name $name | ForEach-Object { Write-Host $_ }
  $script:results[$name] = if ($LASTEXITCODE -eq 0) { 'PASS' } else { 'FAIL' }
}

# --- agent: the C# suite ---------------------------------------------------------------
if (Want 'agent') {
  $dir = Join-Path $out 'agent'
  $testsFailed = $false
  if (-not $SkipTests) {
    New-Item -ItemType Directory -Force $dir | Out-Null
    Get-ChildItem $dir -Recurse -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
    # the only run of these tests on CI's win-x64 job: a test that hangs is stopped and named, as in the other jobs
    dotnet test agent/PhoneBox.Agent.Tests --nologo -v q --collect:"XPlat Code Coverage" `
      --blame-hang-timeout 5m --blame-hang-dump-type none --settings tests/agent/coverage.runsettings --results-directory $dir
    if ($LASTEXITCODE -ne 0) { Write-Host "FAIL agent: dotnet test failed"; $testsFailed = $true }
  }
  $xml = Get-ChildItem $dir -Recurse -Filter coverage.cobertura.xml -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($xml) {
    $flat = Join-Path $dir 'coverage.cobertura.xml'
    if ($xml.FullName -ne $flat) { Copy-Item $xml.FullName $flat -Force }
    Gate 'agent' 'cobertura' $flat $AgentThreshold
  } else { $results['agent'] = 'FAIL (no report)' }
  # a failed test fails the gate even when the lines reached still meet the threshold (Gate sets the result)
  if ($testsFailed) { $results['agent'] = 'FAIL (tests)' }
}

# --- android: the JVM unit tests -------------------------------------------------------
if (Want 'android') {
  $dir = Join-Path $out 'android'
  $testsFailed = $false
  New-Item -ItemType Directory -Force $dir | Out-Null
  if (-not $SkipTests) {
    Push-Location android
    try { & .\gradlew.bat :app:jacocoDebugUnitTestReport --no-daemon --console=plain --max-workers=2 }
    finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { Write-Host "FAIL android: gradle failed"; $testsFailed = $true }
    Copy-Item android/app/build/reports/jacoco/jacocoDebugUnitTestReport.xml $dir -Force -ErrorAction SilentlyContinue
  }
  Gate 'android' 'jacoco' (Join-Path $dir 'jacocoDebugUnitTestReport.xml') $AndroidThreshold
  if ($testsFailed) { $results['android'] = 'FAIL (tests)' }
}

# --- python: the tools/ scripts that run on this OS -------------------------------------
if (Want 'python') {
  $dir = Join-Path $out 'python'
  New-Item -ItemType Directory -Force $dir | Out-Null
  $covData = Join-Path $dir '.coverage'
  $scriptFailed = $false
  if (-not $SkipTests) {
    Remove-Item $covData -ErrorAction SilentlyContinue
    $env:COVERAGE_FILE = $covData
    # the scripts CI runs on a Linux runner too, minus the ones that need a shell or package
    # manager this OS has not (Unix installers, deb/rpm); they are listed in the header.
    $scripts = 'tools/test-winget-manifests.py', 'tools/test-agent-stream.py', 'tools/test-bridge-checks.py',
               'tools/test-copilot-bridge.py', 'tools/check-release.py'
    foreach ($script in $scripts) {
      python -m coverage run --append $script
      if ($LASTEXITCODE -ne 0) { Write-Host "FAIL python: $script exited $LASTEXITCODE"; $scriptFailed = $true }
    }
    python -m coverage json --include="tools/*" --omit="tools/ui-tests/*" -o (Join-Path $dir 'coverage.json')
    Remove-Item Env:COVERAGE_FILE
  }
  Gate 'python' 'python' (Join-Path $dir 'coverage.json') $PythonThreshold
  # a script that failed fails the gate even when the lines it reached still meet the threshold (Gate sets the result)
  if ($scriptFailed) { $results['python'] = 'FAIL (tests)' }
}

# --- ui: Playwright against the web demo ------------------------------------------------
if (Want 'ui') {
  $dir = Join-Path $out 'ui'
  New-Item -ItemType Directory -Force $dir | Out-Null
  if (-not $SkipTests) {
    $json = Join-Path $dir 'ui-coverage.json'
    Remove-Item $json -ErrorAction SilentlyContinue
    # a fresh checkout (CI) has no node_modules: install what the specs need, bounded by the run's timeout
    if (-not (Test-Path tools/ui-tests/node_modules)) {
      Push-Location tools/ui-tests
      try { npm ci; npx playwright install chromium }
      finally { Pop-Location }
      if ($LASTEXITCODE -ne 0) { Write-Host 'FAIL ui: could not install the Playwright dependencies' }
    }
    Push-Location tools/ui-tests
    try {
      $env:UI_COVERAGE_JSON = $json
      npx playwright test --workers=1 @PlaywrightArgs
    }
    finally {
      Remove-Item Env:UI_COVERAGE_JSON -ErrorAction SilentlyContinue
      Pop-Location
    }
    # one file per Playwright worker: merge them (a file's lines are the same in every worker)
    $merged = @{}
    Get-ChildItem $dir -Filter 'ui-coverage-*.json' -ErrorAction SilentlyContinue | ForEach-Object {
      $part = Get-Content $_.FullName -Raw | ConvertFrom-Json
      foreach ($prop in $part.files.PSObject.Properties) {
        $have = $merged[$prop.Name]
        $merged[$prop.Name] = if ($null -eq $have) {
          [pscustomobject]@{ total = $prop.Value.total; covered = $prop.Value.covered }
        } else {
          [pscustomobject]@{
            total   = [math]::Max($have.total, $prop.Value.total)
            covered = [math]::Max($have.covered, $prop.Value.covered)
          }
        }
      }
      Remove-Item $_.FullName
    }
    [pscustomobject]@{ files = $merged } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $dir 'ui-coverage.json')
  }
  Gate 'ui' 'v8' (Join-Path $dir 'ui-coverage.json') $UiThreshold
}

# --- the aggregate gate ----------------------------------------------------------------
Write-Host ''
Write-Host 'Coverage by project'
foreach ($name in $results.Keys) { Write-Host ("  {0,-8} {1}" -f $name, $results[$name]) }
if ($NoGate) { Write-Host 'Gate not enforced (-NoGate)'; exit 0 }
$failed = @($results.Keys | Where-Object { $results[$_] -ne 'PASS' })
if ($failed.Count -gt 0) { Write-Host "COVERAGE GATE FAILED: $($failed -join ', ')"; exit 1 }
Write-Host 'Coverage gate passed'
exit 0
