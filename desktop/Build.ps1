param([switch]$Offline, [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$runtime = Join-Path $repo '.runtime'
$dotnet = Join-Path $runtime 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
$env:DOTNET_CLI_HOME = Join-Path $runtime 'dotnet-home'
$env:NUGET_PACKAGES = Join-Path $runtime 'nuget'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$output = if ($OutputDirectory) { $OutputDirectory } else { Join-Path $PSScriptRoot 'bin\app' }
$publish = @('publish', (Join-Path $PSScriptRoot 'LyricsStudio.csproj'), '-c', 'Release', '--self-contained', '-o', $output)
if ($Offline) { $publish += '--no-restore' }
& $dotnet @publish
if ($LASTEXITCODE -ne 0) { throw "WinUI build failed ($LASTEXITCODE)." }

if (-not $OutputDirectory) {
    $compiler = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $launcher = Join-Path $repo 'Lyrics Studio.exe'
    $icon = Join-Path $PSScriptRoot 'Assets\LyricsStudio.ico'
    $source = Join-Path $repo 'packaging\LyricsStudioLauncher.cs'
    & $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /reference:System.Windows.Forms.dll "/win32icon:$icon" "/out:$launcher" $source
    if ($LASTEXITCODE -ne 0) { throw "Launcher build failed ($LASTEXITCODE)." }
}
