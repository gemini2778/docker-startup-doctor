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
$stub = Join-Path $scratch 'docker stub.exe'
$stderr = Join-Path $scratch 'stderr.txt'
$trace = Join-Path $scratch 'trace.txt'
$testEnvironment = @(
    'DOCKER_CLI_PLUGIN_ORIGINAL_CLI_COMMAND', 'DOCKER_CONTEXT', 'DOCKER_HOST',
    'DOCKER_TLS', 'DOCKER_TLS_VERIFY', 'DOCKER_CERT_PATH', 'DOCKER_API_VERSION',
    'STARTUP_TEST_MODE', 'STARTUP_TEST_TRACE'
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

try {
    & $Compiler /nologo /target:exe "/out:$stub" (Join-Path $PSScriptRoot 'DockerStub.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The Docker test stub could not be compiled.' }
    [Environment]::SetEnvironmentVariable('DOCKER_CLI_PLUGIN_ORIGINAL_CLI_COMMAND', $stub)
    [Environment]::SetEnvironmentVariable('STARTUP_TEST_TRACE', $trace)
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
    Write-Output "$script:passed tests passed."
} finally {
    foreach ($name in $testEnvironment) {
        [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name])
    }
    foreach ($file in @($log, ($log + '.10'), ($log + '.2'), $stub, $stderr, $trace, ($trace + '.launched'))) {
        [System.IO.File]::Delete($file)
    }
    [System.IO.Directory]::Delete($scratch)
}
