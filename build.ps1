param(
    [string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II",
    [string]$HarmonyPackageDirectory
)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data\Managed'
$output = Join-Path $PSScriptRoot 'dist\CenterlineGuard'
$expectedHarmonyHash = '0DE0118C8F1D4408DE389CA33B46D2FF7778F3A8541B430CAE729EC913D899C7'
$assemblies = 'mscorlib', 'System', 'System.Core', 'netstandard', 'Game', 'Unity.Entities',
    'Unity.Collections', 'Unity.Mathematics', 'UnityEngine.CoreModule', 'Unity.Burst',
    'Colossal.Core', 'Colossal.Collections', 'Colossal.IO.AssetDatabase', 'Colossal.Localization',
    'Colossal.Mathematics', 'Colossal.UI.Binding'
if ($HarmonyPackageDirectory) {
    $package = (Resolve-Path -LiteralPath $HarmonyPackageDirectory).Path
    $harmony = Join-Path $package 'lib/net48/0Harmony.dll'
    $license = Join-Path $package 'LICENSE'
} else {
    $cache = Join-Path $env:USERPROFILE 'AppData/LocalLow/Colossal Order/Cities Skylines II/.cache/Mods/pdx_mods'
    if (Test-Path -LiteralPath $cache -PathType Container) {
        $cachedLicense = Get-ChildItem -LiteralPath $cache -Filter '0Harmony-LICENSE.txt' -Recurse -File |
            Where-Object {
                $candidate = Join-Path $_.DirectoryName '0Harmony.dll'
                (Test-Path -LiteralPath $candidate -PathType Leaf) -and
                    (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash -eq $expectedHarmonyHash
            } | Select-Object -First 1
        if ($cachedLicense) {
            $harmony = Join-Path $cachedLicense.DirectoryName '0Harmony.dll'
            $license = $cachedLicense.FullName
        }
    }
}
if (!$harmony -or !(Test-Path -LiteralPath $harmony -PathType Leaf) -or
    !$license -or !(Test-Path -LiteralPath $license -PathType Leaf)) {
    throw 'Pass -HarmonyPackageDirectory with the extracted official Lib.Harmony 2.2.2 NuGet package.'
}
if ((Get-FileHash -LiteralPath $harmony -Algorithm SHA256).Hash -ne $expectedHarmonyHash) {
    throw 'Expected the .NET Framework 4.8 DLL from the official Lib.Harmony 2.2.2 package.'
}
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$references = [Microsoft.CodeAnalysis.MetadataReference[]] @(
    foreach ($name in $assemblies) {
        [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile((Join-Path $managed "$name.dll"))
    }
    [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($harmony)
)
$sources = [Microsoft.CodeAnalysis.SyntaxTree[]] @(foreach ($file in (Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Sort-Object Name)) {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName), $null, $file.Name)
})
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$build = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('CenterlineGuard', $sources, $references,
    $options.WithDeterministic($true).WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release))
$stream = [IO.MemoryStream]::new()
try {
    $result = $build.Emit($stream)
    if (!$result.Success) { throw ($result.Diagnostics -join [Environment]::NewLine) }
    $null = New-Item -ItemType Directory -Path $output -Force
    $dll = Join-Path $output 'CenterlineGuard.dll'
    [IO.File]::WriteAllBytes($dll, $stream.ToArray())
    Copy-Item -LiteralPath $harmony -Destination $output -Force
    Copy-Item -LiteralPath $license -Destination (Join-Path $output '0Harmony-LICENSE.txt') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') -Destination $output -Force
    Write-Output $dll
} finally { $stream.Dispose() }
