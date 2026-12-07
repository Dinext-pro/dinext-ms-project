param(
    [Parameter(Mandatory=$true)][string] $OutputDirectory,
    [Parameter(Mandatory=$true)][string] $Source,
    [Parameter(Mandatory=$true)][string] $Manifest
)
$ErrorActionPreference = 'Stop'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$registration = 'HKCU:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn'
$registrations = @($registration, 'HKLM:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn',
    'HKLM:\Software\WOW6432Node\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn')
function Get-ProjectProcesses {
    Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session
}
if (!$session -or ![Environment]::UserInteractive -or @(Get-ProjectProcesses).Count -or
        @($registrations | Where-Object { Test-Path -LiteralPath $_ }).Count) {
    throw 'Use an idle interactive session with no existing Dinext registration.'
}
$office = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Office\ClickToRun\Configuration'
$edition = $office.ProductReleaseIds -split ',' | Where-Object { $_ -like 'Project*' }
if ($edition -ne 'ProjectPro2019Retail' -or $office.Platform -ne 'x64') {
    throw 'Project Professional 2019 x64 is required.'
}
$sourceFile = (Resolve-Path -LiteralPath $Source).Path
$sourceHash = (Get-FileHash -LiteralPath $sourceFile).Hash
$manifestUri = ([Uri]::new((Resolve-Path -LiteralPath $Manifest).Path)).AbsoluteUri + '|vstolocal'
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Use a fresh test directory.' }
$actualFolder = (New-Item -ItemType Directory -Path (Join-Path $out 'actual')).FullName
$aliasFolder = (New-Item -ItemType Junction -Path (Join-Path $out 'junction') -Target $actualFolder).FullName
if ((Get-Item -LiteralPath $aliasFolder).LinkType -ne 'Junction') { throw 'The test alias is not a junction.' }
$linked = Join-Path $actualFolder 'journal-probe.mpp'
$alias = Join-Path $aliasFolder 'journal-probe.mpp'
$independent = Join-Path $out 'independent.mpp'
Copy-Item -LiteralPath $sourceFile -Destination $linked
Copy-Item -LiteralPath $sourceFile -Destination $independent
(Get-Item -LiteralPath $linked).IsReadOnly = $false
(Get-Item -LiteralPath $independent).IsReadOnly = $false

Add-Type -AssemblyName System.Security
$digest = [Security.Cryptography.SHA256]::Create()
try { $binding = $digest.ComputeHash([Text.Encoding]::UTF8.GetBytes($linked.ToUpperInvariant())) }
finally { $digest.Dispose() }
$journal = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Dinext\Project\Journal'
[void][IO.Directory]::CreateDirectory($journal)
$link = Join-Path $journal (([BitConverter]::ToString($binding).Replace('-','')) + '.connection')
$config = @{
    Site = 'http://localhost:8000/'; SiteId = 'synthetic-u11'; ProjectId = 'synthetic-u11'
    ProfileId = 'synthetic-u11'; UserId = 'synthetic-u11'; PlanId = [Guid]::NewGuid().ToString('D')
    TaskIds = @{ '1' = 'u11-synthetic-first'; '2' = 'u11-synthetic-second'; '3' = 'u11-synthetic-leaf' }
    Token = $null
}
$raw = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json -Compress))
try { $encrypted = [Security.Cryptography.ProtectedData]::Protect($raw, $binding, 'CurrentUser') }
finally { [Array]::Clear($raw, 0, $raw.Length) }

$compiler = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$msProjectInterop = "$env:windir\assembly\GAC_MSIL\Microsoft.Office.Interop.MSProject\15.0.0.0__71e9bce111e9429c\Microsoft.Office.Interop.MSProject.dll"
$officeInterop = "$env:windir\assembly\GAC_MSIL\office\15.0.0.0__71e9bce111e9429c\office.dll"
$driver = Join-Path $out 'ManagedMppPathSmoke.exe'
& $compiler /nologo /langversion:8.0 /target:exe "/out:$driver" "/reference:$msProjectInterop" "/reference:$officeInterop" /reference:System.Web.Extensions.dll (Join-Path $PSScriptRoot 'ManagedMppPathSmoke.cs')
if ($LASTEXITCODE -ne 0) { throw 'The Project path probe did not compile.' }

