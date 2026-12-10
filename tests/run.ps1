[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$Compiler
)

$ErrorActionPreference = 'Stop'
$script:passed = 0
$scratch = Join-Path ([System.IO.Path]::GetTempPath()) ('startup-doctor-tests-' + [guid]::NewGuid().ToString('N'))
New-Item -Path $scratch -ItemType Directory | Out-Null
$log = Join-Path $scratch 'init.log'
$bootLog = Join-Path $scratch 'boot.log'
$stub = Join-Path $scratch 'docker stub.exe'
$stderr = Join-Path $scratch 'stderr.txt'
$trace = Join-Path $scratch 'trace.txt'
$testEnvironment = @(
    'DOCKER_CLI_PLUGIN_ORIGINAL_CLI_COMMAND', 'DOCKER_CONTEXT', 'DOCKER_HOST',
    'DOCKER_TLS', 'DOCKER_TLS_VERIFY', 'DOCKER_CERT_PATH', 'DOCKER_API_VERSION',
    'STARTUP_TEST_MODE', 'STARTUP_TEST_TRACE', 'STARTUP_TEST_BOOT_LOG'
)
$savedEnvironment = @{}
foreach ($name in $testEnvironment) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Invoke-Plugin {
    param([string[]]$PluginArgs)
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    $output = & $Executable @PluginArgs 2> $stderr
    $code = $LASTEXITCODE
    return [pscustomobject]@{
        Code = $code
        Output = $output -join [Environment]::NewLine
        Error = Get-Content -Raw -LiteralPath $stderr
    }
}

function Run-Test {
    param([string]$Name, [scriptblock]$Test)
    try {
        & $Test
    } catch {
        throw "$($Name): $($_.Exception.Message)"
    }
    $script:passed++
    Write-Output "PASS $Name"
}

function Assert-That {
    param([bool]$Result, [string]$Message)
    if (-not $Result) {
        throw $Message
    }
}

function Set-StubMode {
    param([string]$Mode)
    [Environment]::SetEnvironmentVariable('STARTUP_TEST_MODE', $Mode)
    [System.IO.File]::WriteAllText($trace, '')
    [System.IO.File]::Delete($trace + '.launched')
}

function Invoke-LoggedBenchmark {
    param([string]$Mode)
    Set-StubMode $Mode
    Copy-Item -LiteralPath $log -Destination $bootLog -Force
    [Environment]::SetEnvironmentVariable('STARTUP_TEST_BOOT_LOG', $bootLog)
    try {
        Invoke-Plugin @('benchmark', '--timeout', '5', '--log', $bootLog, '--json')
    } finally {
        [Environment]::SetEnvironmentVariable('STARTUP_TEST_BOOT_LOG', $null)
    }
}

