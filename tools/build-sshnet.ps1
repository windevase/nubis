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
# -Verify: 저장소의 nupkg 를 건드리지 않고 임시 폴더에 다시 만들어 Renci.SshNet.dll 이 커밋된 nupkg 와 같은지 대조한다
#   (CI 의 sshnet-verify 잡이 쓴다 — 다르면 실패). 같은 버전의 다른 내용 nupkg 를 덮어쓰는 것은 -Overwrite 가 있어야 한다:
#   내용이 바뀌면 버전도 올려야 한다 (NuGet 전역 캐시는 같은 버전이면 원본을 다시 읽지 않아 옛 DLL 로 조용히 빌드된다)
param(
    [string]$Tag = '2026.0.1',
    [string]$ExpectedSha = 'eaa52dba9555ca1ce57972557277c46733987dc5',   # 2026.0.1 태그의 커밋
    # 업스트림 태그보다 높아야 한다 — '2026.0.1-nubis' 처럼 쓰면 NuGet 이 2026.0.1 보다 낮은 버전으로 보고
    # 그 버전에서 고친 취약점(GHSA-fpgr-j7rx-jw2p · GHSA-h4g8-5qcx-7ccw, < 2026.0.1) 경고를 낸다
    [string]$Version = '2026.0.1.2-nubis',
    [switch]$Verify,
    [switch]$Overwrite
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?(-[0-9A-Za-z.-]+)?$') { throw "버전 형식이 올바르지 않습니다: $Version" }
$root = Split-Path -Parent $PSScriptRoot
$patch = Join-Path $root 'third_party\SSH.NET\nubis-sftp-exec.patch'
$outDir = Join-Path $root 'third_party\SSH.NET\packages'
$work = Join-Path ([IO.Path]::GetTempPath()) "nubis-sshnet-$Tag"

# nupkg 안의 Renci.SshNet.dll 해시 — zip 의 시간 정보와 무관하게 내용만 비교한다
function Get-NupkgDllHash([string]$nupkg) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName -like 'lib/*/Renci.SshNet.dll' } | Select-Object -First 1
        if (-not $entry) { throw "nupkg 에 Renci.SshNet.dll 이 없습니다: $nupkg" }
        $stream = $entry.Open()
        try { return [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($stream)) } finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
}

$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' } else { $env:DOTNET_ROOT = Split-Path $dotnet }

if (Test-Path $work) { Remove-Item $work -Recurse -Force }
try {
    # 테스트 폴더에 긴 경로가 있어 core.longpaths 없이는 체크아웃이 실패한다
    git -c core.longpaths=true clone --quiet --depth 1 --branch $Tag https://github.com/sshnet/SSH.NET.git $work
    if ($LASTEXITCODE) { throw "SSH.NET $Tag 를 받지 못했습니다." }
    $actual = (git -C $work rev-parse 'HEAD^{commit}').Trim()
    if ($actual -ne $ExpectedSha) { throw "SSH.NET $Tag 커밋이 기대와 다릅니다. 기대 $ExpectedSha · 실제 $actual" }
    git -C $work apply --whitespace=nowarn $patch
    if ($LASTEXITCODE) { throw '패치가 맞지 않습니다. 작업 폴더에서 직접 고친 뒤 패치 파일을 다시 뽑으세요.' }

    # 버전: version.json 에 포크 버전을 넣고, 얕은 클론이라 NBGV 의 git 높이 계산은 끈다
    $vj = Join-Path $work 'version.json'
    $json = [regex]::Replace([IO.File]::ReadAllText($vj), '"version":\s*"[^"]+"', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) '"version": "' + $Version + '"' })
    # 패키지 버전도 네 자리까지 (기본은 세 자리라 2026.0.0.1 의 마지막 자리가 빠진다)
    $json = $json -replace '"semVer":\s*2\.0', '"semVer": 2.0, "precision": "revision"'
    [IO.File]::WriteAllText($vj, $json)
    $env:NBGV_GitEngine = 'Disabled'

    # 결정적 빌드: 작업 폴더(TEMP 아래라 PC 마다 다르다)의 절대 경로가 DLL 에 들어가면 다른 PC·CI 러너에서 해시가 달라진다.
    # PathMap 으로 경로를 고정하고, DebugType=none 으로 PDB 경로·PDB ID 를 없앤다 — 둘 다 있어야 경로가 달라도 해시가 같다.
    # (PDB 가 없어 SSH.NET 스택 추적에 줄 번호가 빠진다. .NET SDK 버전 차이는 별개다)
    & $dotnet pack (Join-Path $work 'src\Renci.SshNet\Renci.SshNet.csproj') -c Release -o (Join-Path $work 'out') `
        -p:TargetFrameworks=net10.0 -p:EnablePackageValidation=false -p:IncludeSymbols=false -p:PublicRelease=true `
        "-p:PathMap=$work=/_/" -p:DebugType=none
    if ($LASTEXITCODE) { throw 'SSH.NET 빌드 실패' }

    $built = Join-Path $work "out\SSH.NET.$Version.nupkg"
    $committed = Join-Path $outDir "SSH.NET.$Version.nupkg"
    if ($Verify) {
        if (-not (Test-Path $committed)) { throw "대조할 nupkg 가 없습니다: $committed" }
        $a = Get-NupkgDllHash $committed
        $b = Get-NupkgDllHash $built
        if ($a -ne $b) { throw "커밋된 nupkg 의 Renci.SshNet.dll 이 패치로 다시 만든 것과 다릅니다.`n  커밋된 것: $a`n  다시 만든 것: $b" }
        Write-Host "일치: $committed (Renci.SshNet.dll SHA256 $a)"
        return
    }
    if ((Test-Path $committed) -and -not $Overwrite -and ((Get-NupkgDllHash $committed) -ne (Get-NupkgDllHash $built))) {
        throw "같은 버전($Version)의 다른 내용 nupkg 가 이미 있습니다. 내용이 바뀌었으면 -Version 을 올리세요 (덮어쓰려면 -Overwrite)."
    }
    New-Item -ItemType Directory -Force $outDir | Out-Null
    Copy-Item $built $outDir -Force
    Write-Host "만듦: $outDir\SSH.NET.$Version.nupkg"
    # 같은 버전으로 다시 만들었으면 NuGet 캐시의 예전 것을 지워야 반영된다
    Write-Host "같은 버전을 다시 만든 경우: Remove-Item -Recurse `"$env:USERPROFILE\.nuget\packages\ssh.net\$($Version.ToLower())`""
} finally {
    if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
}
