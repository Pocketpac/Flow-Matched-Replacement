param(
    [Parameter(Mandatory = $true)]
    [string]$GamePath
)
$ErrorActionPreference = 'Stop'
$game = (Resolve-Path -LiteralPath $GamePath).Path
$managed = Join-Path $game 'MineMogul_Data\Managed'
$bepinex = Join-Path $game 'BepInEx\core'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$assemblies = @(
    'Assembly-CSharp.dll', 'MineMogul.Box3D.dll', 'UnityEngine.dll',
    'UnityEngine.CoreModule.dll', 'UnityEngine.PhysicsModule.dll',
    'Unity.InputSystem.dll', 'netstandard.dll'
)
$references = @($assemblies | ForEach-Object { Join-Path $managed $_ })
$references += Join-Path $bepinex 'BepInEx.dll'
$references += Join-Path $bepinex '0Harmony.dll'
foreach ($reference in $references) {
    if (!(Test-Path -LiteralPath $reference)) { throw "Required assembly missing: $reference" }
}
$output = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'build')
$dll = Join-Path $output.FullName 'FlowMatchedReplacement.dll'
& $compiler /nologo /target:library "/out:$dll" ($references | ForEach-Object { "/r:$_" }) (Join-Path $PSScriptRoot 'FlowMatchedReplacement.cs')
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }
