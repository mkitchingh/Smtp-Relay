<#
.SYNOPSIS
    Verifies that SMTP Relay's IP restrictions still accept and reject the
    right senders.

.DESCRIPTION
    Relay restrictions are enforced in MessageRelayStore.SaveAsync, which
    returns 550 "Relay access denied" after DATA when the connecting IP is not
    permitted. This script drives three states and checks each one:

      1. Deny      - allowed list without loopback, so 127.0.0.1 must be REJECTED
      2. Allow all - AllowAllIPs true, so 127.0.0.1 must be ACCEPTED
      3. Restored  - your original config back, and must behave as it did

    It edits config.json and restarts the service between states, then always
    puts your original file back, including on Ctrl+C or an error. The backup
    path is printed at the start; if anything goes wrong you can restore it by
    hand with Copy-Item.

.NOTES
    Run elevated: it writes to C:\Program Files and restarts a service.
    Two real emails are sent (the accept cases). The reject case sends none.
#>

[CmdletBinding()]
param(
    [string]$ConfigPath  = "C:\Program Files\SMTP Relay\config.json",
    [string]$ServiceName = "SMTPRelayService",
    [string]$Server      = "127.0.0.1",   # explicit IPv4 so the source IP is predictable
    [int]   $Port        = 25,
    [string]$To          = "matthewkitchin@gmail.com",
    [string]$From        = "smtp-relay-test@localhost"
)

$ErrorActionPreference = 'Stop'
$script:Failures = 0

function Write-Head($t) { Write-Host ""; Write-Host "=== $t ===" -ForegroundColor Cyan }
function Pass($t) { Write-Host "  PASS: $t" -ForegroundColor Green }
function Fail($t) { Write-Host "  FAIL: $t" -ForegroundColor Red; $script:Failures++ }

# ----------------------------------------------------------- preflight -----
if (-not ([Security.Principal.WindowsPrincipal] `
          [Security.Principal.WindowsIdentity]::GetCurrent()
         ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this from an elevated PowerShell: it edits config.json and restarts the service."
}
if (-not (Test-Path $ConfigPath)) { throw "Config not found: $ConfigPath" }

$backup = Join-Path $env:TEMP ("config.backup.{0}.json" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
Copy-Item $ConfigPath $backup -Force

Write-Head "Backup"
Write-Host "  Original config saved to:" -ForegroundColor Yellow
Write-Host "    $backup" -ForegroundColor Yellow
Write-Host "  If this script dies, restore with:" -ForegroundColor Yellow
Write-Host "    Copy-Item '$backup' '$ConfigPath' -Force; Restart-Service $ServiceName" -ForegroundColor Yellow

# ------------------------------------------------------------- helpers -----
function Restart-Relay {
    Restart-Service -Name $ServiceName -Force
    $deadline = (Get-Date).AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 500
        $s = (Get-Service -Name $ServiceName).Status
    } while ($s -ne 'Running' -and (Get-Date) -lt $deadline)

    if ($s -ne 'Running') { throw "Service did not return to Running (is '$s')." }
    Start-Sleep -Seconds 2   # let it bind the listener
}

function Set-RelayConfig([scriptblock]$Mutate) {
    $cfg = Get-Content $ConfigPath -Raw | ConvertFrom-Json
    & $Mutate $cfg
    $cfg | ConvertTo-Json -Depth 10 | Set-Content $ConfigPath -Encoding UTF8
    Restart-Relay
}

# Returns 'accepted', or the SMTP failure text.
function Send-Probe([string]$Subject) {
    $client = New-Object System.Net.Mail.SmtpClient($Server, $Port)
    $msg    = New-Object System.Net.Mail.MailMessage($From, $To, $Subject, "Relay restriction probe.")
    try {
        $client.Send($msg)
        return 'accepted'
    }
    catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        return $e.Message
    }
    finally {
        $msg.Dispose(); $client.Dispose()
    }
}

# ---------------------------------------------------------------- tests -----
try {
    $runId = [guid]::NewGuid().ToString('N').Substring(0,6)

    # --- 1. loopback NOT in the allowed list -> must be rejected -------------
    Write-Head "1. Restricted: allowed list without loopback"
    Set-RelayConfig {
        param($c)
        $c.AllowAllIPs = $false
        $c.AllowedIPs  = @("10.0.0.0/8")   # deliberately excludes 127.0.0.1
    }
    Write-Host "  AllowAllIPs=false  AllowedIPs=10.0.0.0/8"

    $r = Send-Probe "Relay restriction probe $runId (expect reject)"
    if ($r -eq 'accepted') {
        Fail "message was ACCEPTED from 127.0.0.1 but the allowed list excludes it"
    }
    elseif ($r -match 'Relay access denied' -or $r -match '550' -or $r -match 'mailbox unavailable') {
        Pass "rejected as expected -> $r"
    }
    else {
        Fail "rejected, but not by the relay restriction. Got: $r"
    }

    # --- 2. AllowAllIPs -> must be accepted ---------------------------------
    Write-Head "2. Unrestricted: AllowAllIPs = true"
    Set-RelayConfig { param($c) $c.AllowAllIPs = $true }
    Write-Host "  AllowAllIPs=true"

    $r = Send-Probe "Relay restriction probe $runId (expect accept)"
    if ($r -eq 'accepted') { Pass "accepted as expected" }
    else { Fail "should have been accepted. Got: $r" }
}
finally {
    # Always put the original back, whatever happened above.
    Write-Head "3. Restoring your original config"
    try {
        Copy-Item $backup $ConfigPath -Force
        Restart-Relay
        Write-Host "  Restored from $backup"

        $orig = Get-Content $ConfigPath -Raw | ConvertFrom-Json
        Write-Host ("  AllowAllIPs={0}  AllowedIPs={1}" -f `
                    $orig.AllowAllIPs, ($orig.AllowedIPs -join ', '))

        $r = Send-Probe "Relay restriction probe restored"
        if ($r -eq 'accepted') { Pass "relay works again on your real config" }
        else { Fail "relay NOT working after restore. Got: $r" }
    }
    catch {
        Write-Host "  RESTORE FAILED: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "  Restore manually:" -ForegroundColor Red
        Write-Host "    Copy-Item '$backup' '$ConfigPath' -Force; Restart-Service $ServiceName" -ForegroundColor Red
        $script:Failures++
    }
}

Write-Host ""
if ($script:Failures -gt 0) {
    Write-Host "$script:Failures check(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host "All relay restriction checks passed." -ForegroundColor Green
exit 0