function Test-Mode([string] $mode,[string] $path) {
    if (@(Get-ProjectProcesses).Count) { throw 'A Project process remains open.' }
    $program = 'C:\Program Files\Microsoft Office\root\Office16\WINPROJ.EXE'
    $report = Join-Path $out ($mode + '.json')
    $process = $null
    try {
        if ($mode -eq 'junction') {
            $profile = $config.Clone()
            $profile.Working = $true
            $probe = Join-Path $aliasFolder 'probe.json'
            $profile | ConvertTo-Json -Compress | Set-Content -LiteralPath $probe -Encoding UTF8
            $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = $probe
        }
        $process = Start-Process -FilePath $program -ArgumentList ('"' + $path + '"') -PassThru
        [void]$process.WaitForInputIdle(8000)
        & $driver ([string]$process.Id) $path $linked $mode $report
        if ($LASTEXITCODE -ne 0) { throw "The native path driver failed in $mode." }
        if (!$process.WaitForExit(12000)) { throw 'The owned Project process did not close.' }
        return (Get-Content -LiteralPath $report -Raw | ConvertFrom-Json)
    } finally {
        if ($process) {
            if (!$process.HasExited -and $process.MainWindowTitle -like "*$([IO.Path]::GetFileName($path))*") {
                [void]$process.CloseMainWindow()
            }
            $process.Dispose()
        }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = $null
    }
}

$linkCreated=$false
$ownsRegistry=$false
$env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG=$null
$env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN=$null
$env:DINEXT_PROJECT_TRACE_CONFIG=$null
$env:VSTO_SUPPRESSDISPLAYALERTS='1'
try {
    $stream = [IO.File]::Open($link, 'CreateNew', 'Write', 'None')
    $linkCreated=$true
    try { $stream.Write($encrypted, 0, $encrypted.Length) } finally { $stream.Dispose() }
    $null=New-Item -Path $registration
    $ownsRegistry=$true
    $null=New-ItemProperty -Path $registration -Name Manifest -Value $manifestUri -PropertyType String
    $null=New-ItemProperty -Path $registration -Name FriendlyName -Value 'Dinext U11 synthetic path test' -PropertyType String
    $null=New-ItemProperty -Path $registration -Name LoadBehavior -Value 3 -PropertyType Dword
    $result=@(
        (Test-Mode 'linked' $linked),
        (Test-Mode 'independent' $independent),
        (Test-Mode 'junction' $alias)
    )
    $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'observations.json') -Encoding UTF8
    $bound, $copy, $viaJunction = $result
    foreach ($protected in $bound, $viaJunction) {
        if (!$protected.ActivePathIsRequested -or $protected.ChangedInMemory -or
                $protected.SaveAccepted -ne $false -or !$protected.FileBytesPreserved) {
            throw "Linked file protection failed for $($protected.Mode)."
        }
    }
    if ($viaJunction.ActivePathIsCanonical -or !$viaJunction.JournalDirectedToOriginal) {
        throw 'Project did not exercise the alternate path and the original-file prompt.'
    }
    if (!$copy.ChangedInMemory -or $copy.SaveAccepted -ne $true -or $copy.FileBytesPreserved) {
        throw 'The independent file did not remain editable.'
    }

} finally {
    if ($ownsRegistry -and (Test-Path -LiteralPath $registration) -and
            (Get-ItemProperty -LiteralPath $registration).Manifest -eq $manifestUri) {
        Remove-Item -LiteralPath $registration
    }
    if ($linkCreated -and (Test-Path -LiteralPath $link) -and
            ([Convert]::ToBase64String([IO.File]::ReadAllBytes($link)) -eq [Convert]::ToBase64String($encrypted))) {
        Remove-Item -LiteralPath $link
    }
    [pscustomobject]@{
        Edition=$edition; Platform=$office.Platform; Build=$office.VersionToReport
        SourcePreserved=((Get-FileHash -LiteralPath $sourceFile).Hash -eq $sourceHash)
        RegistrationAfter=[bool](Test-Path -LiteralPath $registration)
        ConnectionAfter=[bool](Test-Path -LiteralPath $link)
        ProjectRunningAfter=[bool]@(Get-ProjectProcesses).Count
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'environment.json') -Encoding UTF8
}
