# SPDX-License-Identifier: MPL-2.0
# Regenerate the local runtime allow-list from Mojang's version metadata. No client code or mappings are embedded.
param([string]$OutputPath=(Join-Path $PSScriptRoot 'ClientHashes.json'))
$ErrorActionPreference='Stop'
$cache=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../artifacts/world-preview/manifest'))
[IO.Directory]::CreateDirectory($cache) | Out-Null
$manifest=Invoke-RestMethod 'https://piston-meta.mojang.com/mc/game/version_manifest_v2.json' -TimeoutSec 30
$versions=[ordered]@{}
$libraries=[ordered]@{}
foreach($v in $manifest.versions) {
    if($v.type -ne 'release' -or $v.id -notmatch '^(1\.(20|21)(\.\d+)?|26\.\d+(\.\d+)?)$') {continue}
    $file=Join-Path $cache ($v.sha1+'.json')
    if($v.url -notmatch '^https://piston-meta\.mojang\.com/v1/packages/[0-9a-f]{40}/[0-9.]+\.json$'){throw 'Unexpected official version URL'}
    if(!(Test-Path -LiteralPath $file)){Invoke-WebRequest $v.url -OutFile $file -TimeoutSec 30 -MaximumRetryCount 2}
    if((Get-FileHash -LiteralPath $file -Algorithm SHA1).Hash -ne $v.sha1){throw 'Invalid version metadata hash'}
    $json=Get-Content -Raw -LiteralPath $file | ConvertFrom-Json -Depth 32
    $ids=@()
    foreach($lib in $json.libraries){
        $artifact=$lib.downloads.artifact
        if(!$artifact -or $artifact.path -match 'natives-|native-(epoll|kqueue)|-linux-|-osx-' -or !$artifact.path.EndsWith('.jar')){continue}
        if($artifact.path -match '([.][.]|:|;|\s)' -or $artifact.sha1 -notmatch '^[0-9a-f]{40}$'){throw 'Invalid artifact'}
        $p=$artifact.path
        if($libraries.Contains($p) -and $libraries[$p] -ne $artifact.sha1){throw 'Conflicting library hashes'}
        $libraries[$p]=$artifact.sha1
        $ids+=[array]::IndexOf(@($libraries.Keys),$p)
    }
    $versions[$v.id]=[ordered]@{client=$json.downloads.client.sha1;java=$json.javaVersion.majorVersion;mapping=$json.downloads.client_mappings.sha1;libs=$ids}
}
$items=@($libraries.Keys|ForEach-Object {$_+' '+$libraries[$_]})
$catalog=[ordered]@{versions=$versions;libraries=$items}
[IO.File]::WriteAllText([IO.Path]::GetFullPath($OutputPath),($catalog|ConvertTo-Json -Depth 12 -Compress)+"`n",[Text.UTF8Encoding]::new($false))
"Catalog built for $($versions.Count) versions / $($libraries.Count) libraries."
