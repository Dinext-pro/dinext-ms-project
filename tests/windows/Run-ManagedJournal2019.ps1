param(
    [Parameter(Mandatory = $true)][string] $ProjectExe,
    [Parameter(Mandatory = $true)][string] $Manifest,
    [Parameter(Mandatory = $true)][string] $Configuration,
    [Parameter(Mandatory = $true)][string] $TokenFile,
    [string] $DeskTokenFile,
    [switch] $Working,
    [switch] $CalendarBoundary,
    [switch] $ResumeConflict,
    [switch] $ViewAdmission,
    [switch] $ExternalFileDrift,
    [switch] $ResumeExternalFileDrift,
    [switch] $VerifyLegacyText,
    [switch] $VerifyProtectedRibbon,
    [ValidateSet('Apply', 'Resume', 'History', 'RevokedRedo')][string] $TitleRange,
    [ValidateSet('Seed', 'Reopen')][string] $LegacyFixture,
    [string] $Compiler = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe",
    [string] $ProjectInterop = "$env:windir\assembly\GAC_MSIL\Microsoft.Office.Interop.MSProject\15.0.0.0__71e9bce111e9429c\Microsoft.Office.Interop.MSProject.dll",
    [string] $OfficeInterop = "$env:windir\assembly\GAC_MSIL\office\15.0.0.0__71e9bce111e9429c\office.dll",
    [switch] $CompositionBoundary,
    [switch] $BaselineRibbon,
    [switch] $LookupBoundary,
    [switch] $TaskTypeContext,
    [ValidateSet('Edit', 'Seed', 'Activate', 'ReceiptMismatch', 'Range')][string] $TaskTypeEdit,
    [string] $OwnedSchedule,
    [switch] $VerifiedExport,
    [switch] $ProtectedInputs,
    [switch] $DurationRoundTrip,
    [switch] $TaskMove,
    [ValidateSet('Seed', 'KeepCurrent', 'RecalculateAfterRestart')][string] $DurationConflict,
    [ValidateSet('Normal', 'Filtered', 'Prepared', 'CandidateSaved', 'ReceiptStored', 'FileReplaced', 'ServerRejected', 'Protected', 'DirtySource')]
    [string] $TaskDeletion,
    [ValidateSet('Normal', 'Nested', 'Prepared', 'CandidateSaved', 'ReceiptStored', 'MappedCandidateSaved', 'FileReplaced', 'ServerRejected')]
    [string] $TaskCreation,
    [ValidateSet('Normal', 'Prepared', 'CandidateSaved', 'ReceiptStored', 'FileReplaced', 'OfflineDraft',
        'OfflineConflict', 'OfflineConflictKeepCurrent', 'OfflineConflictKeepLocal')]
    [string] $TaskAssignment,
    [switch] $ResumeTaskAssignment
)

