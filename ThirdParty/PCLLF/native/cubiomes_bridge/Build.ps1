# SPDX-License-Identifier: MPL-2.0
param([string]$Zig = "zig")
$ErrorActionPreference = 'Stop'
# Cubitect/cubiomes PR 166, includes the experimental 26.2 parameter tree.
$revision = '53b86c8bee85806347d3051b2f43d7ca206f7aba'
$work = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../artifacts/world-preview'))
New-Item -ItemType Directory -Force $work | Out-Null
$archive = Join-Path $work "cubiomes-$revision.zip"
if (!(Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest "https://codeload.github.com/Cubitect/cubiomes/zip/$revision" -OutFile $archive
}
if ((Get-FileHash $archive).Hash -ne '3AE650D62AFE053BA01660865672C9A7C686AC657B94D8879B71F578DCAEF5FA') { throw 'Unexpected source archive.' }
Expand-Archive -LiteralPath $archive -DestinationPath $work -Force
$src = Join-Path $work "cubiomes-$revision"
# PR 162 provides the expanded pale garden distribution between Winter Drop and 26.2.
$table = Join-Path $work 'btree215.h'
if (!(Test-Path -LiteralPath $table)) {
    Invoke-WebRequest 'https://raw.githubusercontent.com/Cubitect/cubiomes/ca9fcb4e2b4f29a88b15a19fe1f00a73bf503ec2/tables/btree215.h' -OutFile $table
}
if ((Get-FileHash $table).Hash -ne 'AED417D0243003ED4FF470DE77FA3CBDD3288F2D935B268800DEE4593B24AF96') { throw 'Unexpected 1.21.5 parameter table.' }
Copy-Item -LiteralPath $table -Destination (Join-Path $src 'tables/btree215.h') -Force
$versions = Join-Path $src 'biomes.h'
[IO.File]::WriteAllText($versions,[IO.File]::ReadAllText($versions).Replace('    MC_26_1,', "    MC_1_21_5,`n    MC_26_1,"))
$noise = Join-Path $src 'biomenoise.c'
$code = [IO.File]::ReadAllText($noise)
$code = $code.Replace('#include "tables/btree262.h"', "#include `"tables/btree215.h`"`n#include `"tables/btree262.h`"")
$code = $code.Replace('    static const BiomeTree btree262 = {', @'
    static const BiomeTree btree215 = {
        btree215_steps, &btree215_param[0][0], btree215_nodes, btree215_order,
        sizeof(btree215_nodes) / sizeof(uint64_t)
    };
    static const BiomeTree btree262 = {
'@)
$code = $code.Replace('else if (mc >= MC_1_21_WD)', "else if (mc >= MC_1_21_5)`n        bt = &btree215;`n    else if (mc >= MC_1_21_WD)")
if (!$code.Contains('bt = &btree215;')) { throw 'Missing 1.21.5 dispatch.' }
[IO.File]::WriteAllText($noise,$code)
$output = Join-Path $work 'cubiomes_pcl.dll'
$files = 'noise','biomes','layers','biomenoise','generator','finders','util','quadbase' | ForEach-Object { Join-Path $src "$_.c" }
# Zig 0.14.1, x64 Windows, no redistributable DLLs needed.
& $Zig cc -target x86_64-windows-gnu -shared -O2 -fwrapv -ffp-contract=off -s -I $src "$PSScriptRoot/cubiomes_pcl_bridge.c" @files -o $output
if ($LASTEXITCODE) { throw "Native compiler failed ($LASTEXITCODE)" }
Copy-Item -LiteralPath $output -Destination (Join-Path $PSScriptRoot 'cubiomes_pcl.dll.bin') -Force
Get-FileHash $output | Format-List Hash
