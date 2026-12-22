#requires -version 5.1
<#
.SYNOPSIS
    Builds SoftwareCleanupManager.exe (standalone, .NET Framework 4.8 - ships with Windows 10/11)
    and SoftwareCleanupManager.msix.

.PARAMETER CertThumbprint
    Code-signing certificate (CurrentUser\My or LocalMachine\My) used to sign the EXE and the MSIX.
    Its Subject must equal -Publisher.

.PARAMETER CreateDevCert
    Creates a self-signed code-signing certificate in CurrentUser\My (for test sideloading only)
    and exports its PUBLIC part to dist\SoftwareCleanupManager-dev.cer.

.PARAMETER Publisher
    Defaults to the subject of the existing dev certificate. It keeps the old app name on purpose:
    changing it would need a new certificate and a new import into Trusted People.

.EXAMPLE
    .\build.ps1                       # unsigned EXE + unsigned MSIX
    .\build.ps1 -CreateDevCert        # signed with a new self-signed test cert
    .\build.ps1 -CertThumbprint ABC.. -Publisher "CN=Contoso, O=Contoso, C=US"
#>
[CmdletBinding()]
param(
    [string]$Publisher = 'CN=InstalledSoftwareManager Dev',
    [string]$CertThumbprint,
    [switch]$CreateDevCert,
    [string]$Version = '5.2.0.0'
)

$ErrorActionPreference = 'Stop'
$root  = $PSScriptRoot
$src   = Join-Path $root 'src'
$dist  = Join-Path $root 'dist'
$obj   = Join-Path $root 'obj'
$exeName = 'SoftwareCleanupManager.exe'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'csc.exe (.NET Framework 4.x) not found.' }

function Find-SdkTool([string]$name) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $hit = Get-ChildItem $kits -Recurse -Filter $name -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
    if ($hit) { $hit.FullName }
}

foreach ($d in $dist, $obj) { if (Test-Path $d) { Remove-Item $d -Recurse -Force }; New-Item -ItemType Directory $d | Out-Null }

# ---------------------------------------------------------------- icons / MSIX logos
Add-Type -AssemblyName System.Drawing
function New-LogoPng([int]$size, [string]$path, [int]$w = 0, [int]$h = 0) {
    if ($w -eq 0) { $w = $size }; if ($h -eq 0) { $h = $size }
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = [Math]::Min($w, $h); $x = ($w - $s) / 2; $y = ($h - $s) / 2
    $pad = [Math]::Max(1, $s * 0.08)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0, 95, 184))
    $g.FillRectangle($brush, [single]($x + $pad), [single]($y + $pad), [single]($s - 2 * $pad), [single]($s - 2 * $pad))
    # Box with a "minus" = remove software
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([single]([Math]::Max(1, $s * 0.09)))
    $g.DrawLine($pen, [single]($x + $s * 0.28), [single]($y + $s * 0.5), [single]($x + $s * 0.72), [single]($y + $s * 0.5))
    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

# .ico containing PNG frames (Vista+ format)
$icoSizes = 16, 32, 48, 256
$frames = foreach ($sz in $icoSizes) { $p = Join-Path $obj "icon$sz.png"; New-LogoPng $sz $p; ,[IO.File]::ReadAllBytes($p) }
$ico = Join-Path $obj 'app.ico'
$ms = New-Object IO.MemoryStream; $bw = New-Object IO.BinaryWriter $ms
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$icoSizes.Count)
$offset = 6 + 16 * $icoSizes.Count
for ($i = 0; $i -lt $icoSizes.Count; $i++) {
    $sz = $icoSizes[$i]; $b = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$b); $bw.Write([byte]$b); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$frames[$i].Length); $bw.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $bw.Write($f) }
$bw.Flush(); [IO.File]::WriteAllBytes($ico, $ms.ToArray()); $bw.Dispose()

# ---------------------------------------------------------------- compile EXE
$exe = Join-Path $dist $exeName
$sources = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }
& $csc /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /warnaserror- `
    "/out:$exe" "/win32manifest:$(Join-Path $src 'app.manifest')" "/win32icon:$ico" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Security.dll /r:System.ServiceProcess.dll /r:System.Xml.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)." }
Write-Host "EXE  -> $exe" -ForegroundColor Green

# ---------------------------------------------------------------- certificate (optional)
$cert = $null
if ($CreateDevCert) {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $Publisher `
        -CertStoreLocation Cert:\CurrentUser\My -KeyUsage DigitalSignature -KeyExportPolicy NonExportable `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') -NotAfter (Get-Date).AddYears(1)
    Write-Host "Dev certificate created: $($cert.Thumbprint) (public part exported to dist)" -ForegroundColor Yellow
}
elseif ($CertThumbprint) {
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My | Where-Object Thumbprint -eq $CertThumbprint | Select-Object -First 1
    if (-not $cert) { throw "Certificate $CertThumbprint not found." }
}
if ($cert -and $cert.Subject -ne $Publisher) { throw "Certificate subject '$($cert.Subject)' must equal -Publisher '$Publisher'." }
# A self-signed test cert: export its PUBLIC part so an admin can trust it (LocalMachine\TrustedPeople).
if ($cert -and $cert.Subject -eq $cert.Issuer) {
    Export-Certificate -Cert $cert -FilePath (Join-Path $dist 'SoftwareCleanupManager-dev.cer') | Out-Null
}

$signtool = Find-SdkTool 'signtool.exe'
function Invoke-Sign([string]$file) {
    if (-not $cert) { return }
    if (-not $signtool) { throw 'signtool.exe not found (install the Windows SDK).' }
    $tsArgs = @('/tr', 'http://timestamp.digicert.com', '/td', 'SHA256')
    if ($CreateDevCert) { $tsArgs = @() }   # no need to timestamp a throwaway test cert
    & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint @tsArgs $file
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $file" }
}
Invoke-Sign $exe

# ---------------------------------------------------------------- MSIX
$makeappx = Find-SdkTool 'makeappx.exe'
if (-not $makeappx) { Write-Warning 'makeappx.exe not found - skipping MSIX (install the Windows 10/11 SDK).'; return }

$layout = Join-Path $obj 'msix'
$assets = Join-Path $layout 'Assets'
New-Item -ItemType Directory $assets -Force | Out-Null
Copy-Item $exe $layout
New-LogoPng 50  (Join-Path $assets 'StoreLogo.png')
New-LogoPng 44  (Join-Path $assets 'Square44x44Logo.png')
New-LogoPng 150 (Join-Path $assets 'Square150x150Logo.png')
New-LogoPng 0   (Join-Path $assets 'Wide310x150Logo.png') 310 150

$manifest = Get-Content (Join-Path $root 'packaging\AppxManifest.xml') -Raw
$pubXml = [Security.SecurityElement]::Escape($Publisher)
$manifest = $manifest.Replace('$PUBLISHER$', $pubXml).Replace('$VERSION$', $Version)
Set-Content (Join-Path $layout 'AppxManifest.xml') $manifest -Encoding UTF8

$msix = Join-Path $dist 'SoftwareCleanupManager.msix'
& $makeappx pack /o /d $layout /p $msix /nv
if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)." }
Invoke-Sign $msix
Write-Host "MSIX -> $msix $(if (-not $cert) { '(UNSIGNED - sign it before installing)' })" -ForegroundColor Green