$ErrorActionPreference = 'Stop'
if ($VerifiedExport -and (!$Working -or !$OwnedSchedule)) {
    throw 'VerifiedExport requires Working and the unchanged downloaded MPP as OwnedSchedule.'
}
if ($DurationRoundTrip -and !$VerifiedExport) { throw 'DurationRoundTrip requires a verified download.' }
if ($TaskMove -and (!$VerifiedExport -or $DurationRoundTrip -or $DurationConflict -or $ProtectedInputs -or
        $TaskAssignment -or $TaskCreation -or $TaskDeletion)) {
    throw 'TaskMove requires a separate verified download.'
}
if ($ProtectedInputs -and (!$VerifiedExport -or $DurationRoundTrip -or $DurationConflict -or $TaskAssignment -or $TaskCreation -or $TaskDeletion)) {
    throw 'ProtectedInputs requires a separate verified download.'
}
if ($DurationConflict -eq 'Seed' -and !$VerifiedExport) { throw 'The duration conflict starts with a verified download.' }
if ($DurationConflict -and $DurationRoundTrip) { throw 'Run each duration acceptance case separately.' }
if ($CalendarBoundary -and $Working) { throw 'CalendarBoundary uses the detached diagnostic host.' }
if ($CompositionBoundary -and (!$Working -or $CalendarBoundary -or $ResumeConflict -or $ViewAdmission -or
        $ExternalFileDrift -or $TitleRange -or $LegacyFixture)) {
    throw 'CompositionBoundary requires -Working and its own synthetic fixture.'
}
if ($BaselineRibbon -and (!$Working -or $CalendarBoundary -or $ResumeConflict -or $ViewAdmission -or
        $ExternalFileDrift -or $TitleRange -or $LegacyFixture -or $CompositionBoundary)) {
    throw 'BaselineRibbon requires -Working and its own synthetic fixture.'
}
if ($LookupBoundary -and (!$Working -or $CalendarBoundary -or $ResumeConflict -or $ViewAdmission -or
        $ExternalFileDrift -or $TitleRange -or $LegacyFixture -or $CompositionBoundary -or $BaselineRibbon)) {
    throw 'LookupBoundary requires -Working and its own synthetic fixture.'
}
if ($TaskTypeContext -and (!$Working -or $CalendarBoundary -or $ResumeConflict -or $ViewAdmission -or
        $ExternalFileDrift -or $TitleRange -or $LegacyFixture -or $CompositionBoundary -or $BaselineRibbon -or $LookupBoundary)) {
    throw 'TaskTypeContext requires -Working and its own synthetic fixture.'
}
if ($TaskTypeEdit -and (!$Working -or $CalendarBoundary -or $ResumeConflict -or $ViewAdmission -or
        $ExternalFileDrift -or $TitleRange -or $LegacyFixture -or $CompositionBoundary -or $BaselineRibbon -or $LookupBoundary -or $TaskTypeContext)) {
    throw 'TaskTypeEdit requires -Working and its own synthetic fixture.'
}
if ($ViewAdmission -and (!$Working -or $ResumeConflict)) {
    throw 'Run -ViewAdmission with -Working against a fresh synthetic project.'
}
if ($LegacyFixture -and (!$Working -or $ResumeConflict -or $ViewAdmission)) {
    throw 'LegacyFixture requires -Working and its own synthetic project.'
}
if ($TitleRange -and (!$Working -or $ResumeConflict -or $ViewAdmission -or $LegacyFixture)) {
    throw 'TitleRange requires -Working and its own synthetic project with three tasks.'
}
if ($ExternalFileDrift -and (!$Working -or $ResumeConflict -or $ViewAdmission -or $LegacyFixture -or $TitleRange)) {
    throw 'ExternalFileDrift requires -Working and its own synthetic project with three tasks.'
}
if ($ResumeExternalFileDrift -and !$ExternalFileDrift) {
    throw 'ResumeExternalFileDrift requires -ExternalFileDrift.'
}
if ($VerifyLegacyText -and !$ResumeExternalFileDrift) {
    throw 'VerifyLegacyText requires a prepared legacy binding and -ResumeExternalFileDrift.'
}
if ($VerifyProtectedRibbon -and (!$ResumeExternalFileDrift -or $VerifyLegacyText)) {
    throw 'VerifyProtectedRibbon requires a saved linked fixture and -ResumeExternalFileDrift.'
}
$resumeLegacy = $LegacyFixture -eq 'Reopen'
$resumeTitleRange = $TitleRange -eq 'Resume'
$resumeTitleHistory = $TitleRange -eq 'RevokedRedo'
$resumeTypeActivation = $TaskTypeEdit -eq 'Activate'
$resumeDuration = $DurationConflict -in @('KeepCurrent', 'RecalculateAfterRestart')
$resume = $ResumeConflict -or $resumeLegacy -or $resumeTitleRange -or $resumeTitleHistory -or $ResumeExternalFileDrift -or $resumeTypeActivation -or $ResumeTaskAssignment -or $resumeDuration
if ($OwnedSchedule -and (!$Working -or $resume -or $CalendarBoundary -or $ViewAdmission -or $ExternalFileDrift -or
        $TitleRange -or $LegacyFixture -or $CompositionBoundary -or $BaselineRibbon -or $LookupBoundary -or
        $TaskTypeContext -or $TaskTypeEdit)) {
    throw 'OwnedSchedule requires a separate working journal fixture.'
}
if ($TaskDeletion -and !$OwnedSchedule) { throw 'TaskDeletion requires the synthetic F02 MPP as OwnedSchedule.' }
if ($TaskCreation -and (!$OwnedSchedule -or $TaskDeletion)) {
    throw 'TaskCreation requires its own synthetic F02 MPP as OwnedSchedule.'
}
if ($ResumeTaskAssignment -and (!$TaskAssignment -or $OwnedSchedule)) {
    throw 'ResumeTaskAssignment requires the existing TaskAssignment test directory.'
}
if ($TaskAssignment -and ((!$OwnedSchedule -and !$ResumeTaskAssignment) -or $TaskDeletion -or $TaskCreation)) {
    throw 'TaskAssignment requires a separate synthetic MPP as OwnedSchedule.'
}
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
if ($VerifiedExport) {
    $verifiedFixture = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
    $verifiedFilename = Split-Path -Leaf -Path $OwnedSchedule
    if ($verifiedFilename -ne $verifiedFixture.VerifiedExportFileName -or
        (Get-FileHash -LiteralPath $OwnedSchedule -Algorithm SHA256).Hash -ne $verifiedFixture.ArtifactSha256) {
        throw 'Use the original verified download and its recorded file name.'
    }
    $draft = Join-Path $out $verifiedFilename
} elseif ($resumeDuration) {
    $fixture = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
    if (!$fixture.BindVerifiedExport -or [IO.Path]::GetFileName($fixture.VerifiedExportFileName) -ne $fixture.VerifiedExportFileName) {
        throw 'Resume only a synthetic duration conflict started from a verified MPP.'
    }
    $draft = Join-Path $out $fixture.VerifiedExportFileName
}
$standalone = Join-Path $out 'standalone-probe.mpp'
$driver = Join-Path $out 'ManagedJournalSmoke.exe'
$viewDriver = Join-Path $out 'ProjectJournalViewSmoke.exe'
$runResult = Join-Path $out $(if ($ResumeConflict) { 'resume-environment.json' } elseif ($resumeLegacy) {
    'legacy-environment.json'
} elseif ($resumeTypeActivation) {
    'type-activation-environment.json'
} elseif ($resumeTitleRange) {
    'title-range-resume-environment.json'
} elseif ($resumeTitleHistory) {
    'title-history-resume-environment.json'
} elseif ($ViewAdmission) {
    'view-admission-environment.json'
} elseif ($ResumeTaskAssignment) {
    'assignment-resume-environment.json'
} elseif ($resumeDuration) {
    'duration-conflict-resume-environment.json'
} else { 'native-environment.json' })
if ($resume) {
    $requiredReport = if ($resumeLegacy -or $ResumeExternalFileDrift -or $resumeTypeActivation) { 'working-online.report.json' } elseif ($resumeTitleRange) {
        'working-title-range.report.json'
    } elseif ($resumeTitleHistory) {
        'working-title-history.report.json'
    } elseif ($ResumeTaskAssignment) {
        "working-assignment-start-$TaskAssignment.report.json"
    } elseif ($resumeDuration) {
        'working-duration-stage-720.report.json'
    } else { 'working-offline.report.json' }
    if (!$Working -or !(Test-Path -LiteralPath $draft) -or !(Test-Path -LiteralPath (Join-Path $out $requiredReport))) {
        throw 'Resume only the existing synthetic working probe for this phase.'
    }
} else {
    foreach ($path in $draft, $standalone, $driver, $viewDriver, $runResult) {
        if (Test-Path -LiteralPath $path) { throw 'Use a fresh synthetic probe directory.' }
    }
}
function Read-PersonalBearer([string] $credentialPath) {
    if (!$credentialPath) { throw 'Supply the personal OAuth credential for this test participant.' }
    $authorization = (Get-Content -Raw -LiteralPath $credentialPath).Trim()
    if ($authorization -notmatch '^Bearer [^\s:]+$') { throw 'A personal OAuth bearer credential is required.' }
    return $authorization
}
$token = Read-PersonalBearer $TokenFile
$specializedRun = $ResumeConflict -or $LegacyFixture -or $ViewAdmission -or $TitleRange -or
    $CompositionBoundary -or $BaselineRibbon -or $LookupBoundary -or $TaskTypeContext -or $TaskTypeEdit -or
    $ExternalFileDrift -or $TaskDeletion -or $TaskCreation -or $ResumeTaskAssignment -or $TaskAssignment -or $OwnedSchedule -or $DurationConflict
