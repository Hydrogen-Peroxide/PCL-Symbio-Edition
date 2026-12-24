# SPDX-License-Identifier: MPL-2.0
param([string]$JdkBin, [string]$OutputPath)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$javac=if($JdkBin){ Join-Path $JdkBin 'javac.exe' }else{ (Get-Command javac -ErrorAction Stop).Source }
$jar=if($JdkBin){ Join-Path $JdkBin 'jar.exe' }else{ (Get-Command jar -ErrorAction Stop).Source }
if(!$OutputPath){$OutputPath=Join-Path $PSScriptRoot 'WorldGenWorker.jar'}
$build=Join-Path $repo ('artifacts/world-preview/java-build/'+[Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($build)|Out-Null
$sources=Get-ChildItem (Join-Path $PSScriptRoot 'src') -File -Filter '*.java' | Sort-Object Name | ForEach-Object FullName
& $javac --release 17 -encoding utf-8 -proc:none -Xlint:all -Werror -d $build @sources
if($LASTEXITCODE){throw 'WorldGenWorker compilation failed'}
& $jar --create --file $OutputPath --no-manifest --date '1980-01-01T00:00:02Z' -C $build .
if($LASTEXITCODE){throw 'WorldGenWorker packaging failed'}
Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256 | Format-List Hash
