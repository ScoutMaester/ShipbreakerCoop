<#
.SYNOPSIS
    Builds ShipbreakerCoop.dll from the source in src/.

.DESCRIPTION
    Uses the C# compiler (Roslyn) that ships with PowerShell 7, so nothing else needs to be installed.
    It compiles against the game's own assemblies and BepInEx 5, which are not included in this
    repository: you need Hardspace: Shipbreaker installed, with BepInEx 5.4.23.5 (x64) in the game folder.

    If assets/Avatar.bin exists it is embedded as the player model (release builds). Without it the mod
    shows other players as simple built-in figures; everything else is the same.

.EXAMPLE
    pwsh ./build.ps1
    pwsh ./build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Hardspace Shipbreaker" -Install
#>
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Hardspace Shipbreaker",
    [string]$BepInExCore = "",
    [string]$Output = "",
    [switch]$Install
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw "Run this with PowerShell 7 or later (pwsh), which includes the C# compiler. Get it from https://aka.ms/powershell"
}
$roslyn = Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'
if (-not (Test-Path $roslyn)) {
    throw "Could not find the C# compiler at $roslyn."
}
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path $roslyn

$managed = Join-Path (Join-Path $GameDir 'Shipbreaker_Data') 'Managed'
if (-not $BepInExCore) { $BepInExCore = Join-Path (Join-Path $GameDir 'BepInEx') 'core' }
if (-not $Output) { $Output = Join-Path (Join-Path $PSScriptRoot 'bin') 'ShipbreakerCoop.dll' }
foreach ($p in @($managed, (Join-Path $BepInExCore 'BepInEx.dll'), (Join-Path $BepInExCore '0Harmony.dll'))) {
    if (-not (Test-Path $p)) {
        throw "Not found: $p. Set -GameDir to your Hardspace: Shipbreaker folder (with BepInEx 5 installed), or -BepInExCore to BepInEx's core folder."
    }
}

# References: the game's assemblies plus BepInEx and HarmonyX.
$refs = [System.Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
$refPaths = @(Get-ChildItem -Path $managed -Filter *.dll | Sort-Object Name | ForEach-Object { $_.FullName })
$refPaths += Join-Path $BepInExCore 'BepInEx.dll'
$refPaths += Join-Path $BepInExCore '0Harmony.dll'
foreach ($p in $refPaths) {
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($p))
}

# Sources, in a fixed order.
$srcDir = Join-Path $PSScriptRoot 'src'
$parse = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::CSharp8)
$trees = [System.Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
$files = Get-ChildItem -Path $srcDir -Recurse -Filter *.cs | Sort-Object { [IO.Path]::GetRelativePath($srcDir, $_.FullName).Replace('\', '/') } -Culture ([cultureinfo]::InvariantCulture)
foreach ($f in $files) {
    $rel = [IO.Path]::GetRelativePath($srcDir, $f.FullName).Replace('\', '/')
    $text = [IO.File]::ReadAllText($f.FullName)
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($text, $parse, "src/$rel", [Text.Encoding]::UTF8, [Threading.CancellationToken]::None))
}

$opts = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$opts = $opts.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithAllowUnsafe($true).WithPlatform([Microsoft.CodeAnalysis.Platform]::AnyCpu).WithDeterministic($true)
$diag = [System.Collections.Generic.Dictionary[string, Microsoft.CodeAnalysis.ReportDiagnostic]]::new()
$diag.Add('CS1701', [Microsoft.CodeAnalysis.ReportDiagnostic]::Suppress)
$diag.Add('CS1702', [Microsoft.CodeAnalysis.ReportDiagnostic]::Suppress)
$opts = $opts.WithSpecificDiagnosticOptions($diag)
# The game's assemblies come from Unity's Mono profile; unify framework references the way the .NET Framework does.
$opts = $opts.WithAssemblyIdentityComparer([Microsoft.CodeAnalysis.DesktopAssemblyIdentityComparer]::Default)

$comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('ShipbreakerCoop', $trees, $refs, $opts)

# Optional embedded player model.
$resources = [System.Collections.Generic.List[Microsoft.CodeAnalysis.ResourceDescription]]::new()
$avatar = Join-Path (Join-Path $PSScriptRoot 'assets') 'Avatar.bin'
if (Test-Path $avatar) {
    $bytes = [IO.File]::ReadAllBytes($avatar)
    $provider = { [IO.MemoryStream]::new($bytes) }.GetNewClosure()
    $resources.Add([Microsoft.CodeAnalysis.ResourceDescription]::new('ShipbreakerCoop.Avatar.bin', [Func[IO.Stream]]$provider, $true))
    Write-Host "Embedding the astronaut model (assets/Avatar.bin, $($bytes.Length) bytes)"
} else {
    Write-Host "assets/Avatar.bin not found: building with the simple player figures."
}

$ms = [IO.MemoryStream]::new()
$result = $comp.Emit($ms, $null, $null, $null, $resources)
$errors = 0
foreach ($d in $result.Diagnostics) {
    if ($d.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error) {
        $errors++
        Write-Host ("error   " + $d.ToString()) -ForegroundColor Red
    }
}
if (-not $result.Success) {
    throw "Build failed with $errors error(s)."
}
New-Item -ItemType Directory -Force -Path (Split-Path $Output) | Out-Null
[IO.File]::WriteAllBytes($Output, $ms.ToArray())
$hash = (Get-FileHash -Algorithm SHA256 $Output).Hash
Write-Host "Built $Output ($($ms.Length) bytes, SHA-256 $hash)"

if ($Install) {
    $pluginDir = Join-Path (Join-Path (Join-Path $GameDir 'BepInEx') 'plugins') 'ShipbreakerCoop'
    New-Item -ItemType Directory -Force -Path $pluginDir | Out-Null
    Copy-Item $Output (Join-Path $pluginDir 'ShipbreakerCoop.dll') -Force
    Write-Host "Installed to $pluginDir"
}
