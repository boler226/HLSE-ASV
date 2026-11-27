#Requires -Version 7.0
param([string] $BaseUrl = 'http://localhost:8080')

$ErrorActionPreference = 'Stop'
$composeArgs = @('-f', 'docker-compose.yml', '-f', 'docker-compose.lab6.yml', '--profile', 'replica')

function Invoke-Compose {
    & docker compose @composeArgs @args
    if ($LASTEXITCODE -ne 0) { throw "Docker Compose exited with code $LASTEXITCODE" }
}

function Invoke-Sql([string] $Service, [string] $Sql) {
    Invoke-Compose exec -T $Service psql -X -U postgres -d UserService -v ON_ERROR_STOP=1 -Atc $Sql
}

function Wait-For([string] $Description, [scriptblock] $Condition) {
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 500
    }
    throw "Timed out waiting for $Description"
}

function Request([string] $Path, [string] $Method = 'GET', [string] $Body) {
    $parameters = @{ Uri = "$BaseUrl$Path"; Method = $Method; SkipHttpErrorCheck = $true; TimeoutSec = 8 }
    if ($Body) { $parameters.Body = $Body; $parameters.ContentType = 'application/json' }
    Invoke-WebRequest @parameters
}

function Assert-Response($Response, [int] $Status, [string] $Source) {
    if ($Response.StatusCode -ne $Status -or ($Source -and ($Response.Headers['X-DB-Source'] -join '') -ne $Source)) {
        throw "Expected HTTP $Status $Source, got HTTP $($Response.StatusCode) $($Response.Headers['X-DB-Source'])"
    }
}

function Assert-DegradedHealth {
    $response = Request '/health'
    Assert-Response $response 200
    if (($response.Content | ConvertFrom-Json).checks.postgres.status -ne 'Degraded') {
        throw 'Expected the PostgreSQL health check to be Degraded'
    }
}

$paused = $false
$stopped = $null
$catalog = '/api/Companies/GetAll'
$sample = @{
    name = 'Lab6 WAL demo'
    email = "lab6-$([Guid]::NewGuid().ToString('N'))@example.com"
    address = 'Kyiv'
} | ConvertTo-Json -Compress

Push-Location (Split-Path $PSScriptRoot)
try {
    Wait-For 'replica catalog' { $r = Request $catalog; $r.StatusCode -eq 200 -and $r.Headers['X-DB-Source'] -contains 'replica' }
    Wait-For 'healthy PostgreSQL nodes' {
        $r = Request '/health'
        $r.StatusCode -eq 200 -and ($r.Content | ConvertFrom-Json).checks.postgres.status -eq 'Healthy'
    }
    $readOnly = Invoke-Sql postgres-replica 'SHOW transaction_read_only'
    if ($readOnly -ne 'on') { throw 'Replica is not read-only' }
    Write-Host "Replica transaction_read_only=$readOnly"

    $paused = $true
    $null = Invoke-Sql postgres-replica 'SELECT pg_wal_replay_pause()'
    Wait-For 'paused WAL replay' { (Invoke-Sql postgres-replica 'SELECT pg_get_wal_replay_pause_state()') -eq 'paused' }
    $created = Request '/api/Companies/Create' POST $sample
    Assert-Response $created 200
    $replicationTimer = [Diagnostics.Stopwatch]::StartNew()
    $id = [guid]($created.Content | ConvertFrom-Json)
    $idPath = "/api/Companies/GetById/$id"
    $stale = Request $catalog
    Assert-Response $stale 200 replica
    if (($stale.Content | ConvertFrom-Json).id -contains "$id") { throw 'Expected a stale replica read' }
    Wait-For 'committed company on primary while replay is paused' {
        $r = Request $idPath
        $r.StatusCode -eq 200 -and $r.Headers['X-DB-Source'] -contains 'primary' -and
            ($r.Content | ConvertFrom-Json).id -eq "$id"
    }
    $replayLsn = Invoke-Sql postgres-replica 'SELECT pg_last_wal_replay_lsn()'
    if ($replayLsn -notmatch '^[0-9A-F]+/[0-9A-F]+$') { throw "Unexpected WAL LSN: $replayLsn" }
    $lagBytes = Invoke-Sql postgres "SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), '$replayLsn')"
    Write-Host "POST 200, catalog 200 replica without $id, GetById 200 primary with $id, WAL gap ${lagBytes} B"

    $null = Invoke-Sql postgres-replica 'SELECT pg_wal_replay_resume()'
    $paused = $false
    Wait-For 'replayed company' {
        $r = Request $catalog
        $r.StatusCode -eq 200 -and $r.Headers['X-DB-Source'] -contains 'replica' -and
            ($r.Content | ConvertFrom-Json).id -contains "$id"
    }
    Write-Host "Replica visible after $($replicationTimer.ElapsedMilliseconds) ms (includes intentional pause and polling)"
    Invoke-Sql postgres 'SELECT application_name, state, sync_state, replay_lsn FROM pg_stat_replication'

    $stopped = 'postgres-replica'
    Invoke-Compose stop $stopped
    Assert-Response (Request $catalog) 200 primary-fallback
    Assert-DegradedHealth
    Write-Host 'Replica stopped: catalog 200 primary-fallback, health 200'
    Invoke-Compose start $stopped
    $stopped = $null
    Wait-For 'restored replica' { $r = Request $catalog; $r.StatusCode -eq 200 -and $r.Headers['X-DB-Source'] -contains 'replica' }

    $stopped = 'postgres'
    Invoke-Compose stop $stopped
    Assert-Response (Request $catalog) 200 replica
    Assert-Response (Request $idPath) 503
    $blockedWrite = Request '/api/Companies/Create' POST $sample
    Assert-Response $blockedWrite 503
    $problemJson = $blockedWrite.Content
    if ($problemJson -is [byte[]]) { $problemJson = [Text.Encoding]::UTF8.GetString($problemJson) }
    if (($problemJson | ConvertFrom-Json).title -ne 'Database writes unavailable') {
        throw "Expected the controlled write error, got: $problemJson"
    }
    Assert-DegradedHealth
    Write-Host 'Primary stopped: catalog 200 replica, GetById and POST 503, health 200'
    Invoke-Compose start $stopped
    $stopped = $null
    Wait-For 'restored primary' {
        $r = Request $idPath
        $r.StatusCode -eq 200 -and $r.Headers['X-DB-Source'] -contains 'primary'
    }
    Assert-Response (Request "/api/Companies/Delete/$id" DELETE) 200
} finally {
    try {
        if ($stopped) { Invoke-Compose start $stopped }
        if ($paused) { $null = Invoke-Sql postgres-replica 'SELECT pg_wal_replay_resume()' }
    } finally {
        Pop-Location
    }
}
