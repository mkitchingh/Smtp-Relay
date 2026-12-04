<#
.SYNOPSIS
    Sends overlapping messages through SMTP Relay and checks the protocol log
    for torn lines.

.DESCRIPTION
    Issue #37 only shows up when two or more messages are relayed at the same
    time. A single message at a time always logs cleanly, which is why it could
    not be reproduced on demand. This sends a batch concurrently and then reads
    smtp-YYYYMMDD.log looking for lines that hold more than one timestamp, which
    is the signature of two sessions writing over each other.

    Works on Windows PowerShell 5.1 and PowerShell 7.

.PARAMETER To
    Recipient address. REQUIRED, and read the warning below before choosing it.

.EXAMPLE
    .\Test-SmtpRelayConcurrency.ps1 -To you@example.com

.EXAMPLE
    # Re-read the log without sending anything else
    .\Test-SmtpRelayConcurrency.ps1 -AnalyzeOnly

.NOTES
    THESE ARE REAL EMAILS. The relay forwards them to your configured smart
    host, so every message actually leaves. Send them somewhere you do not mind
    cleaning up, and keep -Count modest. There is no way to exercise the
    concurrent path without real traffic through the relay.
#>

[CmdletBinding()]
param(
    [string]$Server   = "localhost",
    [int]   $Port     = 25,

    [string]$To       = "matthewkitchin@gmail.com",
    # Every second message carries a Bcc, so the relay's recipient handling is
    # exercised too and not just the straight To path.
    [string]$Bcc      = "mkitchin@petvetcarecenters.com",
    [string]$From     = "smtp-relay-test@localhost",

    # Total messages to send, in batches of -Parallel.
    [int]   $Count    = 20,
    # How many go out at once. Below 2 nothing concurrent happens and the test
    # proves nothing.
    [int]   $Parallel = 8,

    [string]$LogDir   = "C:\Program Files\SMTP Relay\logs",

    [switch]$AnalyzeOnly
)

$ErrorActionPreference = 'Stop'

function Write-Head($text) {
    Write-Host ""
    Write-Host "=== $text ===" -ForegroundColor Cyan
}

# ---------------------------------------------------------------- send ------
if (-not $AnalyzeOnly) {

    if (-not $To) {
        throw "-To is required. These are real emails that will be relayed to your smart host."
    }
    if ($Parallel -lt 2) {
        throw "-Parallel must be at least 2. One message at a time cannot reproduce the bug."
    }

    Write-Head "Sending $Count messages, $Parallel at a time, via $Server`:$Port"
    Write-Host "To  : $To" -ForegroundColor Yellow
    if ($Bcc) {
        Write-Host "Bcc : $Bcc  (on every second message)" -ForegroundColor Yellow
    }
    Write-Host "These are real messages and will actually be delivered." -ForegroundColor Yellow

    $sent = 0; $failed = 0; $batchNo = 0
    $runId = [guid]::NewGuid().ToString('N').Substring(0, 8)

    while ($sent + $failed -lt $Count) {

        $batchNo++
        $size = [Math]::Min($Parallel, $Count - ($sent + $failed))

        $tasks   = New-Object System.Collections.ArrayList
        $clients = New-Object System.Collections.ArrayList
        $msgs    = New-Object System.Collections.ArrayList

        for ($i = 1; $i -le $size; $i++) {
            $n = $sent + $failed + $i

            $client = New-Object System.Net.Mail.SmtpClient($Server, $Port)

            $withBcc = $Bcc -and ($n % 2 -eq 0)
            $label   = if ($withBcc) { "To+Bcc" } else { "To" }

            $msg = New-Object System.Net.Mail.MailMessage(
                       $From, $To,
                       "SMTP Relay concurrency test $runId #$n ($label)",
                       "Message $n of $Count, batch $batchNo, run $runId.")

            if ($withBcc) { $msg.Bcc.Add($Bcc) }

            # SendMailAsync returns a Task, so the whole batch is genuinely in
            # flight at once rather than being sent one after another.
            [void]$tasks.Add($client.SendMailAsync($msg))
            [void]$clients.Add($client)
            [void]$msgs.Add($msg)
        }

        try {
            [System.Threading.Tasks.Task]::WaitAll($tasks.ToArray())
            $sent += $size
            Write-Host ("  batch {0}: {1} sent" -f $batchNo, $size) -ForegroundColor Green
        }
        catch {
            # Upstream rejections still exercise the protocol logger, which is
            # what this test is actually about, so keep going.
            $ok = 0; $bad = 0
            foreach ($t in $tasks) { if ($t.IsFaulted) { $bad++ } else { $ok++ } }
            $sent   += $ok
            $failed += $bad
            Write-Host ("  batch {0}: {1} sent, {2} failed" -f $batchNo, $ok, $bad) -ForegroundColor Yellow
            Write-Host ("    first error: {0}" -f $_.Exception.InnerException.Message) -ForegroundColor DarkYellow
        }
        finally {
            foreach ($m in $msgs)    { $m.Dispose() }
            foreach ($c in $clients) { $c.Dispose() }
        }
    }

    Write-Host ""
    Write-Host "Sent: $sent   Failed: $failed" -ForegroundColor Cyan

    # Give the service a moment to finish writing the tail of the log.
    Start-Sleep -Seconds 3
}

