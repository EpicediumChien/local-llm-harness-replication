# Experiment 2 mutation check: each MUT_C* symbol in src/Imu.Core/Exp2Reference.cs
# injects one fault for one decision C1-C12. The hidden suite must fail on every
# mutant; the public suite should fail only on C1, C4 and C7 mutants.
# Writes mutation_report_exp2.csv. Build output goes to a short path because
# testhost.exe fails on paths longer than 260 characters.
$ErrorActionPreference = 'Continue'  # dotnet writes test failures to stderr
$root = $PSScriptRoot
$art = Join-Path $env:TEMP 'imuts-exp2-mut'
$mutants = @(
    'MUT_C1_DESCENDING_PORTS', 'MUT_C2_ENUMERATE_PER_PORT', 'MUT_C3_STRICT_EXPIRY',
    'MUT_C4_DEFER_NEXT_PORT', 'MUT_C5_DROP_CONNECTING_PACKET', 'MUT_C6_SILENCE_STRICT_GREATER',
    'MUT_C7_LINEAR_BACKOFF', 'MUT_C7_STRICT_WAIT', 'MUT_C8_NO_RESET_FAILURE_COUNT',
    'MUT_C9_LEAK_ON_ABANDON', 'MUT_C10_REUSE_ASSEMBLER', 'MUT_C11_EMPTY_LIST_STAYS_DETECTING',
    'MUT_C12_ENUMERATE_DURING_WAIT', 'MUT_C12_TICK_AFTER_DISPOSE_RUNS'
)

function Get-Failures([string]$project, [string]$mutant) {
    $out = & dotnet test (Join-Path $root $project) --artifacts-path $art "-p:Mutant=$mutant" 2>&1 | Out-String
    if ($out -match 'Failed:\s+(\d+), Passed:\s+(\d+)') { return "$($Matches[1])/$([int]$Matches[1] + [int]$Matches[2])" }
    return 'build-error'
}

$rows = foreach ($m in $mutants) {
    $hidden = Get-Failures 'tests\Imu.Tests.Exp2.Hidden' $m
    $public = Get-Failures 'tests\Imu.Tests.Exp2.Public' $m
    Write-Host ('{0,-36} hidden failed {1,-7} public failed {2}' -f $m, $hidden, $public)
    [pscustomobject]@{ Mutant = $m; HiddenFailed = $hidden; PublicFailed = $public }
}
$rows | Export-Csv (Join-Path $root 'mutation_report_exp2.csv') -NoTypeInformation -Encoding utf8
