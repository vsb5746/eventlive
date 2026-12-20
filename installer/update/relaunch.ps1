# D-139: opens EventStudio again after its update task has finished (installed, refused or failed). Started by
# EventStudio, as the signed-in user, just before it closes for the update; it waits for the task's result.json.
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$ResultFile,
    [int]$TimeoutMinutes = 20
)
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
while ((Get-Date) -lt $deadline -and -not (Test-Path -LiteralPath $ResultFile)) { Start-Sleep -Seconds 2 }
# Let setup finish closing, and EventStudio's old process end, before opening it again.
Start-Sleep -Seconds 3
for ($i = 0; $i -lt 60 -and (Get-Process -Name 'EventStudio' -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 1 }
if (-not (Get-Process -Name 'EventStudio' -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath $Exe)) {
    Start-Process -FilePath $Exe -WorkingDirectory (Split-Path -Parent $Exe)
}
