param(
    [Parameter(Mandatory = $true)][string] $ProjectExe,
    [Parameter(Mandatory = $true)][string] $DriverExe,
    [Parameter(Mandatory = $true)][string] $Manifest,
    [Parameter(Mandatory = $true)][string] $F14Source,
    [string] $SecondSource,
    [string] $RetiredTitle,
    [Parameter(Mandatory = $true)][string] $Output,
    [ValidatePattern('^U(0[1-9]|1[0-4])$')][string[]] $Cases = @(1..14 | ForEach-Object { "U{0:D2}" -f $_ })
)

$ErrorActionPreference = "Stop"
function Test-SingleCellPaste($observations) {
    $allowed = @($observations | Where-Object EntryPoint -eq "Text8 single-cell allowed paste")
    $forbidden = @($observations | Where-Object EntryPoint -eq "Text8 single-cell paste")
    if ($allowed.Count -ne 1 -or $forbidden.Count -ne 1) { return $false }

    $accepted = $allowed[0]
    $rejected = $forbidden[0]
    $allowedSucceeded = $accepted.CommandAccepted -eq $true -and $null -eq $accepted.HResult -and
        $accepted.StateChanged -eq $true -and $accepted.Canceled -eq $false -and $accepted.Before -cne $accepted.After
    $forbiddenReachedProject = ($rejected.CommandAccepted -eq $true -and $null -eq $rejected.HResult) -or
        ($null -eq $rejected.CommandAccepted -and $rejected.HResult -eq "0x0000044C")
    return $allowedSucceeded -and $forbiddenReachedProject -and $rejected.StateChanged -eq $false -and
        $rejected.Before -ceq $accepted.After -and $rejected.After -ceq $accepted.After
}

$program = (Resolve-Path -LiteralPath $ProjectExe).Path
$driver = (Resolve-Path -LiteralPath $DriverExe).Path
$manifestPath = (Resolve-Path -LiteralPath $Manifest).Path
$source = (Resolve-Path -LiteralPath $F14Source).Path
if ("U08" -in $Cases -and !$SecondSource) { throw "U08 requires -SecondSource." }
if (("U02" -in $Cases -or "U09" -in $Cases) -and !$RetiredTitle) { throw "U02 and U09 require -RetiredTitle." }
$secondary = if ($SecondSource) { (Resolve-Path -LiteralPath $SecondSource).Path }
$products = (Get-ItemProperty -LiteralPath "HKLM:\SOFTWARE\Microsoft\Office\ClickToRun\Configuration" -Name ProductReleaseIds).ProductReleaseIds -split ","
$projectProducts = @($products | Where-Object { $_ -match '^Project(Pro|Std)' })
if ($projectProducts.Count -ne 1 -or $projectProducts[0] -notmatch '^Project(Pro|Std)2019(Retail|Volume)$') {
    throw "Use an interactive test station with a single installed Project 2019 edition."
}
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if ($session -eq 0 -or ![Environment]::UserInteractive -or
    (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
    throw "Run in an interactive Windows session after saving and closing Project."
}
if (Test-Path -LiteralPath $Output) {
    throw "Provide a new output directory."
}
$root = (New-Item -ItemType Directory -Path $Output).FullName
$traceRunner = Join-Path $PSScriptRoot "Run-VstoTrace.ps1"
$requiredGuards = @{
    U02 = "RowPasteGuardPassed"
    U04 = "BaselineGuardPassed"
    U05 = "ConstraintGuardPassed"
    U11 = "DocumentScopePassed"
}
$blocked = $null
$results = foreach ($case in $Cases) {
    if ($blocked) {
        [pscustomobject]@{ CaseId = $case; Report = $null; Invocations = 0; Error = $blocked }
        continue
    }
    $caseOutput = Join-Path $root $case
    $reportPath = Join-Path $caseOutput "input-route.json"
    $options = @{
        ProjectExe = $program
        DriverExe = $driver
        Manifest = $manifestPath
        Source = $source
        Output = $caseOutput
        InputRoute = $case
    }
    if ($case -in @("U02", "U09")) { $options.BlockedValue = $RetiredTitle }
    if ($case -eq "U08") { $options.SecondSource = $secondary }
    if ($case -eq "U11") { $options.SecondSource = $source }
    $errorMessage = $null
    try {
        if ($case -in @("U02", "U14")) {
            $preparation = if ($case -eq "U02") { "--prepare-row-paste" } else { "--prepare-leveling" }
            $fixture = Join-Path $root ($case + "-fixture.mpp")
            & $driver $preparation $source $fixture $program | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "Project did not prepare the fixture for $case." }
            $options.Source = $fixture
        }
        & $traceRunner @options | Out-Host
    } catch {
        $errorMessage = $_.Exception.Message
    }

    $report = $null
    try {
        if (Test-Path -LiteralPath $reportPath) {
            $report = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
        }
    } catch {
        if (!$errorMessage) { $errorMessage = $_.Exception.Message }
    }
    $validReport = $report -and $report.CaseId -eq $case
    $singleCellPasteGuardPassed = $null
    if ($validReport -and $case -eq "U01") {
        $singleCellPasteGuardPassed = Test-SingleCellPaste $report.Observations
        if (!$singleCellPasteGuardPassed -and !$errorMessage) {
            $errorMessage = "The report does not confirm both required single-cell paste outcomes for U01."
        }
    }
    if ($validReport -and $requiredGuards.ContainsKey($case) -and !$errorMessage) {
        $guard = $report.PSObject.Properties[$requiredGuards[$case]]
        if ($null -eq $guard -or $guard.Value -isnot [bool] -or !$guard.Value) {
            $errorMessage = "The report does not confirm the required guard for $case."
        }
    }
    if (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) {
        $blocked = "Project remained open after $case. The remaining probes require a fresh session."
    }
    [pscustomobject]@{
        CaseId = $case
        Report = $(if ($validReport) { Join-Path $case "input-route.json" })
        Invocations = $(if ($validReport) { @($report.Observations).Count } else { 0 })
        SingleCellPasteGuardPassed = $singleCellPasteGuardPassed
        RowPasteGuardPassed = $(if ($validReport) { $report.RowPasteGuardPassed })
        BaselineGuardPassed = $(if ($validReport) { $report.BaselineGuardPassed })
        ConstraintGuardPassed = $(if ($validReport) { $report.ConstraintGuardPassed })
        DocumentScopePassed = $(if ($validReport) { $report.DocumentScopePassed })
        Error = $errorMessage
    }
}
[pscustomobject]@{
    SchemaVersion = 1
    ProjectEdition = $projectProducts[0]
    ProjectBuild = [Diagnostics.FileVersionInfo]::GetVersionInfo($program).ProductVersion
    Cases = @($results)
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $root "matrix.json") -Encoding UTF8
if ($results | Where-Object { $_.Error -or !$_.Report }) { exit 1 }
