param(
    [string]$Mailbox,
    [int]$Minutes = 10,
    [string]$OutputDirectory = ([Environment]::GetFolderPath('DesktopDirectory')),
    [switch]$OnlyOnFault
)

# Run on the Exchange server in Exchange Management Shell. No PowerShell 2+ syntax.
# Read-only. The report omits addresses, usernames, IPs, session identifiers and event text.
if ($Mailbox -notmatch '^[^@\s]+@[^@\s]+$' -or $Minutes -lt 1 -or $Minutes -gt 1440) {
    throw 'Specify an SMTP address in -Mailbox and a lookback of 1 to 1440 minutes.'
}
if (!(Test-Path -LiteralPath $OutputDirectory -PathType Container)) {
    throw 'OutputDirectory must be an existing local folder.'
}

$now = Get-Date
$since = $now.AddMinutes(-$Minutes)
$file = Join-Path $OutputDirectory ('Exchange-Calendar-Health-' + $now.ToString('yyyyMMdd-HHmmss-fff') + '.txt')
$legacyDn = ''
if (Get-Command Get-Mailbox -ErrorAction SilentlyContinue) {
    $boxes = @(Get-Mailbox -Identity $Mailbox -ErrorAction SilentlyContinue)
    if ($boxes.Count -eq 1) { $legacyDn = [string]$boxes[0].LegacyExchangeDN }
}

$eventErrors = @()
$events = @(Get-EventLog -LogName Application -Newest 5000 -ErrorAction SilentlyContinue -ErrorVariable eventErrors)
$sinceEvents = @($events | Where-Object { $_.TimeGenerated -ge $since })
$limits = @($sinceEvents | Where-Object { $_.Source -eq 'MSExchangeIS' -and $_.EventID -eq 9646 })
$boxLimits = @($limits | Where-Object { $legacyDn -ne '' -and $_.Message -match [regex]::Escape('"' + $legacyDn + '"') })
$messages = @($boxLimits | Where-Object { $_.Message -match '\bobjtMessage\b' })
# Only count EXCDO events that explicitly name the SMTP address. 8206 and 8213 may be for a different mailbox.
$calendarEvents = @($sinceEvents | Where-Object {
    $_.Source -eq 'EXCDO' -and ($_.EventID -eq 8199 -or $_.EventID -eq 8230) -and $_.Message -match ('(?<!\S)' + [regex]::Escape($Mailbox) + '\s*:')
})
$incomplete = $eventErrors.Count -gt 0 -or ($events.Count -ge 5000 -and $events[-1].TimeGenerated -ge $since)
if ($OnlyOnFault -and !$incomplete -and $legacyDn -ne '' -and $boxLimits.Count -eq 0 -and $calendarEvents.Count -eq 0) { return }

& {
    'From UTC: ' + $since.ToUniversalTime().ToString('u')
    'Captured UTC: ' + $now.ToUniversalTime().ToString('u')
    'Application entries inspected: ' + $events.Count + ' (up to 5000 newest)'
    if ($incomplete) { 'Application log coverage incomplete; do not interpret zero as no errors.' }
    'MSExchangeIS 9646 on server: ' + $limits.Count
    if ($legacyDn -eq '') { 'Mailbox LegacyExchangeDN unavailable; 9646 cannot be attributed to this mailbox.' }
    else {
        'MSExchangeIS 9646 for mailbox: ' + $boxLimits.Count + ' (objtMessage: ' + $messages.Count + ')'
        $boxLimits | Select-Object -First 20 | Format-Table TimeGenerated,Source,EventID -AutoSize
    }
    'EXCDO 8199/8230 for mailbox: ' + $calendarEvents.Count
    $calendarEvents | Select-Object -First 20 | Format-Table TimeGenerated,Source,EventID -AutoSize

    'Snapshot of active logons (if exposed by this Exchange build):'
    if ($legacyDn -eq '') {
        'Logon statistics skipped: the mailbox must resolve to one known identity.'
    } elseif (Get-Command Get-LogonStatistics -ErrorAction SilentlyContinue) {
        $logonErrors = @()
        $logons = @(Get-LogonStatistics -Identity $legacyDn -ErrorAction SilentlyContinue -ErrorVariable logonErrors)
        'Rows returned: ' + $logons.Count
        if ($logonErrors.Count -gt 0) { 'Get-LogonStatistics failed; verify syntax and permissions in Exchange Management Shell.' }
        # ApplicationId may include arbitrary client text. Export only a known client category, not the raw string.
        $clientType = @{Name='ClientType';Expression={
            $app = [string]$_.ApplicationId
            if ($app -match '(?i)\bClient=(OWA|MSExchangeRPC|WebServices|AirSync|Outlook|Transport)(?:\b|$)') { $matches[1] }
            else { 'Unknown' }
        }}
        $logons | Format-Table $clientType,LogonTime,LastAccessTime,CurrentOpenMessages,OpenItemCount,OpenMessageCount -AutoSize
        'Blank fields were not exposed; this is not proof of zero open objects. A client type is a clue, not proof of which session hit 9646.'
    } else {
        'Get-LogonStatistics is not available in this shell.'
    }
} | Out-File -FilePath $file -Encoding Unicode -Width 200 -NoClobber -ErrorAction Stop
$file