$deskToken = if (($Working -and !$specializedRun) -or $TaskTypeEdit -in @('Edit', 'Activate', 'ReceiptMismatch') -or
        $TaskDeletion -eq 'ServerRejected' -or $TaskCreation -eq 'ServerRejected') {
    Read-PersonalBearer $DeskTokenFile
}

$source = Join-Path $PSScriptRoot 'ManagedJournalSmoke.cs'
$deletionSource = Join-Path $PSScriptRoot 'ManagedJournalTaskDeletionSmoke.cs'
$creationSource = Join-Path $PSScriptRoot 'ManagedJournalTaskCreationSmoke.cs'
$assignmentSource = Join-Path $PSScriptRoot 'ManagedJournalAssignmentSmoke.cs'
$baselineSearchArguments = @()
if ($BaselineRibbon) {
    $wpf = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'WPF'
    $baselineSearchArguments += '/define:BASELINE_COMMAND_SEARCH'
    $baselineSearchArguments += 'UIAutomationClient.dll', 'UIAutomationTypes.dll', 'WindowsBase.dll' |
        ForEach-Object { "/reference:$(Join-Path $wpf $_)" }
    $baselineSearchArguments += Join-Path $PSScriptRoot 'BaselineCommandSearch.cs'
}
$durationSource = Join-Path $PSScriptRoot 'ManagedJournalDurationSmoke.cs'
$moveSource = Join-Path $PSScriptRoot 'ManagedJournalTaskMoveSmoke.cs'
$protectedInputSource = Join-Path $PSScriptRoot 'ManagedJournalProtectedInputsSmoke.cs'
$windowInputSource = Join-Path $PSScriptRoot 'ProjectRoleEditor.cs'
$xmlWizardSource = Join-Path $PSScriptRoot 'ProjectXmlImportWizard.cs'
$uiAutomation = Join-Path $env:windir 'Microsoft.NET/Framework/v4.0.30319/WPF'
& $Compiler /nologo /langversion:8.0 /target:exe "/out:$driver" "/reference:$ProjectInterop" "/reference:$OfficeInterop" /reference:System.Web.Extensions.dll /reference:System.Windows.Forms.dll `
    "/reference:$uiAutomation/UIAutomationClient.dll" "/reference:$uiAutomation/UIAutomationTypes.dll" @baselineSearchArguments `
    $source $deletionSource $creationSource $assignmentSource $durationSource $moveSource $protectedInputSource $windowInputSource $xmlWizardSource
