# 릴리스 첨부 정리 (build.yml 의 release 잡에서 호출)
#
# 이전 릴리스는 지우지 않는다 — 릴리스 설명이 이 저장소의 변경 기록이다. 첨부 파일(zip · SHA256SUMS)만 지워
# 예전 버전을 받아 쓰지 않게 하고, 설명 맨 위에 최신 릴리스 안내를 한 번 넣는다 (체크섬 · VirusTotal 링크는 해시 주소라 그대로 열린다)
#
# 정리 대상은 -CurrentTag 보다 **낮은** v1.2.3 버전뿐이다. 예전 태그의 release 잡을 다시 돌리거나(Re-run failed jobs)
# 태그 두 개를 잇달아 올려 낮은 쪽이 늦게 끝나도 더 새 릴리스의 파일은 지우지 않는다.
# -CurrentTag 가 가장 높은 버전이 아니면 아무것도 하지 않는다. v1.2.3 형식이 아닌 태그는 건드리지 않는다.
# -IsLatest: 정리 대신 -CurrentTag 가 가장 높은 버전인지만 true/false 로 출력한다 (릴리스 스텝의 make_latest 용)
param(
    [Parameter(Mandatory)][string]$CurrentTag,
    [string]$Repository = $env:GITHUB_REPOSITORY,
    [switch]$IsLatest
)
$ErrorActionPreference = 'Stop'

function ConvertTo-TagVersion([string]$tag) {
    if ($tag -match '^v(\d+)\.(\d+)\.(\d+)$') { return [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])" }
    return $null
}

$current = ConvertTo-TagVersion $CurrentTag
if (-not $current) { throw "태그 이름이 v1.2.3 형식이 아닙니다: $CurrentTag" }

$rawTags = gh release list --limit 1000 --exclude-drafts --exclude-pre-releases --json tagName --jq '.[].tagName'
if ($LASTEXITCODE -ne 0) { throw 'gh release list 실패' }
$others = @($rawTags | Where-Object { $_ -and $_ -ne $CurrentTag } | Where-Object { ConvertTo-TagVersion $_ })
$higher = @($others | Where-Object { (ConvertTo-TagVersion $_) -gt $current })
$isHighest = $higher.Count -eq 0

if ($IsLatest) { $isHighest.ToString().ToLowerInvariant(); return }
if (-not $isHighest) {
    "정리 건너뜀: $CurrentTag 보다 높은 릴리스가 있습니다 ($($higher -join ', '))"
    return
}

$note = "> ⬇️ Downloads are on the [latest release](https://github.com/$Repository/releases/latest). · 다운로드 파일은 [최신 릴리스](https://github.com/$Repository/releases/latest)에 있습니다."
foreach ($t in @($others | Where-Object { (ConvertTo-TagVersion $_) -lt $current })) {
    $assets = gh release view $t --json assets --jq '.assets[].name'
    if ($LASTEXITCODE -ne 0) { throw "gh release view assets 실패: $t" }
    foreach ($a in $assets) {
        if ($a) {
            gh release delete-asset $t $a --yes
            if ($LASTEXITCODE -ne 0) { throw "gh release delete-asset 실패: $t / $a" }
            "첨부 삭제: $t / $a"
        }
    }
    $rawBody = gh release view $t --json body --jq .body
    if ($LASTEXITCODE -ne 0) { throw "gh release view body 실패: $t" }
    $body = $rawBody -join "`n"
    if ($body -notmatch 'releases/latest\)') {
        ($note + "`n`n" + $body) | Set-Content -Encoding utf8 old-notes.md
        gh release edit $t --notes-file old-notes.md
        if ($LASTEXITCODE -ne 0) { throw "gh release edit 실패: $t" }
        "안내 추가: $t"
    }
}
