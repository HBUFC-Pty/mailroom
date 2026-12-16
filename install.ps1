# Builds Mailroom and installs it for this Windows user: the app in %LOCALAPPDATA%\Programs\Mailroom, a shortcut on the
# desktop, and one in the Startup folder so it opens when you sign in to Windows (Task Manager, Startup apps turns that off).
# Run it again after pulling changes to update. Your mail and sign-ins stay in %LOCALAPPDATA%\Mailroom.
# Run it from a normal PowerShell window: apps started from inside the Claude desktop app get a private copy of AppData,
# so an install from there lands where Windows and your shortcuts cannot see it.
$ErrorActionPreference = 'Stop'
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Mailroom'
$stage = Join-Path $PSScriptRoot 'Mailroom\bin\install'
# Build while Mailroom keeps running, then close it only for the copy (seconds, not the whole build), so it cannot be
# reopened halfway and lock the files. build, not publish: publish leaves out the compiled XAML (.xbf) and Mailroom.pri,
# and the window then fails to load.
dotnet build (Join-Path $PSScriptRoot 'Mailroom') -c Release -o $stage
if ($LASTEXITCODE) { throw 'Build failed, nothing installed' }
# Closing Mailroom's window only puts it in the notification area, so the new build's --quit ends it.
# ponytail: CloseMainWindow is for a Mailroom from before the tray, which has no --quit; drop it once none is installed
$old = @(Get-Process Mailroom -ErrorAction SilentlyContinue | Where-Object Path -like "$dest\*")
$old | ForEach-Object { $_.CloseMainWindow() | Out-Null }
if ($old) { Start-Process (Join-Path $stage 'Mailroom.exe') '--quit' -Wait }
# Quitting can take several seconds, and a mail being written keeps Mailroom open. Stop before copying if it is still
# open, so the installed version stays whole and running rather than half replaced and closed.
$old | ForEach-Object { if (-not $_.WaitForExit(30000)) { throw 'Mailroom is still open, so nothing was changed. Close it, and any mail you are writing in it, then run this again.' } }
# robocopy copies only the files that changed, prints only errors, and returns 8 or more when a file could not be copied
robocopy $stage $dest /E /R:3 /W:1 /NFL /NDL /NJH /NJS /NP
if ($LASTEXITCODE -ge 8) { throw 'Mailroom was not fully updated, most likely because it is open. Close it, then run this again.' }
$exe = Join-Path $dest 'Mailroom.exe'
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Startup')) {
    $link = $shell.CreateShortcut((Join-Path $folder 'Mailroom.lnk'))
    $link.TargetPath = $exe
    $link.WorkingDirectory = $dest
    $link.IconLocation = "$exe,0"
    $link.Description = 'Mailroom mail app'
    $link.Save()
}
Start-Process $exe
"Installed to $dest, with shortcuts on the desktop and in Startup."
# The connector Claude starts (README: Claude). A copy Claude has open cannot be overwritten but can be renamed, so the old
# files are moved aside and each Claude uses the new ones from its next start; the old ones go at a later install.
Remove-Item (Join-Path $dest '*.old') -ErrorAction SilentlyContinue
$stamp = [DateTime]::Now.Ticks
Get-ChildItem $dest -Filter 'mailroom-connector.*' | Where-Object Extension -ne '.old' | Rename-Item -NewName { "$($_.Name).$stamp.old" }
dotnet build (Join-Path $PSScriptRoot 'connector') -c Release -o $dest
if ($LASTEXITCODE) { Write-Warning 'The connector for Claude did not build, so Claude will not find it when it next starts. Run this again.' }
