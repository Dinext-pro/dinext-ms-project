param([Parameter(Mandatory = $true)][string]$F14Source)

$ErrorActionPreference = 'Stop'

function Get-IsolatedProject($Application, [string]$CopyPath) {
    if ($Application.Projects.Count -ne 1) {
        throw 'The Project session does not contain exactly one project.'
    }

    $active = $Application.ActiveProject
    $loaded = $Application.Projects.Item(1)
    $expected = [IO.Path]::GetFullPath($CopyPath)
    foreach ($project in @($active, $loaded)) {
        $fullName = [string]$project.FullName
        if ([string]::IsNullOrEmpty($fullName) -or
            -not [StringComparer]::OrdinalIgnoreCase.Equals([IO.Path]::GetFullPath($fullName), $expected)) {
            throw 'The active or loaded project is not the temporary F14 copy.'
        }
    }
    return $active
}

$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$running = Get-Process -Name WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $sessionId
if ($running) {
    throw 'Close Project before starting this synthetic probe.'
}

$source = (Resolve-Path -LiteralPath $F14Source).Path
$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
$scratch = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('dinext-elapsed-' + [guid]::NewGuid().ToString('N'))))
$copy = Join-Path $scratch.FullName 'f14-copy.mpp'
$office = $null
$results = @()
try {
    [IO.File]::Copy($source, $copy)
    if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $sourceHash) {
        throw 'The temporary copy does not match the source F14 MPP.'
    }
    $office = New-Object -ComObject MSProject.Application
    $office.Visible = $true
    if (-not $office.FileOpenEx($copy, $true)) {
        throw 'Project did not open the synthetic copy read-only.'
    }
    $plan = Get-IsolatedProject $office $copy
    if (-not $plan.ReadOnly) {
        throw 'The synthetic copy is not read-only.'
    }
    $predecessor = $plan.Tasks.Item(3)
    $successor = $plan.Tasks.Item(4)
    if ($predecessor.UniqueID -ne 3 -or $successor.UniqueID -ne 4 -or
        [datetime]$plan.ProjectStart -ne [datetime]'2027-03-05T09:00:00') {
        throw 'Pass the F14 fixture with the Friday project start.'
    }
    $link = $null
    $dependencies = $successor.TaskDependencies
    for ($index = 1; $index -le $dependencies.Count; $index++) {
        $candidate = $dependencies.Item($index)
        if ($candidate.From.UniqueID -eq 3 -and $candidate.To.UniqueID -eq 4 -and $candidate.Type -eq 1) {
            $link = $candidate
            break
        }
    }
    if ($null -eq $link) {
        throw 'F14 finish-to-start dependency is missing.'
    }

    $cases = @(
        @{ Duration = 480; Minutes = 60; Unit = 3; Start = '2027-03-09T10:00:00' }
        @{ Duration = 480; Minutes = 60; Unit = 4; Start = '2027-03-09T09:00:00' }
        @{ Duration = 510; Minutes = -60; Unit = 3; Start = '2027-03-05T17:30:00' }
        @{ Duration = 510; Minutes = -60; Unit = 4; Start = '2027-03-09T09:00:00' }
    )
    foreach ($case in $cases) {
        $null = Get-IsolatedProject $office $copy
        $predecessor.Duration = [int]$case.Duration
        $lag = $office.DurationFormat([Math]::Abs([int]$case.Minutes), [int]$case.Unit)
        if ($case.Minutes -lt 0) {
            $lag = '-' + $lag
        }
        $link.Lag = $lag
        if (-not $office.CalculateProject()) {
            throw 'Project did not recalculate.'
        }
        $actualStart = ([datetime]$successor.Start).ToString('s')
        $actualLag = [double]$link.Lag
        $actualUnit = [int]$link.LagType
        if ($actualLag -ne $case.Minutes -or $actualUnit -ne $case.Unit -or $actualStart -ne $case.Start) {
            throw "Expected lag $($case.Minutes), unit $($case.Unit), start $($case.Start). Observed $actualLag, $actualUnit, $actualStart."
        }
        $results += [pscustomobject]@{ LagMinutes = $actualLag; LagUnit = $actualUnit; SuccessorStart = $actualStart }
    }
}
finally {
    $deleting = $false
    try {
        try {
            if ($null -ne $office) {
                $null = Get-IsolatedProject $office $copy
                $quit = $office.Quit(0)
                if ($quit -is [bool] -and -not $quit) {
                    throw 'Project did not close the test session.'
                }
            }
        }
        finally {
            $finalHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
            if ($finalHash -ne $sourceHash) {
                throw 'The source F14 MPP changed during the probe.'
            }
        }
        $deleting = $true
        $scratch.Delete($true)
    }
    catch {
        if ($deleting -and [IO.Directory]::Exists($scratch.FullName) -and -not [IO.File]::Exists($copy)) {
            try {
                [IO.File]::Copy($source, $copy)
            }
            catch {
                Write-Warning "Could not restore the temporary copy at $copy."
            }
        }
        Write-Warning "Cleanup failed at $($scratch.FullName). Any remaining copy was kept."
        throw
    }
}

$results
