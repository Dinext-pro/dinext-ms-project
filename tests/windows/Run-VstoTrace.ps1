param(
    [Parameter(Mandatory = $true)][string] $ProjectExe,
    [Parameter(Mandatory = $true)][string] $DriverExe,
    [Parameter(Mandatory = $true)][string] $Manifest,
    [Parameter(Mandatory = $true)][string] $Source,
    [Parameter(Mandatory = $true)][string] $Output,
    [ValidatePattern('^U(0[1-9]|1[0-4])$')][string] $InputRoute,
    [string] $SecondSource,
    [string] $BlockedValue = "DINEXT E0 blocked title",
    [switch] $BlockResourceChanges,
    [switch] $BlockResourceBaseline,
    [switch] $WithoutResources,
    [ValidateSet('InsertSubproject', 'ShareResourcePool', 'AppendXml', IgnoreCase = $false)][string] $CompositionOperation
)

$ErrorActionPreference = "Stop"
if (!$InputRoute -and $PSBoundParameters.ContainsKey("BlockedValue")) {
    throw "Use -BlockedValue with -InputRoute."
}
if ($CompositionOperation -and ($InputRoute -ne "U08" -or !$SecondSource)) {
    throw "Use -CompositionOperation with U08 and a separate synthetic fixture."
}
if (($InputRoute -eq "U02" -or $InputRoute -eq "U09") -and !$PSBoundParameters.ContainsKey("BlockedValue")) {
    throw "Provide the existing title of the first automatic leaf with -BlockedValue."
}
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if ($session -eq 0 -or ![Environment]::UserInteractive -or
    (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
    throw "Run in a licensed interactive Windows session after closing Project."
}
if ((Test-Path -LiteralPath $Output) -or !($Source.EndsWith(".mpp")) -or !($Manifest.EndsWith(".vsto"))) {
    throw "Provide a synthetic MPP, a VSTO deployment manifest and a new output directory."
}
$manifestPath = (Resolve-Path -LiteralPath $Manifest).Path
$program = (Resolve-Path -LiteralPath $ProjectExe).Path
$driver = (Resolve-Path -LiteralPath $DriverExe).Path
$sourcePath = (Resolve-Path -LiteralPath $Source).Path
$secondPath = if ($SecondSource) { (Resolve-Path -LiteralPath $SecondSource).Path }
$secondExtension = if ($CompositionOperation -eq "AppendXml") { ".xml" } else { ".mpp" }
if ($secondPath -and [IO.Path]::GetExtension($secondPath) -ne $secondExtension) {
    throw "Use a synthetic $secondExtension fixture."
}
$registration = "HKCU:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn"
if (Test-Path -LiteralPath $registration) {
    throw "An existing Dinext add-in registration must be preserved."
}

New-Item -ItemType Directory -Path $Output | Out-Null
$copy = Join-Path $Output "trace-fixture.mpp"
Copy-Item -LiteralPath $sourcePath -Destination $copy
if ($secondPath) {
    $secondCopy = Join-Path $Output ("second-fixture" + $secondExtension)
    Copy-Item -LiteralPath $secondPath -Destination $secondCopy
}
$trace = Join-Path $Output "trace.jsonl"
$configuration = Join-Path $Output "trace-config.json"
$actions = @("Task.Name", "Task.Change")
if ($BlockResourceChanges) { $actions += "Resource.Change" }
if ($BlockResourceChanges -or $BlockResourceBaseline) { $actions += "Resource.Baseline" }
$routeActions = @{
    U01 = @("Task.Text8")
    U02 = @("Task.Name", "Task.New", "Resource.New", "Assignment.New")
    U03 = @("Task.Change")
    U04 = @("Project.Baseline.Save", "Project.Baseline.Clear")
    U05 = @("Task.Change")
    U06 = @("Assignment.Change", "Resource.Change", "Task.Change")
    U07 = @("Task.Change")
    U08 = @("Task.New", "Task.Change", "Resource.New", "Assignment.New")
    U09 = @("Task.Name")
    U10 = @("Project.Save", "Project.SaveAs")
    U11 = @("Task.Name", "Task.Change", "Resource.Change", "Assignment.Change")
    U12 = @("Task.Delete", "Task.New")
    U13 = @("Task.Text8", "Task.Change", "Resource.Change")
    U14 = @("Task.Change", "Assignment.Change", "Resource.Change")
}
if ($InputRoute) { $actions = $routeActions[$InputRoute] }
@{
    PlanPath = $copy
    TracePath = $trace
    CaseId = if ($InputRoute) { $InputRoute } else { "E0-VSTO" }
    BlockedValue = $BlockedValue
    BlockedActions = $actions
} | ConvertTo-Json | Set-Content -LiteralPath $configuration -Encoding UTF8

$environmentNames = @("DINEXT_PROJECT_TRACE_CONFIG", "VSTO_LOGALERTS", "VSTO_SUPPRESSDISPLAYALERTS")
$savedEnvironment = @{}
foreach ($variable in $environmentNames) {
    $savedEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable, "Process")
}
$testRegistrationCreated = $false
$manifestUri = ([Uri]::new($manifestPath)).AbsoluteUri + "|vstolocal"
try {
    New-Item -Path $registration | Out-Null
    $testRegistrationCreated = $true
    New-ItemProperty -Path $registration -Name Manifest -Value $manifestUri -PropertyType String | Out-Null
    New-ItemProperty -Path $registration -Name FriendlyName -Value "Dinext Project E0" -PropertyType String | Out-Null
    New-ItemProperty -Path $registration -Name Description -Value "Dinext synthetic trace" -PropertyType String | Out-Null
    New-ItemProperty -Path $registration -Name LoadBehavior -Value 3 -PropertyType DWord | Out-Null
    $env:DINEXT_PROJECT_TRACE_CONFIG = $configuration
    $env:VSTO_LOGALERTS = "1"
    $env:VSTO_SUPPRESSDISPLAYALERTS = "1"
    $process = Start-Process -FilePath $program -ArgumentList ('"' + $copy + '"') -PassThru
    $null = $process.WaitForInputIdle(6000)
    "Project build " + $process.MainModule.FileVersionInfo.ProductVersion
    if ($InputRoute) {
        $arguments = @($InputRoute, [string]$process.Id, $copy, $trace, $BlockedValue)
        if ($secondCopy) { $arguments += $secondCopy }
        if ($CompositionOperation) { $arguments += $CompositionOperation }
    } else {
        $arguments = @("--vsto", $copy, $trace)
        if ($WithoutResources) { $arguments += "--without-resources" }
        if ($BlockResourceBaseline -and !$BlockResourceChanges -and !$WithoutResources) {
            $arguments += "--verify-resource-name"
        }
    }
    & $driver @arguments
    $driverExit = $LASTEXITCODE
    if (!$process.WaitForExit(10000)) { throw "The test instance did not close after the diagnostic." }
    if ($driverExit -ne 0) { throw "The native trace smoke test failed with exit code $driverExit." }
} finally {
    foreach ($variable in $environmentNames) {
        [Environment]::SetEnvironmentVariable($variable, $savedEnvironment[$variable], "Process")
    }
    if ($testRegistrationCreated -and (Test-Path -LiteralPath $registration)) {
        $current = Get-ItemProperty -LiteralPath $registration
        if (!$current.Manifest -or $current.Manifest -eq $manifestUri) {
            Remove-Item -LiteralPath $registration
        }
    }
}
