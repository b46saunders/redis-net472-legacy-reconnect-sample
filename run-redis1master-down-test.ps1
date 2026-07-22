param(
    [int] $TotalSeconds = 60,
    [int] $BeforeStopSeconds = 10,
    [int] $DownSeconds = 20,
    [Alias('NodeName', 'Node')]
    [string[]] $RedisServices = @('redis1master')
)

$ErrorActionPreference = 'Stop'

$base = Split-Path -Parent $MyInvocation.MyCommand.Path
$logDir = Join-Path $base 'logs'
New-Item -ItemType Directory -Force $logDir | Out-Null

$env:REDIS_CONNECTION_STRING = 'localhost:6383,localhost:6380,localhost:6381,localhost:6382,abortConnect=false,connectRetry=10,connectTimeout=5000,syncTimeout=5000,keepAlive=10'
$requiredNodes = @('redis1master', 'redis1replica', 'redis2master', 'redis2replica')
$missingNodes = @()

foreach ($node in $requiredNodes) {
    docker inspect $node *> $null
    if ($LASTEXITCODE -ne 0) {
        $missingNodes += $node
    }
}

if ($missingNodes.Count -gt 0) {
    docker compose --project-directory $base up -d
}

docker start $requiredNodes | Out-Null

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$producerOut = Join-Path $logDir "producer-$stamp.log"
$producerErr = Join-Path $logDir "producer-$stamp.err.log"
$consumerOut = Join-Path $logDir "consumer-$stamp.log"
$consumerErr = Join-Path $logDir "consumer-$stamp.err.log"

$consumer = Start-Process `
    -FilePath (Join-Path $base 'Consumer\bin\Debug\net472\Consumer.exe') `
    -ArgumentList @('--run-for', $TotalSeconds) `
    -WorkingDirectory (Join-Path $base 'Consumer\bin\Debug\net472') `
    -RedirectStandardOutput $consumerOut `
    -RedirectStandardError $consumerErr `
    -PassThru `
    -WindowStyle Hidden

Start-Sleep -Seconds 1

$producer = Start-Process `
    -FilePath (Join-Path $base 'Producer\bin\Debug\net472\Producer.exe') `
    -ArgumentList @('--run-for', $TotalSeconds) `
    -WorkingDirectory (Join-Path $base 'Producer\bin\Debug\net472') `
    -RedirectStandardOutput $producerOut `
    -RedirectStandardError $producerErr `
    -PassThru `
    -WindowStyle Hidden

try {
    Start-Sleep -Seconds $BeforeStopSeconds
    Write-Host "Stopping Redis node(s) at ${BeforeStopSeconds}s: $($RedisServices -join ', ')"
    docker stop $RedisServices

    Start-Sleep -Seconds $DownSeconds
    $startAt = $BeforeStopSeconds + $DownSeconds
    Write-Host "Starting Redis node(s) at ${startAt}s: $($RedisServices -join ', ')"
    docker start $RedisServices

    $remainingSeconds = $TotalSeconds - $BeforeStopSeconds - $DownSeconds
    if ($remainingSeconds -gt 0) {
        Start-Sleep -Seconds $remainingSeconds
    }
}
finally {
    $waitMilliseconds = 5000

    if (-not $producer.WaitForExit($waitMilliseconds)) {
        $producer.Kill()
    }

    if (-not $consumer.WaitForExit($waitMilliseconds)) {
        $consumer.Kill()
    }

    if (-not (Test-Path -LiteralPath $producerOut)) {
        New-Item -ItemType File -Path $producerOut | Out-Null
    }

    if (-not (Test-Path -LiteralPath $consumerOut)) {
        New-Item -ItemType File -Path $consumerOut | Out-Null
    }
}

Write-Host "Producer log: $producerOut"
Write-Host "Consumer log: $consumerOut"
