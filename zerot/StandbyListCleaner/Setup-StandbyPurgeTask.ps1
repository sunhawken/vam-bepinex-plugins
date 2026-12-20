# Run ONCE as administrator. Creates the elevated scheduled task "VaM ISLC Purge" that runs ISLC's own "-purge".
# VaM is not elevated, and Windows only lets an elevated process empty the standby list, so the plugin starts this task instead.
param([string]$Islc = 'T:\New folder\software\Programs\ISLC v1.0.3.4\Intelligent standby list cleaner ISLC.exe',
      [string]$Name = 'VaM ISLC Purge')
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Write-Host 'Run this from an administrator PowerShell.'; exit 1 }
if (-not (Test-Path -LiteralPath $Islc)) { Write-Host "ISLC not found: $Islc"; exit 1 }
$a = New-ScheduledTaskAction -Execute $Islc -Argument '-purge' -WorkingDirectory (Split-Path $Islc)
$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName $Name -Action $a -Principal $p -Settings $s -Force | Out-Null
Write-Host "Task '$Name' created. VaM can now start it without being elevated."