try {
    & $Compiler /nologo /target:exe "/out:$stub" (Join-Path $PSScriptRoot 'DockerStub.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The Docker test stub could not be compiled.' }
    [Environment]::SetEnvironmentVariable('DOCKER_CLI_PLUGIN_ORIGINAL_CLI_COMMAND', $stub)
    [Environment]::SetEnvironmentVariable('STARTUP_TEST_TRACE', $trace)
    [Environment]::SetEnvironmentVariable('STARTUP_TEST_BOOT_LOG', $null)
    [Environment]::SetEnvironmentVariable('DOCKER_CONTEXT', 'some-remote-context')
    [Environment]::SetEnvironmentVariable('DOCKER_HOST', 'ssh://unused.example')
    [Environment]::SetEnvironmentVariable('DOCKER_TLS', '1')
    [Environment]::SetEnvironmentVariable('DOCKER_TLS_VERIFY', '1')
    [Environment]::SetEnvironmentVariable('DOCKER_CERT_PATH', (Join-Path $scratch 'unused client certificates'))
    [Environment]::SetEnvironmentVariable('DOCKER_API_VERSION', '99.1')

    @'
{"component":"dockerd","msg":"Starting up","time":"2020-01-01T00:00:00.123456789Z"}
{"component":"dockerd","msg":"Loading containers: start.","time":"2020-01-01T00:00:04.123456789Z"}
'@ | Set-Content -LiteralPath ($log + '.10') -Encoding ASCII

    @'
{broken JSON "dockerd"
{"component":"dockerd","msg":"\uZZZZ"}
{"component":"kmsg","msg":"API listen on /unrelated","time":"2020-01-01T00:00:05Z"}
{"component":"dockerd","msg":"Loading containers: done.","time":"2020-01-01T00:00:14.123456789Z"}
{"component":"dockerd","msg":"Initializing buildkit","time":"2020-01-01T00:00:15Z"}
'@ | Set-Content -LiteralPath ($log + '.2') -Encoding ASCII

    @'
{"component":"dockerd","msg":"Completed buildkit initialization","time":"2020-01-01T00:00:20Z"}
{"component":"dockerd","msg":"API listen on /engine.sock","time":"2020-01-01T00:00:21.123456789Z"}
{"component":"dockerd","msg":"API listen on /other.sock","time":"2020-01-01T00:00:23Z"}
{"component":"dockerd","msg":"Starting up","time":"2020-01-02T00:00:00Z"}
{"component":"dockerd","msg":"Initializing buildkit","time":"2020-01-02T00:00:04Z"}
'@ | Set-Content -LiteralPath $log -Encoding ASCII

    Run-Test 'summarizes phases across rotated Docker logs' {
        $result = Invoke-Plugin @('report', '--log', $log, '--json')
        Assert-That ($result.Code -eq 0) "report exited $($result.Code). $($result.Error)"
        $decoded = ConvertFrom-Json -InputObject $result.Output
        $samples = @($decoded)
        Assert-That ($samples.Count -eq 2) 'Expected two starts, newest first.'
        Assert-That ($samples[1].engine_listening_seconds -eq 21) 'Expected 21 seconds to the first engine socket.'
        Assert-That ($samples[1].load_containers_seconds -eq 10) 'Expected 10 seconds to load containers.'
        Assert-That ($samples[1].buildkit_init_seconds -eq 5) 'Expected 5 seconds to initialize BuildKit.'
        Assert-That ($null -eq $samples[0].engine_listening_seconds) 'An unfinished start must have no engine time.'
        Assert-That ($null -eq $samples[0].buildkit_init_seconds) 'An unfinished phase must have no duration.'
    }

    Run-Test 'handles Docker CLI global options before the plugin name' {
        $result = Invoke-Plugin @('--config', 'E:\CLI config\startup', '-Dc', 'default', 'startup', 'report', '--log', $log, '--last', '1', '--json')
        Assert-That ($result.Code -eq 0) $result.Error
        $decoded = ConvertFrom-Json -InputObject $result.Output
        $samples = @($decoded)
        Assert-That ($result.Code -eq 0 -and $samples.Count -eq 1) 'Expected exactly the latest startup.'
        Assert-That ($null -eq $samples[0].engine_listening_seconds) 'Expected the unfinished startup.'
    }

    Run-Test 'reports a missing log as an error' {
        $result = Invoke-Plugin @('report', '--log', (Join-Path $scratch 'missing.log'))
        Assert-That ($result.Code -ne 0 -and $result.Error -match 'log') 'Expected a clear missing-log error.'
    }

    Run-Test 'skips launching when the engine is already responding' {
        Set-StubMode 'ready'
        $result = Invoke-Plugin @('warmup', '--timeout', '5')
        Assert-That ($result.Code -eq 0 -and $result.Output -match 'already reachable') $result.Error
        Assert-That (-not (Test-Path -LiteralPath ($trace + '.launched'))) 'Desktop was started unnecessarily.'
    }

    Run-Test 'requests Desktop startup once and waits for the engine' {
        Set-StubMode 'cold'
        $result = Invoke-Plugin @('warmup', '--timeout', '5')
        $launches = @(Get-Content -LiteralPath $trace | Where-Object { $_ -match 'desktop start --detach$' })
        Assert-That ($result.Code -eq 0 -and $result.Output -match '28\.5\.1') $result.Error
        Assert-That ($launches.Count -eq 1) 'Expected exactly one Desktop start.'
    }

    Run-Test 'accepts a successful probe with an incidental permission warning' {
        Set-StubMode 'warn'
        $result = Invoke-Plugin @('warmup', '--timeout', '5')
        Assert-That ($result.Code -eq 0 -and $result.Output -match 'already reachable') $result.Error
        Assert-That (-not (Test-Path -LiteralPath ($trace + '.launched'))) 'Desktop was started unnecessarily.'
    }

    Run-Test 'keeps a custom Docker config path for child commands' {
        Set-StubMode 'cold'
        $configDir = Join-Path $scratch 'directory with spaces'
        $result = Invoke-Plugin @('--config', $configDir, 'startup', 'warmup', '--timeout', '5')
        $expected = '--config ' + $configDir + ' --host '
        $first = Get-Content -LiteralPath $trace -TotalCount 1
        Assert-That ($result.Code -eq 0 -and $first.StartsWith($expected)) 'The child Docker command lost the configured directory.'
    }

    Run-Test 'does not relaunch Desktop on an access error' {
        Set-StubMode 'denied'
        $result = Invoke-Plugin @('warmup', '--timeout', '5')
        Assert-That ($result.Code -ne 0 -and $result.Error -match 'denied') 'Expected a clear permission error.'
        Assert-That (-not (Test-Path -LiteralPath ($trace + '.launched'))) 'Desktop was started after a permissions failure.'
    }

    Run-Test 'bounds a hung engine probe by the overall timeout' {
        Set-StubMode 'slow'
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $result = Invoke-Plugin @('warmup', '--timeout', '1')
        Assert-That ($result.Code -ne 0 -and $result.Error -match 'not reachable|timed out') 'Expected a timeout error.'
        Assert-That ($timer.Elapsed.TotalSeconds -lt 5) 'A child command exceeded the overall timeout.'
    }
    Run-Test 'reports the overall deadline when the launch request hangs' {
        Set-StubMode 'slow-start'
        $result = Invoke-Plugin @('warmup', '--timeout', '1')
        Assert-That (Test-Path -LiteralPath ($trace + '.launched')) 'The startup request was never attempted.'
        Assert-That ($result.Code -ne 0 -and $result.Error -match 'not reachable within 1s') 'Expected the readiness deadline error.'
    }
    Run-Test 'benchmarks a cold start and reports phases from the same run' {
        $result = Invoke-LoggedBenchmark -Mode 'cold'
        Assert-That ($result.Code -eq 0) "benchmark exited $($result.Code). $($result.Error)"
        $data = ConvertFrom-Json -InputObject $result.Output
        Assert-That ($data.already_ready -eq $false) 'Expected an observed startup.'
        Assert-That ($data.api_ready_seconds -ge 0.05 -and $data.server_version -eq '28.5.1') 'Expected the measured API readiness.'
        Assert-That ($data.running_containers -eq 0) 'Expected an engine-only ready state.'
        Assert-That ($data.engine_phases.engine_listening_seconds -eq 0.05) 'Expected the fresh daemon timing.'
        Assert-That ($data.engine_phases.load_containers_seconds -eq 0.01) 'Expected the fresh container loading time.'
        Assert-That ($data.engine_phases.buildkit_init_seconds -eq 0.01) 'Expected the fresh BuildKit time.'
    }

    Run-Test 'benchmarks an already-ready engine without launching again' {
        Set-StubMode 'ready'
        $result = Invoke-Plugin @('benchmark', '--timeout', '5', '--log', $log, '--json')
        Assert-That ($result.Code -eq 0) $result.Error
        $data = ConvertFrom-Json -InputObject $result.Output
        Assert-That ($data.already_ready -eq $true -and $data.running_containers -eq 3) 'Expected a ready engine and its live count.'
        Assert-That ($null -eq $data.engine_phases) 'An earlier daemon startup cannot belong to this command.'
        Assert-That (-not (Test-Path -LiteralPath ($trace + '.launched'))) 'An already-ready engine was launched again.'
    }

    Run-Test 'keeps the readiness measurement when no current startup is in the log' {
        Set-StubMode 'cold'
        $result = Invoke-Plugin @('benchmark', '--timeout', '5', '--log', $log, '--json')
        Assert-That ($result.Code -eq 0) $result.Error
        $data = ConvertFrom-Json -InputObject $result.Output
        Assert-That ($data.already_ready -eq $false -and $data.api_ready_seconds -gt 0) 'Expected a readiness measurement.'
        Assert-That ($null -eq $data.engine_phases) 'A previous daemon startup was attributed to this run.'
    }

    Run-Test 'does not replace an unfinished new startup with an older completed one' {
        $result = Invoke-LoggedBenchmark -Mode 'cold-overlap'
        Assert-That ($result.Code -eq 0) $result.Error
        $data = ConvertFrom-Json -InputObject $result.Output
        Assert-That ($data.already_ready -eq $false -and $null -eq $data.engine_phases) 'The earlier daemon was incorrectly selected.'
    }

    Run-Test 'keeps the readiness measurement when container count is unavailable' {
        Set-StubMode 'ready-without-count'
        $result = Invoke-Plugin @('benchmark', '--timeout', '5', '--json')
        Assert-That ($result.Code -eq 0) $result.Error
        $data = ConvertFrom-Json -InputObject $result.Output
        Assert-That ($data.already_ready -eq $true -and $null -eq $data.running_containers) 'Expected the ready result with a null count.'
    }

    Run-Test 'rejects an invalid benchmark log path before invoking Docker' {
        Set-StubMode 'ready'
        $result = Invoke-Plugin @('benchmark', '--log', 'C:\invalid:segment\init.log')
        Assert-That ($result.Code -eq 1 -and $result.Error -match 'startup:') 'Expected a handled argument error.'
        Assert-That ((Get-Item -LiteralPath $trace).Length -eq 0) 'Docker was called before validating the log path.'
    }
    Write-Output "$script:passed tests passed."
} finally {
    foreach ($name in $testEnvironment) {
        [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name])
    }
    foreach ($file in @($log, ($log + '.10'), ($log + '.2'), $bootLog, $stub, $stderr, $trace, ($trace + '.launched'))) {
        [System.IO.File]::Delete($file)
    }
    [System.IO.Directory]::Delete($scratch)
}
