param(
    [Parameter(Mandatory = $true)][string] $ProjectExe,
    [Parameter(Mandatory = $true)][string] $DriverExe,
    [Parameter(Mandatory = $true)][string] $Manifest,
    [Parameter(Mandatory = $true)][string] $Source,
    [Parameter(Mandatory = $true)][string] $Output,
    [switch] $BlockResourceChanges,
    [switch] $BlockResourceBaseline,
    [switch] $WithoutResources
)

$ErrorActionPreference = "Stop"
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
$registration = "HKCU:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn"
if (Test-Path -LiteralPath $registration) {
    throw "An existing Dinext add-in registration must be preserved."
}

New-Item -ItemType Directory -Path $Output | Out-Null
$copy = Join-Path $Output "trace-fixture.mpp"
Copy-Item -LiteralPath $sourcePath -Destination $copy
$trace = Join-Path $Output "trace.jsonl"
$configuration = Join-Path $Output "trace-config.json"
$blockedTitle = "DINEXT E0 blocked title"
$actions = @("Task.Name", "Task.Change")
if ($BlockResourceChanges) { $actions += "Resource.Change" }
if ($BlockResourceChanges -or $BlockResourceBaseline) { $actions += "Resource.Baseline" }
@{
    PlanPath = $copy
    TracePath = $trace
    CaseId = "E0-VSTO"
    BlockedValue = $blockedTitle
    BlockedActions = $actions
} | ConvertTo-Json | Set-Content -LiteralPath $configuration -Encoding UTF8

$environmentNames = @("DINEXT_PROJECT_TRACE_CONFIG", "VSTO_LOGALERTS", "VSTO_SUPPRESSDISPLAYALERTS")
$savedEnvironment = @{}
foreach ($variable in $environmentNames) {
    $savedEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable, "Process")
}
try {
    New-Item -Path $registration -Force | Out-Null
    $manifestUri = ([Uri]::new($manifestPath)).AbsoluteUri + "|vstolocal"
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
    $arguments = @("--vsto", $copy, $trace)
    if ($WithoutResources) { $arguments += "--without-resources" }
    if ($BlockResourceBaseline -and !$BlockResourceChanges -and !$WithoutResources) {
        $arguments += "--verify-resource-name"
    }
    & $driver @arguments
    if ($LASTEXITCODE -ne 0) { throw "The native trace smoke test failed with exit code $LASTEXITCODE." }
} finally {
    foreach ($variable in $environmentNames) {
        [Environment]::SetEnvironmentVariable($variable, $savedEnvironment[$variable], "Process")
    }
    if (Test-Path -LiteralPath $registration) { Remove-Item -LiteralPath $registration }
}
