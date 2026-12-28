# VirusTotal 검사 결과 확인 (PowerShell 7 이상 — GitHub Actions 의 pwsh)
#   업로드만 하고 끝내지 않고, 분석이 끝날 때까지 기다려 탐지 엔진 수·엔진 이름·진단명을 출력한다.
#   build.yml(릴리스)·vt-scan.yml(수동 재검사)에서 쓴다.
#
#   $env:VT_API_KEY = '...'
#   ./tools/vt-scan.ps1 -Path publish/Nubis.exe, publish/Nubis.dll
#   ./tools/vt-scan.ps1 -Path publish/Nubis.exe -Rescan    # 이미 VT 에 있는 파일도 최신 엔진으로 다시 분석
#
# 무료 공개 API 한도(분당 4회)에 맞춰 호출 사이를 16초 띄운다. 키 값은 출력하지 않는다.
param(
    [Parameter(Mandatory)][string[]]$Path,
    [switch]$Rescan,
    [int]$TimeoutMinutes = 30
)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -lt 7) { throw "PowerShell 7 이상(pwsh)에서 실행하세요." }
if (-not $env:VT_API_KEY) { throw "VT_API_KEY 환경변수가 없습니다." }

$api = "https://www.virustotal.com/api/v3"
$headers = @{ "x-apikey" = $env:VT_API_KEY }
$script:lastCall = [datetime]::MinValue

function Invoke-Vt([string]$Method, [string]$Uri, $Form = $null, [int]$RetriesLeft = 3) {
    # 분당 4회 한도
    $wait = 16 - ((Get-Date) - $script:lastCall).TotalSeconds
    if ($wait -gt 0) { Start-Sleep -Seconds ([math]::Ceiling($wait)) }
    $script:lastCall = Get-Date
    $p = @{ Method = $Method; Uri = $Uri; Headers = $headers; SkipHttpErrorCheck = $true; StatusCodeVariable = "code"; TimeoutSec = 1800 }
    if ($Form) { $p.Form = $Form }
    $r = Invoke-RestMethod @p
    if ($code -eq 429) {
        if ($r.error.code -eq "QuotaExceededError") { throw "VirusTotal 일일/월간 한도 초과: $($r.error.message)" }
        if ($RetriesLeft -le 0) { throw "VirusTotal HTTP 429 재시도 횟수 초과" }
        Write-Host "  API 한도 초과 — 60초 대기 (남은 재시도 $RetriesLeft)"
        Start-Sleep 60
        return Invoke-Vt $Method $Uri $Form ($RetriesLeft - 1)
    }
    [pscustomobject]@{ Code = [int]$code; Body = $r }
}