if ($LASTEXITCODE -ne 0) { throw 'The native driver did not compile.' }
if ($ViewAdmission) {
    $viewSource = Join-Path $PSScriptRoot 'ProjectJournalViewSmoke.cs'
    & $Compiler /nologo /langversion:7.3 /target:exe "/out:$viewDriver" "/reference:$ProjectInterop" "/reference:$OfficeInterop" /reference:System.Web.Extensions.dll $viewSource
    if ($LASTEXITCODE -ne 0) { throw 'The view admission driver did not compile.' }
}
if ($OwnedSchedule) {
    Copy-Item -LiteralPath (Resolve-Path -LiteralPath $OwnedSchedule).Path -Destination $draft
} elseif (!$resume) {
    $prepareArguments = if ($TaskTypeContext -or $TaskTypeEdit) {
        $typeFixture = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
        if (!$typeFixture.Working -or [string]::IsNullOrWhiteSpace($typeFixture.TaskTypeCode)) {
            throw 'A working synthetic fixture with a published task type code is required.'
        }
        $prepareMode = if ($TaskTypeEdit -eq 'Range') { 'prepare-type-range' } else { 'prepare-type' }
        @($prepareMode, $draft, [string]$typeFixture.TaskTypeCode)
    } elseif ($TitleRange -in 'Apply', 'History' -or $ExternalFileDrift) { @('prepare-range', $draft) }
    else { @('prepare', $draft) }
    & $driver @prepareArguments
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $draft)) { throw 'Project did not create the synthetic MPP.' }
    $preparation = Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session
    if ($preparation -and @($preparation).Count -eq 1) {
        $null = $preparation.WaitForExit(12000)
    }
    Copy-Item -LiteralPath $draft -Destination $standalone
}

