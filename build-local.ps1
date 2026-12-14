#Requires -Version 5.1
<#
.SYNOPSIS
    本地构建 PCL Symbio Edition，并按 CI 的方式把密钥编译进程序集。

.DESCRIPTION
    与 CI 共用发布脚本。PCL_WRITE_SECRET=1 时，源生成器只编译启动器需要的配置。

    直接在本地执行 dotnet publish 时若没有设置 PCL_WRITE_SECRET，产物中不含任何
    密钥，此时基岩版 GDK（.msixvc）解包会因缺少内容密钥（CIK）而失败。

    本脚本负责：
      1. 设置 PCL_WRITE_SECRET=1；
      2. 校验 PCL_BEDROCK_RELEASE_CIK / PCL_BEDROCK_PREVIEW_CIK（若提供）；
      3. 用与 CI 一致的参数执行 dotnet publish。

    CIK 需要自行提供（仓库 Secrets 中的 BEDROCK_RELEASE_CIK / BEDROCK_PREVIEW_CIK，
    或直接使用 CI 构建出的产物）。缺少 CIK 时脚本仍会构建，但会给出警告。

    可选：PCL_CNB_TOKEN 供 CNB 更新源列举 Release 使用（该接口不开放匿名访问，
    未提供时 CNB 源会因 401 自动回退到 GitHub）。本地构建若希望包含它，
    在 local-secrets.ps1 中添加 $env:PCL_CNB_TOKEN = '<令牌>'。

.PARAMETER Configuration
    Release（默认）、Beta 或 Debug。

.PARAMETER Platform
    x64（默认）或 ARM64。

.PARAMETER OutputDir
    输出目录，默认为仓库根目录下的 releases/latest。

.PARAMETER RequireBedrockCik
    缺少 CIK 时直接报错退出，而不是仅警告。

.PARAMETER Force
    构建前清理两个项目的 obj/bin。常规密钥变更会自动触发重新编译。

.EXAMPLE
    $env:PCL_BEDROCK_RELEASE_CIK = '<96 位十六进制字符串>'
    ./build-local.ps1

.EXAMPLE
    ./build-local.ps1 -Configuration Debug -OutputDir ./artifact-debug -Force
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Beta', 'Debug')]
    [string]$Configuration = 'Release',

    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',

    [string]$OutputDir = './releases/latest',

    [switch]$RequireBedrockCik,

    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root

function Test-CikValue {
    param([string]$Name, [string]$Value)

    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    if ($Value.Length -lt 96 -or $Value.Length % 2 -ne 0 -or $Value -notmatch '^[0-9a-fA-F]+$') {
        throw "环境变量 $Name 不是合法的 CIK：需要至少 96 位（48 字节）的十六进制字符串，当前长度 $($Value.Length)。"
    }
    return $true
}

# 可选的本地密钥文件（已在 .gitignore 中忽略），内容形如：
#   $env:PCL_BEDROCK_RELEASE_CIK = '<96 位十六进制>'
#   $env:PCL_BEDROCK_PREVIEW_CIK = '<96 位十六进制>'

$cikNames = @('PCL_BEDROCK_RELEASE_CIK', 'PCL_BEDROCK_PREVIEW_CIK')

# 本地密钥文件（未入库）：存在时自动加载，避免每次构建都手动设置环境变量。
# 不直接 dot-source：部分机器的执行策略禁止运行 .ps1，会让密钥被静默跳过（构建照常成功但产物没有密钥）。
$localSecrets = Join-Path $root 'local-secrets.ps1'
if (Test-Path $localSecrets) {
    $secretContent = Get-Content $localSecrets -Raw
    foreach ($match in [regex]::Matches($secretContent, '\$env:(PCL_[A-Za-z0-9_]+)\s*=\s*([''"])([^''"]+)\2')) {
        if ($match.Groups[1].Value -eq 'PCL_GITHUB_TOKEN') { continue }
        Set-Item -Path ("env:" + $match.Groups[1].Value) -Value $match.Groups[3].Value
    }
}

$missingCik = @()
foreach ($name in $cikNames) {
    if (-not (Test-CikValue -Name $name -Value ([Environment]::GetEnvironmentVariable($name)))) {
        $missingCik += $name
    }
}

if ($missingCik.Count -gt 0) {
    $message = @"
未设置 $($missingCik -join '、')，构建产物将无法解包基岩版 GDK 安装包（.msixvc）。
请在 local-secrets.ps1 中填写（该文件已在 .gitignore 中，不会入库），或使用 CI 构建出的 artifact。
"@
    if ($RequireBedrockCik) { throw $message }
    Write-Warning $message
}

# 与 CI 保持一致：写入当前提交 SHA（缺失时留空）
if ([string]::IsNullOrWhiteSpace($env:PCL_GITHUB_SHA)) {
    $git = Get-Command git -ErrorAction SilentlyContinue
    if ($null -ne $git) {
        $sha = & $git.Source rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($sha)) {
            $env:PCL_GITHUB_SHA = $sha.Trim()
        }
    }
}

$dotnetPath = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if ([string]::IsNullOrWhiteSpace($dotnetPath)) {
    $fallback = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (-not (Test-Path $fallback)) { throw '未找到 dotnet，请先安装 .NET 10 SDK 或将其加入 PATH。' }
    $dotnetPath = $fallback
}

if ($Force) {
    foreach ($project in @('PCL.Core', 'Plain Craft Launcher 2')) {
        foreach ($dir in @('obj', 'bin')) {
            $path = Join-Path $root "$project\$dir"
            if (Test-Path $path) {
                Write-Host "清理 $project\$dir"
                Remove-Item $path -Recurse -Force
            }
        }
    }
}

$outPath = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $root $OutputDir }

Write-Host "构建配置：$Configuration / $Platform"
Write-Host "输出目录：$outPath"
if ($missingCik.Count -gt 0) { Write-Host "缺少密钥：$($missingCik -join '、')" }
& (Join-Path $root 'scripts/publish-launcher.ps1') -PublishDir $outPath -Configuration $Configuration -Platform $Platform -Dotnet $dotnetPath
$builtExe = Join-Path $outPath 'Plain Craft Launcher 2.exe'

Write-Host "构建完成：$outPath"

# 固定输出一个容易找到的最新版本入口。保留 dotnet publish 生成的原始文件，
# 仅额外复制一个稳定文件名，方便脚本、快捷方式和手动测试直接引用。
$latestExe = Join-Path $outPath ("PCL-Symbio-Edition-latest-{0}.exe" -f $Platform.ToLowerInvariant())
if (Test-Path $builtExe) {
    Copy-Item -LiteralPath $builtExe -Destination $latestExe -Force
    $hash = (Get-FileHash -LiteralPath $latestExe -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath ("$latestExe.sha256") -Value ("{0} *{1}" -f $hash, (Split-Path $latestExe -Leaf)) -Encoding ascii
    Write-Host "最新 EXE：$latestExe"
}
