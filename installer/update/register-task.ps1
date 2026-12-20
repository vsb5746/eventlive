# D-139: makes the scheduled task "\EventStudio\Update" that installs EventStudio's own updates (apply-update.ps1, as
# SYSTEM). Run by the installer (administrator install only). Any signed-in user may start the task (EventStudio runs
# without administrator rights), but not change it; it only ever installs a newer EventStudio signed like this one.
param([Parameter(Mandatory)][string]$AppDir)
$ErrorActionPreference = 'Stop'
$ps = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
$script = Join-Path $AppDir 'update\apply-update.ps1'
$arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`""
# An update runs this installer from inside the task itself: registering it again could stop that task (and the setup
# it waits for). Same task already there: leave it.
$existing = Get-ScheduledTask -TaskPath '\EventStudio\' -TaskName 'Update' -ErrorAction SilentlyContinue
if ($existing -and $existing.Actions.Count -eq 1 -and $existing.Actions[0].Execute -eq $ps -and $existing.Actions[0].Arguments -eq $arguments) {
    Write-Host 'Scheduled task \EventStudio\Update already registered.'
    exit 0
}
$action = New-ScheduledTaskAction -Execute $ps -Argument $arguments
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable:$false `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -MultipleInstances Queue  # a retry right after a refusal still runs
Register-ScheduledTask -TaskPath '\EventStudio\' -TaskName 'Update' -Action $action -Principal $principal -Settings $settings `
    -Description 'Installs a downloaded EventStudio update when it is signed like the installed copy and newer (D-139).' -Force | Out-Null
# SYSTEM and administrators: everything. Authenticated users: read and run (FRFX), not change.
$svc = New-Object -ComObject Schedule.Service
$svc.Connect()
$svc.GetFolder('\EventStudio').GetTask('Update').SetSecurityDescriptor('D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;AU)', 0)
Write-Host 'Scheduled task \EventStudio\Update registered.'