function Invoke-NativeProbe([string] $mode, [string] $file, [string] $runner = $driver) {
    if (Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) {
        throw 'An existing Project instance must be preserved.'
    }
    $process = Start-Process -FilePath $program -ArgumentList ('"' + $file + '"') -PassThru
    try {
        $null = $process.WaitForInputIdle(6000)
        $reportName = if ($ResumeConflict) { "$mode.resume.report.json" } else { "$mode.report.json" }
        & $runner $mode ([string]$process.Id) $file (Join-Path $out $reportName)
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
$offlineExit = -1
$conflictExit = -1
$copyExit = -1
$registered = $false
$manifestUri = ([Uri]::new($manifestPath)).AbsoluteUri + '|vstolocal'
function Register-TestAddIn {
    $null = New-Item -Path $registration
    $script:registered = $true
    $null = New-ItemProperty -Path $registration -Name Manifest -Value $manifestUri -PropertyType String
    $null = New-ItemProperty -Path $registration -Name FriendlyName -Value 'Dinext Project Journal 2019' -PropertyType String
    $null = New-ItemProperty -Path $registration -Name LoadBehavior -Value 3 -PropertyType DWord
}
function Invoke-ExternalFileProbe([string] $change) {
    Remove-Item -LiteralPath $registration
    $script:registered = $false
    if ((Test-Path $registration) -or (Test-Path $machine) -or (Test-Path $machine32)) {
        throw 'The probe must edit the external file without a registered Dinext add-in.'
    }
    $workingToken = $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN
    try {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        if ((Invoke-NativeProbe "external-$change" $draft) -ne 0) {
            throw "The isolated $change edit did not persist."
        }
    } finally {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $workingToken
    }
    Register-TestAddIn
    if ((Invoke-NativeProbe "working-external-$change" $draft) -ne 0) {
        throw "Could not verify rejection of the external $change edit."
    }
}
function Set-U12ConcurrentTitle {
    $fixture = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
    $taskId = [Uri]::EscapeDataString($fixture.TaskIds.'3')
    $change = @{
        Uri = "http://127.0.0.1:8000/api/resource/Task/$taskId"
        Method = 'Put'
        Headers = @{ Authorization = $deskToken }
        ContentType = 'application/json'
        Body = '{"subject":"Concurrent U12 server edit"}'
        TimeoutSec = 15
    }
    $changed = Invoke-RestMethod @change
    if ($changed.data.subject -ne 'Concurrent U12 server edit') { throw 'The server edit was not saved.' }
}
try {
    $env:DINEXT_PROJECT_TRACE_CONFIG = $null
    $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = $null
    $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
    if (!$resume -and !$ViewAdmission -and !$OwnedSchedule) { $standaloneExit = Invoke-NativeProbe 'standalone' $standalone }

    Register-TestAddIn
    $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = $configurationPath
    $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $token.Substring(7)
    $env:VSTO_LOGALERTS = '1'
    $env:VSTO_SUPPRESSDISPLAYALERTS = '1'
    if ($ResumeConflict) {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $conflictExit = Invoke-NativeProbe 'working-conflict' $draft
        if ($conflictExit -ne 0) { throw 'Working journal conflict resume failed.' }
    } elseif ($resumeLegacy) {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-offline' $draft
        if ($offlineExit -ne 0) { throw 'Legacy journal upgrade failed.' }
    } elseif ($ViewAdmission) {
        $managedExit = Invoke-NativeProbe 'working-views' $draft $viewDriver
    } elseif ($resumeTitleRange) {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $managedExit = Invoke-NativeProbe 'working-title-range-resume' $draft
        if ($managedExit -ne 0) { throw 'Title range delivery resume failed.' }
    } elseif ($resumeTitleHistory) {
        $managedExit = Invoke-NativeProbe 'working-title-history-revoked' $draft
        if ($managedExit -ne 0) { throw 'Redo under the new profile was not rejected.' }
    } elseif ($TitleRange -eq 'History') {
        $managedExit = Invoke-NativeProbe 'working-title-history' $draft
    } elseif ($TitleRange) {
        $managedExit = Invoke-NativeProbe 'working-title-range' $draft
    } elseif ($CompositionBoundary) {
        $managedExit = Invoke-NativeProbe 'working-composition-boundary' $draft
        if ($managedExit -ne 0) { throw 'The online Project composition probe failed.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-composition-offline' $draft
        if ($offlineExit -ne 0) { throw 'The offline Project composition probe failed.' }
    } elseif ($BaselineRibbon) {
        $managedExit = Invoke-NativeProbe 'working-baseline-ribbon' $draft
    } elseif ($LookupBoundary) {
        $managedExit = Invoke-NativeProbe 'working-lookup-boundary' $draft
        if ($managedExit -ne 0) { throw 'The native lookup guard failed.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-lookup-offline' $draft
        if ($offlineExit -ne 0) { throw 'The original lookup did not reopen without a token.' }
        $checkpointCopy = Join-Path $out 'original-checkpoint.mpp'
        Copy-Item -LiteralPath $draft -Destination $checkpointCopy
        Invoke-ExternalFileProbe 'lookup'
        Copy-Item -LiteralPath $checkpointCopy -Destination $draft -Force
    } elseif ($TaskTypeContext) {
        $managedExit = Invoke-NativeProbe 'working-type-context' $draft
        if ($managedExit -ne 0) { throw 'The Project edit using the published task type failed.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-type-context-offline' $draft
        if ($offlineExit -ne 0) { throw 'The offline Project edit using the pinned task type failed.' }
    } elseif ($TaskTypeEdit -eq 'Range') {
        $managedExit = Invoke-NativeProbe 'working-online' $draft
        if ($managedExit -ne 0) { throw 'The typed Project range fixture could not be initialized.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-type-range' $draft
        if ($offlineExit -ne 0) { throw 'The typed Project range did not pass the native checks.' }
    } elseif ($TaskTypeEdit) {
        $onlineMode = if ($resumeTypeActivation) { 'working-type-activate' } else { 'working-online' }
        $managedExit = Invoke-NativeProbe $onlineMode $draft
        if ($managedExit -ne 0) { throw 'The typed Project journal could not be initialized.' }
        if ($TaskTypeEdit -ne 'Seed') {
            $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
            $offlineExit = Invoke-NativeProbe 'working-type-edit-offline' $draft
            if ($offlineExit -ne 0) { throw 'The native task type edit did not save and queue offline.' }
            if ($TaskTypeEdit -eq 'ReceiptMismatch') {
                if ((Invoke-NativeProbe 'working-type-receipt' $draft) -ne 0) {
                    throw 'localhost did not issue the test receipt.'
                }
            }
            $fixture = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
            $taskId = [Uri]::EscapeDataString($fixture.TaskIds.'1')
            $modified = Invoke-RestMethod -Uri "http://127.0.0.1:8000/api/resource/Task/$taskId" -Method Put -Headers @{ Authorization = $deskToken } -ContentType 'application/json' -Body '{"type":null}' -TimeoutSec 15
            if ($modified.data.type) { throw 'The concurrent task type change did not persist.' }
            $followup = if ($TaskTypeEdit -eq 'ReceiptMismatch') { 'working-type-receipt-mismatch' } else { 'working-type-edit-conflict' }
            $conflictExit = Invoke-NativeProbe $followup $draft
            if ($conflictExit -ne 0) { throw "The native probe failed in $followup." }
        }
    } elseif ($LegacyFixture -eq 'Seed') {
        $managedExit = Invoke-NativeProbe 'working-online' $draft
    } elseif ($ExternalFileDrift) {
        $checkpointCopy = Join-Path $out 'original-checkpoint.mpp'
        if ($ResumeExternalFileDrift) {
            $onlineReport = Get-Content -Raw -LiteralPath (Join-Path $out 'working-online.report.json') | ConvertFrom-Json
            if (!$onlineReport.Passed -or !(Test-Path -LiteralPath $checkpointCopy)) {
                throw 'An initialized checkpoint is required to resume the external file probe.'
            }
            Copy-Item -LiteralPath $checkpointCopy -Destination $draft -Force
        } else {
            $managedExit = Invoke-NativeProbe 'working-online' $draft
            if ($managedExit -ne 0) { throw 'Working journal could not initialize a checkpoint.' }
            Copy-Item -LiteralPath $draft -Destination $checkpointCopy
        }
        if ($VerifyLegacyText -and (Invoke-NativeProbe 'working-legacy-text' $draft) -ne 0) {
            throw 'The legacy binding did not reopen and protect the Project document.'
        }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        if ($VerifyLegacyText -and (Invoke-NativeProbe 'working-split-ribbon' $draft) -ne 0) {
            throw 'The task split command remained available on the linked ribbon.'
        }
        $changes = if ($VerifyProtectedRibbon) {
            if ((Invoke-NativeProbe 'working-project-ribbon' $draft) -ne 0) {
                throw 'A restricted schedule command remained available on the linked ribbon.'
            }
        } else { 'text', 'scope' }
        foreach ($change in $changes) {
            Invoke-ExternalFileProbe $change
            Copy-Item -LiteralPath $checkpointCopy -Destination $draft -Force
        }
    } elseif ($TaskDeletion) {
        $managedExit = Invoke-NativeProbe "working-deletion-start-$TaskDeletion" $draft
        if ($managedExit -ne 0) { throw 'The task deletion phase failed.' }
        if ($TaskDeletion -eq 'ServerRejected') { Set-U12ConcurrentTitle }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $managedExit = Invoke-NativeProbe "working-deletion-resume-$TaskDeletion" $draft
        if ($managedExit -ne 0) { throw 'Task deletion failed after restarting Project.' }
    } elseif ($TaskCreation) {
        $managedExit = Invoke-NativeProbe "working-creation-start-$TaskCreation" $draft
        if ($managedExit -ne 0) { throw 'The task creation phase failed.' }
        if ($TaskCreation -eq 'ServerRejected') { Set-U12ConcurrentTitle }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $managedExit = Invoke-NativeProbe "working-creation-resume-$TaskCreation" $draft
        if ($managedExit -ne 0) { throw 'Task creation failed after restarting Project.' }
    } elseif ($ResumeTaskAssignment) {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $managedExit = Invoke-NativeProbe "working-assignment-resume-$TaskAssignment" $draft
        if ($managedExit -ne 0) { throw 'Assignment recovery failed after restarting Project.' }
    } elseif ($TaskAssignment) {
        $managedExit = Invoke-NativeProbe "working-assignment-start-$TaskAssignment" $draft
        if ($managedExit -ne 0) { throw 'The assignment phase failed.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        if ($TaskAssignment -like 'Offline*') {
            $managedExit = Invoke-NativeProbe "working-assignment-draft-$TaskAssignment" $draft
            if ($managedExit -ne 0) { throw 'Project could not save the offline assignment draft.' }
        }
        if ($TaskAssignment -notlike 'OfflineConflict*') {
            $managedExit = Invoke-NativeProbe "working-assignment-resume-$TaskAssignment" $draft
            if ($managedExit -ne 0) { throw 'Assignment failed after restarting Project.' }
        }
    } elseif ($resumeDuration) {
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $mode = if ($DurationConflict -eq 'KeepCurrent') { 'working-duration-conflict-current' } else { 'working-duration-conflict-recalculate' }
        $conflictExit = Invoke-NativeProbe $mode $draft
        if ($conflictExit -ne 0) { throw 'The duration conflict could not be resolved.' }
        $mode = if ($DurationConflict -eq 'KeepCurrent') { 'working-duration-conflict-current-restart' } else { 'working-duration-conflict-restart' }
        $managedExit = Invoke-NativeProbe $mode $draft
        if ($managedExit -ne 0) { throw 'Project did not finish the duration decision after restarting.' }
    } elseif ($DurationRoundTrip -or $DurationConflict -eq 'Seed') {
        $managedExit = Invoke-NativeProbe 'working-duration-seed' $draft
        if ($managedExit -ne 0) { throw 'Project could not bind the duration fixture.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $mode = if ($DurationConflict -eq 'Seed') { 'working-duration-stage-720' } else { 'working-duration-stage' }
        $offlineExit = Invoke-NativeProbe $mode $draft
        if ($offlineExit -ne 0) { throw 'Project could not save the duration candidate offline.' }
        if ($DurationRoundTrip) {
            $conflictExit = Invoke-NativeProbe 'working-duration-deliver' $draft
            if ($conflictExit -ne 0) { throw 'Project could not deliver the duration after restarting.' }
        }
    } elseif ($TaskMove) {
        $managedExit = Invoke-NativeProbe 'working-move-stage' $draft
        if ($managedExit -ne 0) { throw 'Project could not save the verified move candidate.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-move-resume' $draft
        if ($offlineExit -ne 0) { throw 'Project could not deliver the move after its offline restart.' }
        $conflictExit = Invoke-NativeProbe 'working-move-reopen' $draft
        if ($conflictExit -ne 0) { throw 'Project could not finish the confirmed move after restarting.' }
    } elseif ($ProtectedInputs) {
        $managedExit = Invoke-NativeProbe 'working-protected-inputs' $draft
        if ($managedExit -ne 0) { throw 'The protected input probe failed.' }
    } elseif ($VerifiedExport) {
        Invoke-ExternalFileProbe 'verified-export'
        Copy-Item -LiteralPath $OwnedSchedule -Destination $draft -Force
        $managedExit = Invoke-NativeProbe 'working-verified-export' $draft
        if ($managedExit -ne 0) { throw 'Project could not bind and exchange the verified download.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $checkpointCopy = Join-Path $out 'verified-checkpoint.mpp'
        Copy-Item -LiteralPath $draft -Destination $checkpointCopy
        Invoke-ExternalFileProbe 'verified-checkpoint'
        Copy-Item -LiteralPath $checkpointCopy -Destination $draft -Force
        $offlineExit = Invoke-NativeProbe 'working-verified-export-offline' $draft
        if ($offlineExit -ne 0) { throw 'The verified download did not reopen with its journal.' }
    } elseif ($OwnedSchedule) {
        $managedExit = Invoke-NativeProbe 'working-owned-schedule-online' $draft
        if ($managedExit -ne 0) { throw 'Project could not bind the owned F14 schedule.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-owned-schedule-offline' $draft
        if ($offlineExit -ne 0) { throw 'The protected F14 schedule probe failed.' }
    } elseif ($Working) {
        $managedExit = Invoke-NativeProbe 'working-online' $draft
        if ($managedExit -ne 0) { throw 'Working journal could not initialize a snapshot.' }
        $env:DINEXT_PROJECT_JOURNAL_PROBE_TOKEN = $null
        $offlineExit = Invoke-NativeProbe 'working-offline' $draft
        if ($offlineExit -ne 0) { throw 'Cold offline Project probe failed.' }

        $fixture = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
        $taskId = [Uri]::EscapeDataString($fixture.TaskIds.'1')
        $modified = Invoke-RestMethod -Uri "http://127.0.0.1:8000/api/resource/Task/$taskId" -Method Put -Headers @{ Authorization = $deskToken } -ContentType 'application/json' -Body '{"subject":"Server"}' -TimeoutSec 15
        if ($modified.data.subject -ne 'Server') { throw 'The synthetic concurrent server change did not persist.' }
        $conflictExit = Invoke-NativeProbe 'working-conflict' $draft
        if ($conflictExit -ne 0) { throw 'Working journal conflict probe failed.' }

        if ($fixture.Choice -eq 'UseServer') {
            $copyDirectory = Join-Path $out 'copy'
            $null = New-Item -ItemType Directory -Path $copyDirectory
            $copy = Join-Path $copyDirectory 'journal-probe.mpp'
            Copy-Item -LiteralPath $draft -Destination $copy
            $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG = Join-Path $copyDirectory 'probe.json'
            Copy-Item -LiteralPath $configurationPath -Destination $env:DINEXT_PROJECT_JOURNAL_PROBE_CONFIG
            $copyExit = Invoke-NativeProbe 'working-copy' $copy
            if ($copyExit -ne 0) { throw 'The changed-copy admission probe failed.' }
        }
    } else {
        $mode = if ($CalendarBoundary) { 'calendar' } else { 'managed' }
        $managedExit = Invoke-NativeProbe $mode $draft
    }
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
        Working = [bool]$Working
        CompositionBoundary = [bool]$CompositionBoundary
        BaselineRibbon = [bool]$BaselineRibbon
        LookupBoundary = [bool]$LookupBoundary
        TaskTypeContext = [bool]$TaskTypeContext
        TaskTypeEdit = $TaskTypeEdit
        OwnedSchedule = [bool]$OwnedSchedule
        TaskDeletion = $TaskDeletion
        TaskCreation = $TaskCreation
        TaskAssignment = $TaskAssignment
        ViewAdmission = [bool]$ViewAdmission
        ExternalFileDrift = [bool]$ExternalFileDrift
        TitleRange = $TitleRange
        LegacyFixture = $LegacyFixture
        OfflineExit = $offlineExit
        ConflictExit = $conflictExit
        CopyExit = $copyExit
        RegisteredBefore = $false
        RegisteredAfter = (Test-Path -LiteralPath $registration)
        ProjectRunningAfter = [bool](Get-Process WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)
    } | ConvertTo-Json | Set-Content -LiteralPath $runResult -Encoding ASCII
}
if (!$resume -and $managedExit -ne 0) { throw 'The native VSTO journal probe failed.' }
if (!$resume -and !$ViewAdmission -and !$OwnedSchedule -and $standaloneExit -ne 0) { throw 'The standalone U10 probe failed.' }
