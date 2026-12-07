param(
    [Parameter(Mandatory = $true)][string] $Installer,
    [Parameter(Mandatory = $true)][string] $Upgrade,
    [Parameter(Mandatory = $true)][string] $ProjectExe,
    [Parameter(Mandatory = $true)][string] $SyntheticMpp,
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [string] $LocalTestCertificateThumbprint,
    [string] $MSBuild
)

$ErrorActionPreference = 'Stop'
$registration = 'HKCU:\Software\Microsoft\Office\MS Project\Addins\Dinext.Project.AddIn'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if ($session -eq 0 -or ![Environment]::UserInteractive -or
    (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) -or
    (Test-Path -LiteralPath $registration)) {
    throw 'Use an interactive Windows profile without an installed Dinext add-in and close Project.'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw 'Use a new smoke test output directory.'
}
$null = New-Item -ItemType Directory -Path $output
$program = (Resolve-Path -LiteralPath $ProjectExe).Path
$first = (Resolve-Path -LiteralPath $Installer).Path
$next = (Resolve-Path -LiteralPath $Upgrade).Path
$installation = Join-Path $output 'installed-add-in'
$manifestPath = Join-Path $installation 'Dinext.Project.AddIn.vsto'
$uninstaller = Join-Path $installation 'unins000.exe'
$fixture = Join-Path $output 'installer-test-plan.mpp'
Copy-Item -LiteralPath $SyntheticMpp -Destination $fixture

if (!$MSBuild) {
    $MSBuild = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\MSBuild.exe'
}
$compiler = Join-Path (Split-Path -Parent $MSBuild) 'Roslyn\csc.exe'
$driver = Join-Path $output 'ProjectInstallerRibbonSmoke.exe'
$interop = Join-Path $env:windir 'assembly\GAC_MSIL'
$automation = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'WPF'
$compileArguments = @(
    '/nologo', '/langversion:7.3', '/target:exe', "/out:$driver"
    "/reference:$(Join-Path $interop 'Microsoft.Office.Interop.MSProject\15.0.0.0__71e9bce111e9429c\Microsoft.Office.Interop.MSProject.dll')"
    "/reference:$(Join-Path $interop 'office\15.0.0.0__71e9bce111e9429c\office.dll')"
    "/reference:$(Join-Path $automation 'UIAutomationClient.dll')"
    "/reference:$(Join-Path $automation 'UIAutomationTypes.dll')"
    "/reference:$(Join-Path $automation 'WindowsBase.dll')"
    (Join-Path $PSScriptRoot 'ProjectInstallerRibbonSmoke.cs')
)
& $compiler @compileArguments
if ($LASTEXITCODE -ne 0) {
    throw 'Could not compile the Project installer smoke test.'
}

function Confirm-ProjectRibbon {
    & $driver $program $fixture
    if ($LASTEXITCODE -ne 0) {
        throw "The Project installer smoke test returned $LASTEXITCODE."
    }
    if (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) {
        throw 'The Project process for the synthetic fixture is still running.'
    }
}

function Invoke-Setup([string] $Package, [string] $Phase) {
    $log = Join-Path $output "$Phase.log"
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="{0}"' -f $log
    if ($Phase -ne 'uninstall') {
        $arguments += ' /DIR="' + $installation + '"'
    }
    $operation = Start-Process -FilePath $Package -ArgumentList $arguments -Wait -PassThru
    if ($operation.ExitCode -ne 0) {
        throw "Setup phase $Phase returned $($operation.ExitCode). See $log."
    }
}

function Read-InstalledVersion {
    $properties = Get-ItemProperty -LiteralPath $registration
    if ($properties.LoadBehavior -ne 3 -or $properties.Manifest -notlike 'file:///*|vstolocal') {
        throw 'Setup did not register the add-in for startup.'
    }
    if (([Uri]($properties.Manifest -replace '\|vstolocal$', '')).LocalPath -ne $manifestPath) {
        throw 'The registration refers to a different file than the installed VSTO manifest.'
    }
    [xml] $manifest = Get-Content -LiteralPath $manifestPath -Raw
    $manifest.SelectSingleNode("/*/*[local-name()='assemblyIdentity']/@version").Value
}

