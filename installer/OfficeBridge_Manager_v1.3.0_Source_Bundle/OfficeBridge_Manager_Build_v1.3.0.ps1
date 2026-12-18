$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Source = Join-Path $ProjectDir 'officebridge_manager_v1.3.0.py'
$BuildVenv = Join-Path $ProjectDir '.build-venv'

if (-not (Test-Path $Source)) {
    throw "Source file not found: $Source"
}

$Python = Get-Command python -ErrorAction SilentlyContinue
if (-not $Python) {
    throw 'Python 3.11 or 3.12 is required on the BUILD computer only. End users will not need Python.'
}

if (-not (Test-Path $BuildVenv)) {
    python -m venv $BuildVenv
}
$VenvPython = Join-Path $BuildVenv 'Scripts\python.exe'
$RedistDir = Join-Path $ProjectDir 'redist'
$VcRedist = Join-Path $RedistDir 'vc_redist.x64.exe'
New-Item -ItemType Directory -Force -Path $RedistDir | Out-Null
Write-Host 'Downloading Microsoft Visual C++ 2015-2022 x64 Runtime...'
Invoke-WebRequest -Uri 'https://aka.ms/vs/17/release/vc_redist.x64.exe' -OutFile $VcRedist -UseBasicParsing
$Signature = Get-AuthenticodeSignature -FilePath $VcRedist
if ($Signature.Status -ne 'Valid' -or $Signature.SignerCertificate.Subject -notmatch 'Microsoft') {
    throw 'The downloaded Visual C++ Redistributable does not have a valid Microsoft Authenticode signature.'
}
& $VenvPython -m pip install --upgrade pip
& $VenvPython -m pip install 'PySide6>=6.7,<7' 'paramiko>=3.4,<5' 'pyinstaller>=6.11,<7'

Push-Location $ProjectDir
try {
    & $VenvPython -m PyInstaller --clean --noconfirm --onefile --windowed `
        --name 'OfficeBridge_Manager_1.3.0' `
        --collect-all PySide6 `
        --collect-all paramiko `
        --collect-all cryptography `
        --collect-all bcrypt `
        --collect-all nacl `
        --hidden-import paramiko.transport `
        $Source
} finally {
    Pop-Location
}

$Exe = Join-Path $ProjectDir 'dist\OfficeBridge_Manager_1.3.0.exe'
if (-not (Test-Path $Exe)) {
    throw 'PyInstaller did not produce the expected EXE.'
}
Write-Host "Portable EXE created: $Exe" -ForegroundColor Green
Write-Host 'The EXE is self-contained; target Windows computers do not need Python or pip.'
$Iscc = Get-Command ISCC.exe -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path (Join-Path $ProjectDir 'installer') | Out-Null
if ($Iscc) {
    & $Iscc.Source (Join-Path $ProjectDir 'OfficeBridge_Manager_Setup_v1.3.0.iss')
    $Setup = Join-Path $ProjectDir 'installer\OfficeBridge_Manager_Setup_v1.3.0.exe'
    if (-not (Test-Path $Setup)) { throw 'Inno Setup did not produce the Setup.exe.' }
    Write-Host "Setup installer created: $Setup" -ForegroundColor Green
} else {
    Write-Host 'Inno Setup 6 was not found. The portable EXE is ready; compile the .iss file after installing Inno Setup 6.' -ForegroundColor Yellow
}
