param(
    [switch]$SkipSign
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$msixRoot = $PSScriptRoot
$outDir = Join-Path $msixRoot "out"
$stageDir = Join-Path $outDir "stage"
$msixPath = Join-Path $outDir "DocuLife_0.1.0.0_x64.msix"

# Locate dotnet
$dotnet = "dotnet"
$userDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (Test-Path $userDotnet) { $dotnet = $userDotnet }

# Locate Windows SDK tools (makeappx.exe, signtool.exe)
$sdkBins = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin" -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match "^10\." } |
    Sort-Object Name -Descending

$makeAppx = $null
$signTool = $null
foreach ($bin in $sdkBins) {
    $ma = Join-Path $bin.FullName "x64\makeappx.exe"
    $st = Join-Path $bin.FullName "x64\signtool.exe"
    if (Test-Path $ma) { $makeAppx = $ma }
    if (Test-Path $st) { $signTool = $st }
    if ($makeAppx -and $signTool) { break }
}
if (-not $makeAppx) { throw "makeappx.exe not found in Windows Kits 10." }

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stageDir, $outDir | Out-Null

# Build Editor.Web bundle before dotnet publish so WebAssets/ are included
$editorWebDir = Join-Path $repoRoot "src\Editor.Web"
$npmCmd = Get-Command npm -ErrorAction SilentlyContinue
if (-not $npmCmd) { throw "npm not found on PATH." }
Push-Location $editorWebDir
try {
    if (-not (Test-Path (Join-Path $editorWebDir "node_modules"))) {
        Write-Host "[MSIX] Installing Editor.Web npm dependencies..."
        & $npmCmd.Source ci | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed." }
    }
    Write-Host "[MSIX] Building Editor.Web bundle..."
    & $npmCmd.Source run build | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "npm run build failed." }
}
finally {
    Pop-Location
}

Write-Host "[MSIX] Publishing DocuLife.App (win-x64, Release)..."
& $dotnet publish (Join-Path $repoRoot "src\App.Wpf\DocuLife.App.csproj") `
    -c Release -r win-x64 --self-contained false -o $stageDir | Out-Host
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Copy-Item (Join-Path $msixRoot "AppxManifest.xml") (Join-Path $stageDir "AppxManifest.xml") -Force
Copy-Item (Join-Path $msixRoot "Assets") (Join-Path $stageDir "Assets") -Recurse -Force

if (Test-Path $msixPath) { Remove-Item $msixPath -Force }

Write-Host "[MSIX] Packing $msixPath..."
& $makeAppx pack /d $stageDir /p $msixPath /o | Out-Host
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed." }

if (-not $SkipSign) {
    if (-not $signTool) { throw "signtool.exe not found in Windows Kits 10." }
    $pfxPath = Join-Path $outDir "DocuLifeTestCert.pfx"
    $certPass = ConvertTo-SecureString -String "DocuLifeTest123!" -Force -AsPlainText

    if (-not (Test-Path $pfxPath)) {
        Write-Host "[MSIX] Generating local self-signed test certificate (CN=SimpleFixSolutionsTest)..."
        $cert = New-SelfSignedCertificate `
            -Type Custom `
            -Subject "CN=SimpleFixSolutionsTest" `
            -KeyUsage DigitalSignature `
            -FriendlyName "DocuLife Phase 1 Test Cert" `
            -CertStoreLocation "Cert:\CurrentUser\My" `
            -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
        Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $certPass | Out-Null
    }

    Write-Host "[MSIX] Signing $msixPath with test certificate..."
    & $signTool sign /fd SHA256 /a /f $pfxPath /p "DocuLifeTest123!" $msixPath | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed." }
}

$sizeMb = [Math]::Round((Get-Item $msixPath).Length / 1MB, 2)
Write-Host "[MSIX] SUCCESS: $msixPath ($sizeMb MB)"
