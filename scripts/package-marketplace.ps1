[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$NopCommerceDir,

    [string]$OutputZip = "",

    [switch]$SkipNopClear
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputZip)) {
    $OutputZip = Join-Path $RepoRoot "dist\paymos-nopcommerce-4.80.zip"
}

$NopWebProj = Join-Path $NopCommerceDir "src\Presentation\Nop.Web\Nop.Web.csproj"
if (-not (Test-Path $NopWebProj)) {
    throw "NopCommerceDir '$NopCommerceDir' does not contain src\Presentation\Nop.Web\Nop.Web.csproj."
}

$PluginsDir = Join-Path $NopCommerceDir "src\Plugins"
$DestCore = Join-Path $PluginsDir "Paymos.Nop.Core"
$DestPlugin = Join-Path $PluginsDir "Nop.Plugin.Payments.Paymos"

if (Test-Path $DestCore) { Remove-Item -Recurse -Force $DestCore }
if (Test-Path $DestPlugin) { Remove-Item -Recurse -Force $DestPlugin }

Copy-Item -Recurse -Force (Join-Path $RepoRoot "src\Paymos.Nop.Core") $DestCore
Copy-Item -Recurse -Force (Join-Path $RepoRoot "src\Nop.Plugin.Payments.Paymos") $DestPlugin

foreach ($clean in @("bin", "obj")) {
    $p1 = Join-Path $DestCore $clean
    $p2 = Join-Path $DestPlugin $clean
    if (Test-Path $p1) { Remove-Item -Recurse -Force $p1 }
    if (Test-Path $p2) { Remove-Item -Recurse -Force $p2 }
}

Write-Host "Building Nop.Web (Release)..."
dotnet build $NopWebProj --configuration Release
if ($LASTEXITCODE -ne 0) { throw "Nop.Web build failed." }

Write-Host "Building Nop.Plugin.Payments.Paymos (Release)..."
$pluginProj = Join-Path $DestPlugin "Nop.Plugin.Payments.Paymos.csproj"
$buildArgs = @("build", $pluginProj, "--configuration", "Release")
if ($SkipNopClear) {
    $buildArgs += "-p:SkipNopClear=true"
}
dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "Nop.Plugin.Payments.Paymos build failed." }

$BuiltDir = Join-Path $NopCommerceDir "src\Presentation\Nop.Web\Plugins\Payments.Paymos"
if (-not (Test-Path (Join-Path $BuiltDir "Nop.Plugin.Payments.Paymos.dll"))) {
    throw "Built plugin DLL not found in $BuiltDir"
}
if (-not (Test-Path (Join-Path $BuiltDir "Paymos.Nop.Core.dll"))) {
    throw "Paymos.Nop.Core.dll not found in $BuiltDir"
}

$StageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("paymos-nop-stage-" + [Guid]::NewGuid().ToString("N"))
$StagePluginDir = Join-Path $StageDir "4.80\Payments.Paymos"
New-Item -ItemType Directory -Force -Path (Join-Path $StagePluginDir "Views") | Out-Null

try {
    Copy-Item -Force (Join-Path $RepoRoot "uploadedItems.json") (Join-Path $StageDir "uploadedItems.json")
    Copy-Item -Force (Join-Path $BuiltDir "plugin.json") (Join-Path $StagePluginDir "plugin.json")
    Copy-Item -Force (Join-Path $BuiltDir "logo.jpg") (Join-Path $StagePluginDir "logo.jpg")
    Copy-Item -Force (Join-Path $BuiltDir "Nop.Plugin.Payments.Paymos.dll") (Join-Path $StagePluginDir "Nop.Plugin.Payments.Paymos.dll")
    Copy-Item -Force (Join-Path $BuiltDir "Paymos.Nop.Core.dll") (Join-Path $StagePluginDir "Paymos.Nop.Core.dll")
    $depsFile = Join-Path $BuiltDir "Nop.Plugin.Payments.Paymos.deps.json"
    if (Test-Path $depsFile) {
        Copy-Item -Force $depsFile (Join-Path $StagePluginDir "Nop.Plugin.Payments.Paymos.deps.json")
    }
    Copy-Item -Recurse -Force (Join-Path $BuiltDir "Views\*") (Join-Path $StagePluginDir "Views")

    $outParent = Split-Path -Parent $OutputZip
    if (-not [string]::IsNullOrWhiteSpace($outParent)) {
        New-Item -ItemType Directory -Force -Path $outParent | Out-Null
    }
    if (Test-Path $OutputZip) { Remove-Item -Force $OutputZip }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $zip = [System.IO.Compression.ZipFile]::Open($OutputZip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = Get-ChildItem -Path $StageDir -Recurse -File | Sort-Object FullName
        foreach ($file in $files) {
            $rel = $file.FullName.Substring($StageDir.Length).TrimStart('\', '/').Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $file.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally {
        $zip.Dispose()
    }

    $verify = [System.IO.Compression.ZipFile]::OpenRead($OutputZip)
    try {
        $entries = $verify.Entries | ForEach-Object { $_.FullName }
        $required = @(
            "uploadedItems.json",
            "4.80/Payments.Paymos/plugin.json",
            "4.80/Payments.Paymos/Nop.Plugin.Payments.Paymos.dll",
            "4.80/Payments.Paymos/Paymos.Nop.Core.dll",
            "4.80/Payments.Paymos/logo.jpg",
            "4.80/Payments.Paymos/Views/Configure.cshtml",
            "4.80/Payments.Paymos/Views/PaymentInfo.cshtml",
            "4.80/Payments.Paymos/Views/_ViewImports.cshtml"
        )
        foreach ($req in $required) {
            if ($entries -notcontains $req) {
                throw "Marketplace ZIP missing required entry: $req"
            }
        }
        foreach ($entry in $entries) {
            if ($entry.StartsWith("4.80/Payments.Paymos/Nop.Web", [StringComparison]::OrdinalIgnoreCase) -or $entry.Contains("/refs/") -or $entry.EndsWith(".pdb", [StringComparison]::OrdinalIgnoreCase)) {
                throw "Marketplace ZIP contains unwanted host/debug file: $entry"
            }
        }
        $sizeBytes = (Get-Item $OutputZip).Length
        Write-Host "Verified marketplace ZIP: $OutputZip ($($entries.Count) entries, $sizeBytes bytes)"
        $entries | Sort-Object | ForEach-Object { Write-Host "  $_" }
    } finally {
        $verify.Dispose()
    }
} finally {
    if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir }
}