function Set-TestManifestTrust([bool] $Unregister) {
    $arguments = @(
        (Join-Path $output 'TestManifestTrust.proj')
        '/nologo', '/v:quiet'
        "/p:OfficeBuildTasks=$officeBuildTasks"
        "/p:ManifestPath=$manifestPath"
        "/p:Thumbprint=$LocalTestCertificateThumbprint"
        "/p:Unregister=$Unregister"
    )
    & $MSBuild @arguments
    if ($LASTEXITCODE -ne 0) {
        throw 'Could not update temporary VSTO trust for the smoke test manifest.'
    }
}

if ($LocalTestCertificateThumbprint) {
    foreach ($package in $first, $next) {
        $signature = Get-AuthenticodeSignature -LiteralPath $package
        if ($signature.SignerCertificate.Thumbprint -ne $LocalTestCertificateThumbprint -or
            $signature.Status -in @('NotSigned', 'HashMismatch')) {
            throw 'The installer does not match the test certificate.'
        }
    }
    $officeFolder = Join-Path (Split-Path -Parent $MSBuild) '..\..\Microsoft\VisualStudio\v16.0\OfficeTools'
    $officeBuildTasks = (Resolve-Path (Join-Path $officeFolder 'Microsoft.VisualStudio.Tools.Office.BuildTasks.dll')).Path
    @'
<Project>
  <UsingTask TaskName="SetInclusionListEntry" AssemblyFile="$(OfficeBuildTasks)" />
  <Target Name="TrustFixture">
    <SetInclusionListEntry DeploymentManifestFullPath="$(ManifestPath)"
                           CertificateThumbprint="$(Thumbprint)" Unregister="$(Unregister)" />
  </Target>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $output 'TestManifestTrust.proj') -Encoding ASCII
}

$journalDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Dinext\Project\Journal'
$createdJournalDirectory = !(Test-Path -LiteralPath $journalDirectory)
$null = New-Item -ItemType Directory -Path $journalDirectory -Force
$journalMarker = Join-Path $journalDirectory ("installer-smoke-{0}.sqlite" -f [Guid]::NewGuid())
Set-Content -LiteralPath $journalMarker -Value 'Synthetic marker for upgrade' -Encoding ASCII
$journalHash = (Get-FileHash -LiteralPath $journalMarker).Hash
$temporaryTrust = $false
try {
    Invoke-Setup $first 'install'
    $firstVersion = Read-InstalledVersion
    if ($LocalTestCertificateThumbprint) {
        Set-TestManifestTrust $false
        $temporaryTrust = $true
    }
    Confirm-ProjectRibbon
    Invoke-Setup $next 'upgrade'
    $nextVersion = Read-InstalledVersion
    if ([Version] $nextVersion -le [Version] $firstVersion -or (Get-FileHash -LiteralPath $journalMarker).Hash -ne $journalHash) {
        throw 'Upgrade did not replace the binaries and keep the journal marker.'
    }
    Confirm-ProjectRibbon
    [ordered]@{
        Installed = $firstVersion
        Upgraded = $nextVersion
        InstallerSha256 = (Get-FileHash -LiteralPath $first).Hash
        DinextRibbonAfterInstall = $true
        DinextRibbonAfterUpgrade = $true
        JournalMarkerPreserved = $true
        ScopedTestTrust = $temporaryTrust
        ProjectVersion = (Get-Item -LiteralPath $program).VersionInfo.ProductVersion
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'installed.json') -Encoding ASCII
} finally {
    if ($temporaryTrust) {
        Set-TestManifestTrust $true
    }
    if ((Test-Path -LiteralPath $uninstaller) -and
        !(Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
        Invoke-Setup $uninstaller 'uninstall'
        if (Test-Path -LiteralPath $registration) {
            throw 'The temporary registration was not removed by the uninstaller.'
        }
    }
    Remove-Item -LiteralPath $journalMarker
    if ($createdJournalDirectory -and !(Get-ChildItem -LiteralPath $journalDirectory -Force)) {
        Remove-Item -LiteralPath $journalDirectory
    }
}
