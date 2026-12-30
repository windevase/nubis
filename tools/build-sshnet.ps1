# SSH.NET 포크 패키지 다시 만들기
#
# Nubis 는 SSH.NET 에 패치 하나(third_party\SSH.NET\nubis-sftp-exec.patch)를 얹어 쓴다.
#   SftpClient.SftpServerCommand — "sftp" 서브시스템 대신 명령(sudo sftp-server 등)을 실행해 SFTP 를 연다.
#   sudo su - 로 root 가 된 터미널을 SFTP 패널이 root 권한으로 따라가는 데 쓴다.
# 결과 패키지(third_party\SSH.NET\packages\*.nupkg)는 저장소에 들어 있고 nuget.config 가 그 폴더를 원본으로 쓴다.
# SSH.NET 을 올릴 때: -Tag 와 -Version 을 바꿔 실행 → 패치가 안 맞으면 고친 뒤 패치 파일을 다시 뽑는다
#   (git -C <작업 폴더> diff --output=<저장소>\third_party\SSH.NET\nubis-sftp-exec.patch -- . ':!version.json')
#   · --output 은 절대 경로로 — git -C 아래에선 상대 경로가 작업 폴더 기준이 된다. PowerShell 의 > 는 UTF-16 으로 써서 안 된다
#   · version.json 은 빼야 한다 — 아래에서 스크립트가 버전을 써 넣어 diff 에 섞이고, 태그마다 원래 값이 달라 패치가 안 맞게 된다
#   → Nubis.csproj 의 버전 변경.
# -ExpectedSha: 업스트림 태그가 가리키는 커밋 — 태그가 재푸시됐으면 중단한다. -Tag 를 올릴 때 함께 바꾼다
#   (git ls-remote https://github.com/sshnet/SSH.NET "refs/tags/<태그>*" — 주석 태그면 ^{} 줄의 값)
param(
    [string]$Tag = '2026.0.1',
    [string]$ExpectedSha = 'eaa52dba9555ca1ce57972557277c46733987dc5',   # 2026.0.1 태그의 커밋
    # 업스트림 태그보다 높아야 한다 — '2026.0.1-nubis' 처럼 쓰면 NuGet 이 2026.0.1 보다 낮은 버전으로 보고
    # 그 버전에서 고친 취약점(GHSA-fpgr-j7rx-jw2p · GHSA-h4g8-5qcx-7ccw, < 2026.0.1) 경고를 낸다
    [string]$Version = '2026.0.1.1-nubis'
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?(-[0-9A-Za-z.-]+)?$') { throw "버전 형식이 올바르지 않습니다: $Version" }
if ($Tag -notmatch '^[0-9A-Za-z][0-9A-Za-z._-]*$' -or $Tag -match '\.\.') { throw "태그 형식이 올바르지 않습니다: $Tag" }
if ($ExpectedSha -notmatch '^[0-9a-fA-F]{40}$') { throw "SHA 형식이 올바르지 않습니다: $ExpectedSha" }
$root = Split-Path -Parent $PSScriptRoot
$patch = Join-Path $root 'third_party\SSH.NET\nubis-sftp-exec.patch'
$outDir = Join-Path $root 'third_party\SSH.NET\packages'
$work = Join-Path ([IO.Path]::GetTempPath()) "nubis-sshnet-$Tag-$([guid]::NewGuid().ToString('N'))"

$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' } else { $env:DOTNET_ROOT = Split-Path $dotnet }

if (Test-Path -LiteralPath $work) { throw "임시 작업 폴더가 이미 있습니다: $work" }
try {
    # 테스트 폴더에 긴 경로가 있어 core.longpaths 없이는 체크아웃이 실패한다
    git -c core.longpaths=true clone --quiet --depth 1 --branch $Tag https://github.com/sshnet/SSH.NET.git $work
    if ($LASTEXITCODE) { throw "SSH.NET $Tag 를 받지 못했습니다." }
    $actual = (git -C $work rev-parse 'HEAD^{commit}').Trim()
    if ($actual -ne $ExpectedSha.ToLowerInvariant()) { throw "SSH.NET $Tag 커밋이 기대와 다릅니다. 기대 $ExpectedSha · 실제 $actual" }
    git -C $work apply --whitespace=nowarn $patch
    if ($LASTEXITCODE) { throw '패치가 맞지 않습니다. 작업 폴더에서 직접 고친 뒤 패치 파일을 다시 뽑으세요.' }

    # 버전: version.json 에 포크 버전을 넣고, 얕은 클론이라 NBGV 의 git 높이 계산은 끈다
    $vj = Join-Path $work 'version.json'
    $json = [regex]::Replace([IO.File]::ReadAllText($vj), '"version":\s*"[^"]+"', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) '"version": "' + $Version + '"' })
    # 패키지 버전도 네 자리까지 (기본은 세 자리라 2026.0.0.1 의 마지막 자리가 빠진다)
    $json = $json -replace '"semVer":\s*2\.0', '"semVer": 2.0, "precision": "revision"'
    [IO.File]::WriteAllText($vj, $json)
    $env:NBGV_GitEngine = 'Disabled'

    & $dotnet pack (Join-Path $work 'src\Renci.SshNet\Renci.SshNet.csproj') -c Release -o (Join-Path $work 'out') `
        -p:TargetFrameworks=net10.0 -p:EnablePackageValidation=false -p:IncludeSymbols=false -p:PublicRelease=true
    if ($LASTEXITCODE) { throw 'SSH.NET 빌드 실패' }

    New-Item -ItemType Directory -Force $outDir | Out-Null
    Copy-Item (Join-Path $work "out\SSH.NET.$Version.nupkg") $outDir -Force
    Write-Host "만듦: $outDir\SSH.NET.$Version.nupkg"
    # 같은 버전으로 다시 만들었으면 NuGet 캐시의 예전 것을 지워야 반영된다
    Write-Host "같은 버전을 다시 만든 경우: Remove-Item -Recurse `"$env:USERPROFILE\.nuget\packages\ssh.net\$($Version.ToLower())`""
} finally {
    if ((Test-Path -LiteralPath $work) -and -not ((Get-Item -LiteralPath $work -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
