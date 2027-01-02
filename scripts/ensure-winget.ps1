# GitHub-hosted Windows images may need WinGet registered for the runner account.
$ErrorActionPreference = 'Stop'
if (!(Get-Command winget.exe -ErrorAction SilentlyContinue)) {
    Install-Module Microsoft.WinGet.Client -Scope CurrentUser -Repository PSGallery -Force
    Repair-WinGetPackageManager -AllUsers
}
winget --version
if ($LASTEXITCODE) { throw 'WinGet CLI unavailable' }
