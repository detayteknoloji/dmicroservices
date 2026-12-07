param(
    [switch]$NoBuild,
    [string[]]$Group = @('main', 'guard', 'raw', 'stop', 'restart'),
    [string]$Scenarios
)
$ErrorActionPreference = 'Stop'
$projectFile = Join-Path $PSScriptRoot 'DMicroservices.RabbitMq.Integration.csproj'
$composeFile = Join-Path $PSScriptRoot 'Fixture/compose.yml'
$probeDirectory = Join-Path $PSScriptRoot 'bin/Release/net5.0'
$probeDll = 'DMicroservices.RabbitMq.Integration.dll'
$groupScenarios = @{ main = 'S1,S2,S3,S4,S7'; guard = 'S6'; raw = 'S2R'; stop = 'S8,S8R,S9,S10,S11'; restart = 'S5' }

# -Scenarios verilirse gruplar yerine yalnizca o senaryolar kosar (ornek: -Scenarios S7). S5 icin -Group restart kullanin.
if ($Scenarios) {
    $groupScenarios = @{ custom = $Scenarios }
    $Group = @('custom')
}

# "-File" ile cagrildiginda "-Group main,raw" tek metin olarak gelir.
$Group = @($Group | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
foreach ($groupName in $Group) {
    if (-not $groupScenarios.ContainsKey($groupName)) { throw "Unknown group: $groupName. Use main, guard, raw, stop or restart." }
}

if (-not $NoBuild) {
    & dotnet build $projectFile --no-restore -c Release -m:1 -nr:false -p:GeneratePackageOnBuild=false
    if ($LASTEXITCODE -ne 0) { throw 'RabbitMQ integration build failed.' }
}
if (-not (Test-Path -LiteralPath (Join-Path $probeDirectory $probeDll))) {
    throw 'Build the RabbitMQ integration project before using -NoBuild.'
}

$fixtureProject = 'dmicro-rabbit-it-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$network = $fixtureProject + '_default'
$probeMount = $probeDirectory + ':/app:ro'
$rabbitUri = 'amqp://it-rabbit:it-rabbit@rabbit:5672/'
$exitCodes = [ordered]@{}

# Broker'in "Server startup complete" satirini istenen sayida yazmasini bekler (yeniden baslatmadan sonra 2).
function Wait-Broker([int]$startCount) {
    for ($i = 0; $i -lt 90; $i++) {
        $ready = @(& docker compose -p $fixtureProject -f $composeFile logs rabbit | Select-String -SimpleMatch 'Server startup complete').Count
        if ($ready -ge $startCount) { return }
        Start-Sleep -Seconds 2
    }
    throw 'RabbitMQ fixture did not become ready.'
}

function Get-ProbeArguments([string]$containerName, [string]$groupName) {
    return @('--pull', 'never', '--name', $containerName, '--hostname', ('it-' + $groupName), '--network', $network,
        '-v', $probeMount, '-w', '/app', '--memory', '512m',
        '--env', 'RABBITMQ_TEST_ENABLE=1', '--env', ('RABBITMQ_URI=' + $rabbitUri), '--env', ('SCENARIOS=' + $groupScenarios[$groupName]),
        'mcr.microsoft.com/dotnet/aspnet:5.0', 'dotnet', $probeDll)
}

try {
    & docker compose -p $fixtureProject -f $composeFile up -d --pull never
    if ($LASTEXITCODE -ne 0) { throw 'Disposable RabbitMQ fixture failed to start.' }
    Wait-Broker 1
    Start-Sleep -Seconds 3
    $brokerStarts = 1

    foreach ($groupName in $Group) {
        $containerName = $fixtureProject + '-' + $groupName
        $probeArguments = Get-ProbeArguments $containerName $groupName
        Write-Host ('===== ' + $groupName + ' [' + $groupScenarios[$groupName] + '] =====')

        if ($groupName -ne 'restart') {
            & docker run --rm @probeArguments
            $exitCodes[$groupName] = $LASTEXITCODE
            continue
        }

        # S5: uygulama hazir oldugunu yazinca broker 30 sn durdurulur ve yeniden baslatilir.
        & docker run -d @probeArguments | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Restart scenario container failed to start.' }
        $restarted = $false
        for ($i = 0; $i -lt 300; $i++) {
            if (-not $restarted -and (@(& docker logs $containerName | Select-String -SimpleMatch 'IT-PHASE broker-restart READY').Count -gt 0)) {
                Start-Sleep -Seconds 6
                Write-Host 'Stopping the RabbitMQ fixture for 30 seconds.'
                & docker compose -p $fixtureProject -f $composeFile stop rabbit
                Start-Sleep -Seconds 30
                Write-Host 'Starting the RabbitMQ fixture again.'
                & docker compose -p $fixtureProject -f $composeFile start rabbit
                $brokerStarts++
                Wait-Broker $brokerStarts
                $restarted = $true
            }
            if ((& docker inspect -f '{{.State.Running}}' $containerName) -ne 'true') { break }
            Start-Sleep -Seconds 2
        }
        if ((& docker inspect -f '{{.State.Running}}' $containerName) -eq 'true') {
            & docker logs $containerName
            throw 'Restart scenario did not finish in time.'
        }
        $exitCodes[$groupName] = [int](& docker inspect -f '{{.State.ExitCode}}' $containerName)
        & docker logs $containerName
    }
}
finally {
    $ErrorActionPreference = 'Continue'
    foreach ($leftover in @(& docker ps -a -q --filter ('name=' + $fixtureProject + '-'))) {
        & docker rm -f $leftover | Out-Null
    }
    & docker compose -p $fixtureProject -f $composeFile down --volumes
    if ($LASTEXITCODE -ne 0) { Write-Warning "Fixture cleanup failed; project: $fixtureProject" }
}

Write-Host '===== RabbitMQ integration summary ====='
$failedGroups = @()
foreach ($groupName in $exitCodes.Keys) {
    $status = if ($exitCodes[$groupName] -eq 0) { 'PASS' } else { 'FAIL (' + $exitCodes[$groupName] + ' failed checks)' }
    Write-Host ($groupName + ' [' + $groupScenarios[$groupName] + ']: ' + $status)
    if ($exitCodes[$groupName] -ne 0) { $failedGroups += $groupName }
}
if ($failedGroups.Count -gt 0) { throw ('RabbitMQ integration scenarios failed: ' + ($failedGroups -join ', ')) }
