param(
    [Parameter(Mandatory = $true)][string] $ProjectExe,
    [Parameter(Mandatory = $true)][string] $Manifest,
    [Parameter(Mandatory = $true)][string] $Configuration,
    [Parameter(Mandatory = $true)][string] $TokenFile,
    [string] $Compiler = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe",
    [string] $ProjectInterop = "$env:windir\assembly\GAC_MSIL\Microsoft.Office.Interop.MSProject\15.0.0.0__71e9bce111e9429c\Microsoft.Office.Interop.MSProject.dll",
    [string] $OfficeInterop = "$env:windir\assembly\GAC_MSIL\office\15.0.0.0__71e9bce111e9429c\office.dll"
)

$ErrorActionPreference = 'Stop'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$registration = 'HKCU:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn'
$machine = 'HKLM:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn'
$machine32 = 'HKLM:\Software\WOW6432Node\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn'
$office = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Office\ClickToRun\Configuration'
if (($office.ProductReleaseIds -split ',' | Where-Object { $_ -like 'Project*' }) -ne 'ProjectPro2019Retail') {
    throw 'Microsoft Project Professional 2019 is required.'
}
if ($session -eq 0 -or ![Environment]::UserInteractive -or
    (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) -or
    (Test-Path $registration) -or (Test-Path $machine) -or (Test-Path $machine32)) {
    throw 'Close Project in the interactive Windows session and preserve any installed Dinext registration.'
}

$configurationPath = (Resolve-Path -LiteralPath $Configuration).Path
$out = Split-Path -Parent $configurationPath
$program = (Resolve-Path -LiteralPath $ProjectExe).Path
$manifestPath = (Resolve-Path -LiteralPath $Manifest).Path
$draft = Join-Path $out 'journal-probe.mpp'
$standalone = Join-Path $out 'standalone-probe.mpp'
$driver = Join-Path $out 'ManagedJournalSmoke.exe'
$runResult = Join-Path $out 'native-environment.json'
foreach ($path in $draft, $standalone, $driver, $runResult) {
    if (Test-Path -LiteralPath $path) { throw 'Use a fresh synthetic probe directory.' }
}
$token = (Get-Content -Raw -LiteralPath $TokenFile).Trim()
if (!$token.StartsWith('token ') -or $token.Length -lt 7) { throw 'The probe credential is unavailable.' }

$source = Join-Path $PSScriptRoot 'ManagedJournalSmoke.cs'
& $Compiler /nologo /langversion:7.3 /target:exe "/out:$driver" "/reference:$ProjectInterop" "/reference:$OfficeInterop" /reference:System.Web.Extensions.dll $source
if ($LASTEXITCODE -ne 0) { throw 'The native driver did not compile.' }
& $driver 'prepare' $draft
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $draft)) { throw 'Project did not create the synthetic MPP.' }
$preparation = Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session
if ($preparation -and @($preparation).Count -eq 1) {
    $null = $preparation.WaitForExit(12000)
}
Copy-Item -LiteralPath $draft -Destination $standalone

function Invoke-NativeProbe([string] $mode, [string] $file) {
    if (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) {
        throw 'An existing Project instance must be preserved.'
    }
    $process = Start-Process -FilePath $program -ArgumentList ('"' + $file + '"') -PassThru
    try {
        $null = $process.WaitForInputIdle(6000)
        & $driver $mode ([string]$process.Id) $file (Join-Path $out "$mode.report.json")
        $code = $LASTEXITCODE
        if (!$process.WaitForExit(10000)) { throw 'The owned test instance did not exit.' }
        return $code
    } finally {
        if (!$process.HasExited) { $null = $process.CloseMainWindow() }
        $process.Dispose()
    }
}

$variables = @('DINEXT_PROJECT_JOURNAL_PROBE_CONFIG', 'DINEXT_PROJECT_JOURNAL_PROBE_TOKEN',
    'DINEXT_PROJECT_TRACE_CONFIG', 'VSTO_LOGALERTS', 'VSTO_SUPPRESSDISPLAYALERTS')
$savedEnvironment = @{}
foreach ($variable in $variables) {
    $savedEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable, 'Process')
}
$standaloneExit = -1
$managedExit = -1
$registered = $false
try {
    $env:DINEXT_PROJECT_TRACE_CONFIG = $null
    $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = $null
    $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
    $standaloneExit = Invoke-NativeProbe 'standalone' $standalone

    $null = New-Item -Path $registration
    $registered = $true
    $manifestUri = ([Uri]::new($manifestPath)).AbsoluteUri + '|vstolocal'
    $null = New-ItemProperty -Path $registration -Name Manifest -Value $manifestUri -PropertyType String
    $null = New-ItemProperty -Path $registration -Name FriendlyName -Value 'Dinext Project Journal 2019' -PropertyType String
    $null = New-ItemProperty -Path $registration -Name LoadBehavior -Value 3 -PropertyType DWord
    $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = $configurationPath
    $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $token.Substring(6)
    $env:VSTO_LOGALERTS = '1'
    $env:VSTO_SUPPRESSDISPLAYALERTS = '1'
    $managedExit = Invoke-NativeProbe 'managed' $draft
} finally {
    foreach ($variable in $variables) {
        [Environment]::SetEnvironmentVariable($variable, $savedEnvironment[$variable], 'Process')
    }
    if ($registered) { Remove-Item -LiteralPath $registration }
    @{
        ProjectEdition = 'ProjectPro2019Retail'
        Version = (Get-Item -LiteralPath $program).VersionInfo.ProductVersion
        Platform = $office.Platform
        StandaloneExit = $standaloneExit
        ManagedExit = $managedExit
        RegisteredBefore = $false
        RegisteredAfter = (Test-Path -LiteralPath $registration)
        ProjectRunningAfter = [bool](Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)
    } | ConvertTo-Json | Set-Content -LiteralPath $runResult -Encoding ASCII
}
if ($managedExit -ne 0) { throw 'The native VSTO journal probe failed.' }
if ($standaloneExit -ne 0) { throw 'The standalone U10 probe failed.' }