function Send-File([string]$File, [int]$RetriesLeft = 3) {
    # 32MB 를 넘으면 전용 업로드 주소를 받아서 올린다 (포터블 zip 등)
    $uploadUri = "$api/files"
    if ((Get-Item $File).Length -gt 32MB) {
        $u = Invoke-Vt GET "$api/files/upload_url"
        if ($u.Code -ne 200) { throw "upload_url 실패: HTTP $($u.Code)" }
        $uploadUri = $u.Body.data
    }
    if (([uri]$uploadUri).Scheme -ne 'https') { throw "허용되지 않는 업로드 주소 스킴: $uploadUri" }
    # 업로드는 curl 로 — Invoke-RestMethod -Form 의 multipart(filename* 등)를 대용량 업로드 주소가 HTTP 400 으로 거부했다.
    # API 키는 명령줄에 남지 않게 헤더 파일로 넘긴다
    $wait = 16 - ((Get-Date) - $script:lastCall).TotalSeconds
    if ($wait -gt 0) { Start-Sleep -Seconds ([math]::Ceiling($wait)) }
    $hdr = New-TemporaryFile; $resp = New-TemporaryFile
    try {
        [IO.File]::WriteAllText($hdr, "x-apikey: $($env:VT_API_KEY)")
        $resolved = (Resolve-Path $File).Path
        $script:lastCall = Get-Date
        $code = & curl -sS -o $resp -w "%{http_code}" -H "@$hdr" -F "file=@`"$resolved`"" $uploadUri
        $body = Get-Content $resp -Raw | ConvertFrom-Json -ErrorAction SilentlyContinue
        if ($code -eq "429") {
            if ($body.error.code -eq "QuotaExceededError") { throw "VirusTotal 일일/월간 한도 초과: $($body.error.message)" }
            if ($RetriesLeft -le 0) { throw "VirusTotal 업로드 HTTP 429 재시도 횟수 초과" }
            Write-Host "  업로드 API 한도 초과 — 60초 대기 (남은 재시도 $RetriesLeft)"
            Start-Sleep 60
            return Send-File $File ($RetriesLeft - 1)
        }
        if ($code -ne "200") { throw "업로드 실패: HTTP $code $($body.error.message)" }
        $body.data.id
    } finally { Remove-Item $hdr, $resp -ErrorAction SilentlyContinue }
}

function Wait-Analysis([string]$Id) {
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ((Get-Date) -lt $deadline) {
        $a = Invoke-Vt GET "$api/analyses/$Id"
        if ($a.Code -eq 200 -and $a.Body.data.attributes.status -eq "completed") { return $true }
        Write-Host "  분석 중... ($($a.Body.data.attributes.status))"
        Start-Sleep 30
    }
    Write-Warning "  분석이 $TimeoutMinutes 분 안에 끝나지 않았습니다 — 표에 '미완료' 로 표시합니다 (통계는 이전 분석 결과일 수 있음)."
    return $false
}

$rows = @()
foreach ($file in $Path) {
    $completed = $true   # 이번 실행에서 분석이 끝났는지 (기존 결과를 그대로 쓰는 경우도 완료로 본다)
    if (-not (Test-Path $file)) { Write-Warning "없는 파일: $file"; continue }
    $sha = (Get-FileHash $file -Algorithm SHA256).Hash.ToLower()
    $size = [math]::Round((Get-Item $file).Length / 1MB, 1)
    Write-Host "`n▶ $file ($size MB) $sha"

    $f = Invoke-Vt GET "$api/files/$sha"
    if ($f.Code -eq 404) {
        Write-Host "  VT 에 없음 — 업로드"
        $completed = Wait-Analysis (Send-File $file)
    } elseif ($f.Code -eq 200 -and $Rescan) {
        Write-Host "  VT 에 있음 — 다시 분석 요청"
        $r = Invoke-Vt POST "$api/files/$sha/analyse"
        # 재분석 요청이 거부됐는데 이전 결과를 새 결과처럼 남기지 않는다
        if ($r.Code -ne 200) { throw "재분석 요청 실패: HTTP $($r.Code) $($r.Body.error.message) ($file)" }
        $completed = Wait-Analysis $r.Body.data.id
    } elseif ($f.Code -ne 200) {
        throw "조회 실패: HTTP $($f.Code) $($f.Body.error.message)"
    } else {
        Write-Host "  VT 에 있음 — 기존 결과 사용 (-Rescan 으로 다시 분석)"
    }

    # 분석 직후에는 파일 보고서 반영이 늦을 수 있어 한 번 더 조회
    $f = Invoke-Vt GET "$api/files/$sha"
    if ($f.Code -ne 200) { throw "결과 조회 실패: HTTP $($f.Code) $($f.Body.error.message)" }
    $attr = $f.Body.data.attributes
    $stats = $attr.last_analysis_stats
    if ($null -eq $stats) { throw "분석 통계가 아직 없습니다 ($file)" }
    $hits = @($attr.last_analysis_results.PSObject.Properties.Value |
        Where-Object { $_.category -in "malicious", "suspicious" } |
        Sort-Object engine_name)
    foreach ($h in $hits) { Write-Host ("  ✖ {0,-22} {1,-10} {2}" -f $h.engine_name, $h.category, $h.result) }
    if (-not $hits) { Write-Host "  ✔ 탐지 없음" }

    $rows += [pscustomobject]@{
        File       = $file
        Malicious  = [int]$stats.malicious
        Suspicious = [int]$stats.suspicious
        Status     = if ($completed) { '완료' } else { '미완료' }
        Undetected = [int]$stats.undetected
        Engines    = ($hits | ForEach-Object { "$($_.engine_name): $($_.result)" }) -join "; "
        Link       = "https://www.virustotal.com/gui/file/$sha"
    }
}

# 검사한 파일이 하나도 없으면(경로 오타 · 빌드 산출물 없음) 성공으로 끝내지 않는다
if ($rows.Count -eq 0) { throw "검사한 파일이 없습니다: $($Path -join ', ')" }

Write-Host ""
$rows | Format-Table File, Status, Malicious, Suspicious, Undetected -AutoSize | Out-String | Write-Host

# GitHub Actions 실행 요약에 표로 남긴다
if ($env:GITHUB_STEP_SUMMARY) {
    $md = @("### VirusTotal", "", "| File | Status | Malicious | Suspicious | Undetected | Engines | Report |", "|---|---|---|---|---|---|---|")
    foreach ($r in $rows) {
        $engines = if ($r.Engines) { $r.Engines.Replace('|', '\|') } else { '-' }
        $md += "| ``$($r.File)`` | $($r.Status) | $($r.Malicious) | $($r.Suspicious) | $($r.Undetected) | $engines | [VirusTotal]($($r.Link)) |"
    }
    $md -join "`n" | Add-Content -Encoding utf8 $env:GITHUB_STEP_SUMMARY
}