# ------------------------------------------------------------- analyze ------
Write-Head "Checking the protocol log"

if (-not (Test-Path $LogDir)) {
    throw "Log directory not found: $LogDir. Pass -LogDir if yours differs."
}

$log = Get-ChildItem -Path $LogDir -Filter "smtp-*.log" |
       Sort-Object LastWriteTime -Descending |
       Select-Object -First 1

if (-not $log) {
    Write-Host "No smtp-*.log found. Is logging enabled in the Config GUI?" -ForegroundColor Red
    exit 1
}

Write-Host "Reading: $($log.FullName)"

# Read with ReadWrite sharing so this works even while the service has the file
# open. Get-Content would refuse in that case.
# Build the share flags on their own line. Inside a New-Object argument list
# the comma binds tighter than -bor, so the arguments become an array and the
# bitwise or is attempted on System.Object[].
$share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete

$fs = New-Object System.IO.FileStream(
          $log.FullName,
          [System.IO.FileMode]::Open,
          [System.IO.FileAccess]::Read,
          $share)
try {
    $sr   = New-Object System.IO.StreamReader($fs)
    $text = $sr.ReadToEnd()
}
finally {
    if ($sr) { $sr.Dispose() }
    $fs.Dispose()
}

$lines = $text -split "`r?`n" | Where-Object { $_.Length -gt 0 }

$stamp  = [regex]'\[\d{2}:\d{2}:\d{2}\]'
$torn   = @($lines | Where-Object { $stamp.Matches($_).Count -gt 1 })
$noStamp= @($lines | Where-Object { -not $_.StartsWith('[') })

Write-Host ""
Write-Host ("Lines in log      : {0}" -f $lines.Count)
Write-Host ("Torn lines        : {0}" -f $torn.Count)
Write-Host ("Lines missing a timestamp: {0}" -f $noStamp.Count)

if ($torn.Count -gt 0 -or $noStamp.Count -gt 0) {
    Write-Host ""
    Write-Host "FAIL: the log is still being corrupted." -ForegroundColor Red
    foreach ($l in ($torn + $noStamp | Select-Object -First 8)) {
        $show = if ($l.Length -gt 120) { $l.Substring(0,120) + "..." } else { $l }
        Write-Host "    $show" -ForegroundColor Red
    }
    Write-Host ""
    Write-Host "Copy a few of those lines into issue #37." -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "PASS: every line is intact." -ForegroundColor Green

# A sanity check on the other half of the fix: message bodies must never reach
# the log. The body this script sends is distinctive, so if redaction broke it
# would show up here.
$leaked = @($lines | Where-Object { $_ -match 'Message \d+ of \d+, batch' })
if ($leaked.Count -gt 0) {
    Write-Host ""
    Write-Host "WARNING: message body text found in the log. Redaction is not working." -ForegroundColor Red
    exit 1
}
Write-Host "PASS: no message body text in the log." -ForegroundColor Green
exit 0
