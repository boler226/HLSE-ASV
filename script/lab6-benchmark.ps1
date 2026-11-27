#Requires -Version 7.0
param(
    [int[]] $Rates = @(100, 500, 900, 1500, 2200),
    [ValidateRange(5, 300)] [int] $Seconds = 15,
    [ValidateRange(1, 1000)] [int] $Vus = 200,
    [ValidateRange(1, 10000)] [int] $SeedCount = 1000,
    [ValidateRange(1, 5000)] [int] $P95LimitMs = 250,
    [string] $BaseUrl = 'http://localhost:8080'
)

$ErrorActionPreference = 'Stop'
$composeArgs = @('-f', 'docker-compose.yml', '-f', 'docker-compose.lab6.yml')
$companies = @('companies-service-1', 'companies-service-2', 'companies-service-3')
$originalReplicaMode = $env:LAB6_USE_REPLICA
$results = [Collections.Generic.List[object]]::new()
$resultPath = Join-Path $PSScriptRoot "lab6-results/$(Get-Date -Format 'yyyyMMdd-HHmmss')"
$seedRun = [Guid]::NewGuid().ToString('N').Substring(0, 12)

function Invoke-Compose {
    & docker compose @composeArgs @args
    if ($LASTEXITCODE -ne 0) { throw "Docker Compose exited with code $LASTEXITCODE" }
}

function Wait-Catalog([string] $Source) {
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try {
            $r = Invoke-WebRequest "$BaseUrl/api/Companies/GetAll" -SkipHttpErrorCheck -TimeoutSec 4
            if ($r.StatusCode -eq 200 -and $r.Headers['X-DB-Source'] -contains $Source) { return }
        } catch {
            Write-Verbose $_
        }
        Start-Sleep -Milliseconds 500
    }
    throw "Catalog never returned HTTP 200 from $Source"
}

function Wait-Replay {
    $sqlArgs = @('psql', '-X', '-U', 'postgres', '-d', 'UserService', '-Atc')
    $primaryLsn = Invoke-Compose exec -T postgres @sqlArgs 'SELECT pg_current_wal_lsn()'
    if ($primaryLsn -notmatch '^[0-9A-F]+/[0-9A-F]+$') { throw "Unexpected WAL LSN: $primaryLsn" }
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $replayed = Invoke-Compose exec -T postgres-replica @sqlArgs "SELECT pg_last_wal_replay_lsn() >= '$primaryLsn'::pg_lsn"
        if ($replayed -eq 't') { return }
        Start-Sleep -Milliseconds 500
    }
    throw "Replica did not replay primary WAL through $primaryLsn"
}

function Invoke-Load([string] $Source, [int] $Rate, [int] $Duration, [string[]] $SummaryArgs) {
    Invoke-Compose --profile benchmark run --rm -T --user 0 -v "${resultPath}:/results" `
        -e "LAB6_SOURCE=$Source" -e "LAB6_RATE=$Rate" -e "LAB6_VUS=$Vus" -e "DURATION=${Duration}s" `
        -e "LAB6_SEED_RUN=$seedRun" k6 run --quiet @SummaryArgs /scripts/k6-load.js
}

if (($Rates | Where-Object { $_ -le 0 }) -or ($Rates | Select-Object -Unique).Count -ne $Rates.Count) {
    throw 'Rates must be distinct positive integers'
}
$orderedRates = $Rates | Sort-Object
Push-Location (Split-Path $PSScriptRoot)
try {
    $null = New-Item -Path $resultPath -ItemType Directory -Force
    $env:LAB6_USE_REPLICA = 'false'
    Invoke-Compose --profile replica stop postgres-replica
    Invoke-Compose up -d --no-build nginx
    Invoke-Compose restart nginx
    Wait-Catalog primary

    Invoke-Compose --profile benchmark run --rm -T -e "COUNT=$SeedCount" -e "LAB6_SEED_RUN=$seedRun" k6 run /scripts/k6-seed.js
    $rowCount = (Invoke-RestMethod "$BaseUrl/api/Companies/GetAll").Count
    Write-Host "Catalog contains $rowCount companies. Dataset size is held constant during the comparison."

    foreach ($source in @('primary', 'replica')) {
        if ($source -eq 'replica') {
            $env:LAB6_USE_REPLICA = 'true'
            Invoke-Compose --profile replica up -d --wait postgres-replica
            Wait-Replay
            Invoke-Compose up -d --no-deps --no-build @companies
            Invoke-Compose restart nginx
            Wait-Catalog replica
        }

        Invoke-Load $source 100 8 @('--no-summary')
        foreach ($rate in $orderedRates) {
            $name = "$source-$rate.json"
            Invoke-Load $source $rate $Seconds @('--summary-export', "/results/$name")
            $metrics = (Get-Content -Raw (Join-Path $resultPath $name) | ConvertFrom-Json -AsHashtable).metrics
            $successRps = $metrics.successful_requests.count / $Seconds
            $p95 = $metrics.http_req_duration['p(95)']
            $p99 = $metrics.http_req_duration['p(99)']
            $dropped = [int]$metrics.dropped_iterations.count
            $wrongSource = [int]$metrics.wrong_db_source.passes
            $results.Add([pscustomobject]@{
                Topology = $source
                TargetRps = $rate
                SuccessfulRps = [Math]::Round($successRps, 2)
                P95Ms = [Math]::Round($p95, 2)
                P99Ms = [Math]::Round($p99, 2)
                Dropped = $dropped
                WrongSource = $wrongSource
                WithinLimit = $successRps -ge (0.99 * $rate) -and $dropped -eq 0 -and $wrongSource -eq 0 -and $p95 -le $P95LimitMs
            })
            $results | Export-Csv (Join-Path $resultPath 'comparison.csv') -NoTypeInformation
        }
    }

    $results | Format-Table -AutoSize
    foreach ($topology in @('primary', 'replica')) {
        $exceeded = $results | Where-Object { $_.Topology -eq $topology -and -not $_.WithinLimit } | Select-Object -First 1
        if ($exceeded) { Write-Host "$topology first exceeded the saturation criteria at $($exceeded.TargetRps) target RPS." }
        else { Write-Host "$topology stayed within the criteria through $($orderedRates[-1]) target RPS." }
    }
    Write-Host "Raw k6 summaries and comparison CSV: $resultPath"
} finally {
    $env:LAB6_USE_REPLICA = $originalReplicaMode
    Pop-Location
}
