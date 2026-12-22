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
    # App window with a sparkle on a blue-to-teal tile = "software, cleaned up".
    if ($w -eq 0) { $w = $size }; if ($h -eq 0) { $h = $size }
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = [single][Math]::Min($w, $h); $x = [single](($w - $s) / 2); $y = [single](($h - $s) / 2)
    $small = $s -le 24
    function P([double]$fx, [double]$fy) { New-Object System.Drawing.PointF ([single]($x + $s * $fx)), ([single]($y + $s * $fy)) }
    function RoundRect([double]$l, [double]$t, [double]$r, [double]$b, [double]$rad) {
        $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
        # (PowerShell names ignore case: keep these distinct from $l/$t/$w/$h)
        $px = $x + $s * $l; $py = $y + $s * $t; $pw = $s * ($r - $l); $ph = $s * ($b - $t); $d = [single]([Math]::Max(1, 2 * $s * $rad))
        $gp.AddArc([single]$px, [single]$py, $d, $d, 180, 90)
        $gp.AddArc([single]($px + $pw - $d), [single]$py, $d, $d, 270, 90)
        $gp.AddArc([single]($px + $pw - $d), [single]($py + $ph - $d), $d, $d, 0, 90)
        $gp.AddArc([single]$px, [single]($py + $ph - $d), $d, $d, 90, 90)
        $gp.CloseFigure(); $gp
    }
    function Sparkle([double]$cx, [double]$cy, [double]$r, $brush) {
        $k = 0.28   # waist of the four-point star
        $pts = @((P $cx ($cy - $r)), (P ($cx + $r * $k) ($cy - $r * $k)), (P ($cx + $r) $cy), (P ($cx + $r * $k) ($cy + $r * $k)),
                 (P $cx ($cy + $r)), (P ($cx - $r * $k) ($cy + $r * $k)), (P ($cx - $r) $cy), (P ($cx - $r * $k) ($cy - $r * $k)))
        $g.FillPolygon($brush, [System.Drawing.PointF[]]$pts)
    }

    # Tile
    $pad = if ($small) { 0.02 } else { 0.05 }
    $tile = RoundRect $pad $pad (1 - $pad) (1 - $pad) 0.22
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush (P 0 0), (P 1 1),
        ([System.Drawing.Color]::FromArgb(59, 130, 246)), ([System.Drawing.Color]::FromArgb(13, 148, 136))
    $g.FillPath($grad, $tile)

    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $soft = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(205, 255, 255, 255))
    $penW = [single]([Math]::Max(1.2, $s * $(if ($small) { 0.09 } else { 0.065 })))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $penW
    $pen.LineJoin = 'Round'

    # App window: outline plus a solid title bar
    if ($small) { $wl = 0.12; $wt = 0.40; $wr = 0.62; $wb = 0.86 } else { $wl = 0.19; $wt = 0.37; $wr = 0.65; $wb = 0.79 }
    $g.DrawPath($pen, (RoundRect $wl $wt $wr $wb 0.07))
    $bar = RoundRect $wl $wt $wr ($wt + ($wb - $wt) * 0.30) 0.07
    $g.FillPath($white, $bar)

    # Sparkles (the "clean" part); the little one is dropped where it would only be a smudge
    if ($small) { Sparkle 0.75 0.27 0.22 $white }
    else {
        Sparkle 0.72 0.29 0.19 $white
        Sparkle 0.84 0.55 0.075 $soft
        Sparkle 0.48 0.21 0.055 $soft
    }

    foreach ($o in $grad, $white, $soft, $pen, $tile, $bar) { $o.Dispose() }
    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

# .ico containing PNG frames (Vista+ format)
$icoSizes = 16, 20, 24, 32, 40, 48, 64, 256   # 150%/200% DPI pick 24/32 and 48/64 instead of scaling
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
