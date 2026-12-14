# Mutation check: each MUT_* symbol in src/Imu.Core/ImuCore.cs injects one
# realistic fault. A discriminating suite must fail on every mutant.
# Writes mutation_report.csv. Build output goes to a short path because
# testhost.exe fails on paths longer than 260 characters.
$ErrorActionPreference = 'Continue'  # dotnet writes test failures to stderr
$root = $PSScriptRoot
$art = Join-Path $env:TEMP 'imuts-mut'
$mutants = @(
    'MUT_CHECKSUM_INCLUDES_LAST', 'MUT_CHECKSUM_REQUIRES_HEADER', 'MUT_CLASSIFY_OFF_BY_ONE',
    'MUT_ANGLE_SCALE_360', 'MUT_BIG_ENDIAN', 'MUT_WRAP_STRICT_GREATER',
    'MUT_RESET_EACH_FEED', 'MUT_RESYNC_ON_HEADER', 'MUT_SHARED_EVENT_BUFFER',
    'MUT_UNBOUNDED_WINDOW', 'MUT_STATIONARY_DURING_WARMUP', 'MUT_SIGNED_GYRO', 'MUT_AZ_ONLY'
)

function Get-Failures([string]$project, [string]$mutant) {
    $out = & dotnet test (Join-Path $root $project) --artifacts-path $art "-p:Mutant=$mutant" 2>&1 | Out-String
    if ($out -match 'Failed:\s+(\d+), Passed:\s+(\d+)') { return "$($Matches[1])/$([int]$Matches[1] + [int]$Matches[2])" }
    return 'build-error'
}

$rows = foreach ($m in $mutants) {
    $hidden = Get-Failures 'tests\Imu.Tests.Hidden' $m
    $public = Get-Failures 'tests\Imu.Tests.Public' $m
    Write-Host ('{0,-30} hidden failed {1,-9} public failed {2}' -f $m, $hidden, $public)
    [pscustomobject]@{ Mutant = $m; HiddenFailed = $hidden; PublicFailed = $public }
}
$rows | Export-Csv (Join-Path $root 'mutation_report.csv') -NoTypeInformation -Encoding utf8
