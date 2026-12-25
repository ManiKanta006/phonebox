<#
.SYNOPSIS
  Starts, stops, restarts or rebuilds the Windows agent of this checkout (Debug build), without keeping a terminal busy.
.DESCRIPTION
  start    start the agent; builds it first when there is no build yet (the default)
  stop     stop it
  restart  stop and start it, without building
  build    stop it, build it and start it

  Only the agent built in this checkout is stopped: an installed PhoneBox, or one from another checkout, keeps running.
  Anything after the action goes to the agent, for example a settings file and port of its own (see "Isolated agent
  runs" in docs/DEVELOPMENT.md).
.EXAMPLE
  .\scripts\dev-agent.ps1 build
.EXAMPLE
  .\scripts\dev-agent.ps1 start --config "D:\test folder\config.json" --port 18765
#>
param(
    [Parameter(Position = 0)][ValidateSet('start', 'stop', 'restart', 'build')][string]$Action = 'start',
    [Parameter(ValueFromRemainingArguments)][string[]]$AgentArgs = @()
)
$ErrorActionPreference = 'Stop'
$framework = 'net10.0-windows10.0.19041.0'
$project = Join-Path (Split-Path $PSScriptRoot) 'agent\PhoneBox.Agent'
$exe = Join-Path $project "bin\Debug\$framework\PhoneBoxAgent.exe"

# By path, not by name alone: the installed agent has the same name
function Get-DevAgent { @(Get-Process PhoneBoxAgent -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) }

function Stop-DevAgent {
    $running = Get-DevAgent
    if (-not $running) { return $false }
    $running | Stop-Process -Force
    # its files and ports are free only once it is gone
    $running | Wait-Process -Timeout 10
    return $true
}

function Build-DevAgent {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 10 SDK is required: winget install Microsoft.DotNet.SDK.10' }
    dotnet build $project -f $framework --nologo -v q
    if ($LASTEXITCODE) { throw "dotnet build failed (exit code $LASTEXITCODE)" }
}

function Start-DevAgent {
    $options = @{ FilePath = $exe; PassThru = $true }
    # Start-Process joins the arguments with spaces and does not quote them
    if ($AgentArgs) { $options.ArgumentList = @($AgentArgs | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } }) }
    $agent = Start-Process @options
    # an agent that finds its port taken, or another one running, ends right away
    if ($agent.WaitForExit(3000)) { throw "The agent stopped right after it started (exit code $($agent.ExitCode)). Is another PhoneBox agent running?" }
    Write-Host "Agent started (process $($agent.Id))."
}

switch ($Action) {
    'stop' { if (Stop-DevAgent) { Write-Host 'Agent stopped.' } else { Write-Host 'The agent of this checkout is not running.' } }
    'start' {
        if ($running = Get-DevAgent) { Write-Host "Agent already running (process $($running.Id -join ', '))."; return }
        if (-not (Test-Path -LiteralPath $exe)) { Build-DevAgent }
        Start-DevAgent
    }
    'restart' {
        $null = Stop-DevAgent
        if (-not (Test-Path -LiteralPath $exe)) { Build-DevAgent }
        Start-DevAgent
    }
    'build' {
        $null = Stop-DevAgent
        Build-DevAgent
        Start-DevAgent
    }
}
