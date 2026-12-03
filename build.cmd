@echo off
setlocal EnableExtensions DisableDelayedExpansion
if /I "%~1"=="--run" goto run
"%ComSpec%" /d /k ""%~f0" --run "%~1"" & exit /b

:run
set "BUILD_LAUNCHER_FILE=%~f0"
set "BUILD_LAUNCHER_DIRECTORY=%~dp0"
set "BUILD_LAUNCHER_INPUT=%~2"
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$source = [IO.File]::ReadAllText($env:BUILD_LAUNCHER_FILE); $marker = [regex]::Match($source, '(?m)^:: POWERSHELL_PAYLOAD\r?\n'); if (-not $marker.Success) { throw 'Build launcher payload not found.' }; & ([scriptblock]::Create($source.Substring($marker.Index + $marker.Length)))" & exit /b

:: POWERSHELL_PAYLOAD
$ErrorActionPreference = 'Stop'
$exitCode = 1
$work = $null
$mutex = $null
$locked = $false
$script:log = $null
$script:display = [System.Collections.Generic.List[object]]::new()
$script:renderClock = [Diagnostics.Stopwatch]::StartNew()
$script:interactive = $false
$root = [IO.Path]::GetFullPath($env:BUILD_LAUNCHER_DIRECTORY).TrimEnd([char[]]@('\','/'))

# Bound the visible output by physical console rows, not by logical messages.
# Keep the complete, unfiltered command output in a single overwritten log.
function Wrap-Line([string]$text, [int]$width) {
    if ($text.Length -le $width) { return $text }
    $indent = [Math]::Min(([regex]::Match($text, '^\s*').Length + 2), [Math]::Floor($width / 4))
    $prefix = ' ' * $indent
    while ($text.Length -gt $width) {
        $cut = $text.LastIndexOf(' ', $width)
        if ($cut -le $indent) { $cut = $width }
        $text.Substring(0, $cut).TrimEnd()
        $text = $prefix + $text.Substring($cut).TrimStart()
    }
    $text
}

function Show-Console([switch]$Force) {
    if (-not $script:interactive) { return }
    if (-not $Force -and $script:renderClock.ElapsedMilliseconds -lt 180) { return }
    try {
        $width = [Math]::Max(1, [Console]::WindowWidth - 1)
        # Leave room for the cmd prompt after the build exits.
        $height = [Math]::Max(1, [Console]::WindowHeight - 3)
        $rows = [System.Collections.Generic.List[object]]::new()
        foreach ($entry in $script:display) {
            foreach ($part in @(Wrap-Line $entry.Text $width)) {
                $rows.Add([pscustomobject]@{ Text = $part; Color = $entry.Color; Kind = $entry.Kind })
            }
        }
        $visible = $rows
        if ($rows.Count -gt $height) {
            $visible = [System.Collections.Generic.List[object]]::new()
            $pinned = @($rows | Where-Object Kind -eq 'Project')
            if ($pinned.Count -gt 0 -and $height -ge 5) { $visible.Add($pinned[0]) }
            $stage = @($rows | Where-Object Kind -eq 'Stage' | Select-Object -Last 1)
            if ($stage.Count -gt 0 -and $height -ge 6) { $visible.Add($stage[0]) }
            $remaining = $height - $visible.Count - 1
            if ($remaining -gt 0) {
                $tail = @($rows | Select-Object -Last $remaining)
                # The latest stage may already be in the tail. Avoid repeating it.
                $tail = @($tail | Where-Object { $visible -notcontains $_ })
                $omitted = $rows.Count - $visible.Count - $tail.Count
                $notice = "[$omitted earlier lines hidden; full log: .build/Build.log]"
                if ($notice.Length -gt $width) { $notice = '[See .build/Build.log]' }
                if ($notice.Length -gt $width) { $notice = $notice.Substring(0,$width) }
                $visible.Add([pscustomobject]@{ Text = $notice; Color = 'DarkGray'; Kind = 'Notice' })
                foreach ($row in $tail) { $visible.Add($row) }
            }
        }
        Clear-Host
        foreach ($row in $visible) {
            if ($row.Color) { Write-Host $row.Text -ForegroundColor $row.Color }
            else { Write-Host $row.Text }
        }
        $script:renderClock.Restart()
    }
    catch {
        # Redirected or unsupported hosts should receive ordinary output instead.
        $script:interactive = $false
        foreach ($entry in $script:display) { Write-Host $entry.Text }
    }
}

function Write-BuildLine([string]$text, [string]$color = '', [string]$kind = '', [switch]$SkipLog) {
    if ($script:log -and -not $SkipLog) { $script:log.WriteLine($text) }
    if ($script:interactive) {
        $script:display.Add([pscustomobject]@{ Text = $text; Color = $color; Kind = $kind })
        Show-Console
    }
    elseif ($color) { Write-Host $text -ForegroundColor $color }
    else { Write-Host $text }
}

function Find-Project([string]$directory) {
    $projects = @(Get-ChildItem -LiteralPath $directory -File -Filter '*.csproj')
    if ($projects.Count -eq 0) {
        $projects = @(Get-ChildItem -LiteralPath $directory -Recurse -File -Filter '*.csproj' |
            Where-Object { $_.FullName.Substring($directory.Length) -notmatch '[\\/](\.build|bin|obj|\.git)[\\/]' })
    }
    if ($projects.Count -ne 1) { throw 'Expected exactly one .csproj. Drag the intended project file onto build.cmd.' }
    return $projects[0]
}

function Remove-Extraction([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    $item = Get-Item -LiteralPath $path -Force
    if (-not $item.PSIsContainer -or $item.Parent.FullName -ine $testRoot -or $item.Name -notmatch '^ModBuildTester_[a-f0-9]{32}$') {
        throw "Refusing to remove an unrecognised extraction directory: $path"
    }
    $pending = New-Object 'System.Collections.Generic.Stack[System.IO.DirectoryInfo]'
    $pending.Push($item)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked directory: $directory" }
        foreach ($entry in $directory.EnumerateFileSystemInfos()) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked path: $entry" }
            if ($entry -is [IO.DirectoryInfo]) { $pending.Push($entry) }
        }
    }
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop; return }
        catch { if (-not (Test-Path -LiteralPath $path)) { return }; if ($attempt -eq 3) { throw }; Start-Sleep -Milliseconds 350 }
    }
}

function Get-SourceFiles([string]$directory) {
    foreach ($entry in @(Get-ChildItem -LiteralPath $directory -Force)) {
        if ($entry.Name -match '^(\.git|\.build|\.vs|\.idea|\.vscode|bin|obj|Package|Releases|BuildOutput|\.venv|secrets|BepInEx|Valheim_Data)$') { continue }
        if ($entry.Name -match '^(ModConfig\.(jsonc|json|props)|ModConfig\.generated\.props|\.env(\..*)?|LogOutput\.log)$' -or $entry.Extension -match '^\.(zip|dll|pdb|mdb|user|suo|key|pfx)$') { continue }
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked source path: $($entry.FullName)" }
        if ($entry.PSIsContainer) { Get-SourceFiles $entry.FullName }
        else { $entry }
    }
}

function Assert-SafeDestination([string]$path) {
    $current = [IO.Path]::GetFullPath($path)
    while ($current -ine $root) {
        if (-not $current.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Invalid project destination: $path" }
        if ((Test-Path -LiteralPath $current) -and ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to overwrite a linked path: $current"
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}

function Apply-Source([string]$sourceRoot, [string]$backup) {
    $incoming = @{}
    foreach ($file in @(Get-SourceFiles $sourceRoot)) {
        $relative = $file.FullName.Substring($sourceRoot.Length + 1)
        # Keep the working launcher so older source ZIPs cannot undo its import behaviour.
        if ($relative -ieq 'build.cmd') { continue }
        $incoming[$relative] = $file.FullName
    }
    $changes = [System.Collections.Generic.List[object]]::new()
    foreach ($relative in $incoming.Keys) {
        $target = Join-Path $root $relative
        Assert-SafeDestination $target
        if (Test-Path -LiteralPath $target -PathType Container) { throw "Cannot replace a directory with a file: $target" }
        $exists = Test-Path -LiteralPath $target -PathType Leaf
        if ($exists -and (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $incoming[$relative]).Hash) { continue }
        $changes.Add([pscustomobject]@{ Relative = $relative; Target = $target; Source = $incoming[$relative]; Existed = $exists })
    }
    # Full-source ZIPs replace the code tree. Do not remove unrelated root files or local assets.
    if ((Test-Path -LiteralPath (Join-Path $sourceRoot 'src') -PathType Container) -and (Test-Path -LiteralPath (Join-Path $root 'src') -PathType Container)) {
        Assert-SafeDestination (Join-Path $root 'src')
        foreach ($file in @(Get-SourceFiles (Join-Path $root 'src'))) {
            $relative = $file.FullName.Substring($root.Length + 1)
            if (-not $incoming.ContainsKey($relative)) {
                $changes.Add([pscustomobject]@{ Relative = $relative; Target = $file.FullName; Source = $null; Existed = $true })
            }
        }
    }
    if ($changes.Count -eq 0) { Write-BuildLine 'Source already up to date.'; return }
    # Back up all overwritten/deleted files before changing anything.
    foreach ($change in $changes) {
        if ($change.Existed) {
            $saved = Join-Path (Join-Path $backup 'files') $change.Relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved)) | Out-Null
            [IO.File]::Copy($change.Target, $saved, $false)
        }
    }
    [IO.Directory]::CreateDirectory($backup) | Out-Null
    $changes | ForEach-Object { if ($_.Existed) { "Previous: $($_.Relative)" } else { "Added: $($_.Relative)" } } | Set-Content -LiteralPath (Join-Path $backup 'Changes.txt') -Encoding UTF8
    $attempted = [System.Collections.Generic.List[object]]::new()
    try {
        foreach ($change in $changes) {
            Assert-SafeDestination $change.Target
            $attempted.Add($change)
            if ($change.Source) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($change.Target)) | Out-Null
                [IO.File]::Copy($change.Source, $change.Target, $true)
            }
            else { [IO.File]::Delete($change.Target) }
        }
    }
    catch {
        $failure = $_
        foreach ($change in $attempted) {
            try {
                if ($change.Existed) { [IO.File]::Copy((Join-Path (Join-Path $backup 'files') $change.Relative), $change.Target, $true) }
                elseif ([IO.File]::Exists($change.Target)) { [IO.File]::Delete($change.Target) }
            }
            catch { Write-BuildLine "WARNING: Could not restore $($change.Target). Backup: $backup" 'Yellow' }
        }
        throw $failure
    }
    Write-BuildLine "Source updated: $($changes.Count) file(s)." 'Green'
    Write-BuildLine "Previous files: $backup"
}

function Run-Step([string]$label, [string[]]$arguments) {
    $script:stepNumber++
    Write-BuildLine ''
    Write-BuildLine "[$script:stepNumber/$script:stepCount] $label" 'Cyan' 'Stage'
    Show-Console -Force
    $logging = @('-v:minimal', '-clp:NoSummary;ForceNoAlign;Verbosity=minimal', '-tl:off')
    $script:stepReportedError = $false
    # Windows PowerShell may wrap native stderr in ErrorRecords. Keep it as output
    # and use dotnet's exit code to decide whether the command failed.
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & dotnet @arguments @logging 2>&1 | ForEach-Object {
            $line = [string]$_
            if ($script:log) { $script:log.WriteLine($line) }
            if ($line -match '^\s*.+?\.csproj(?:\(\d+(?:,\d+)?\))?:\s*error\s*:\s*(.+)$') {
                $script:stepReportedError = $true
                Write-BuildLine ('ERROR: ' + $Matches[1]) 'Red' -SkipLog
            }
            else {
                $color = ''
                if ($line -match '(?i)(?:^|:\s*)error(?:\s+[A-Z]+\d+)?\s*:') {
                    $script:stepReportedError = $true
                    $color = 'Red'
                }
                elseif ($line -match '(?i)(?:^|:\s*)warning(?:\s+[A-Z]+\d+)?\s*:') { $color = 'Yellow' }
                Write-BuildLine $line $color -SkipLog
            }
        }
        $result = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previousPreference }
    Show-Console -Force
    if ($result -ne 0) { throw "$label failed (exit code $result)." }
}

try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'Install the .NET SDK 8 or newer from https://dotnet.microsoft.com/download, then reopen the terminal.'
    }
    $env:MSBUILDDISABLENODEREUSE = '1'
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))).Replace('-','') }
    finally { $hash.Dispose() }
    $mutex = [Threading.Mutex]::new($false, ('Local\ProjectBuild_' + $key))
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'Another build is running for this launcher.' }
    $buildRoot = Join-Path $root '.build'
    [IO.Directory]::CreateDirectory($buildRoot) | Out-Null
    if ((Get-Item -LiteralPath $buildRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to use a linked build directory: $buildRoot" }
    $logPath = Join-Path $buildRoot 'Build.log'
    if ((Test-Path -LiteralPath $logPath) -and ((Get-Item -LiteralPath $logPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refusing to overwrite a linked log: $logPath" }
    $script:log = [IO.StreamWriter]::new($logPath, $false, [Text.UTF8Encoding]::new($false))
    $script:log.AutoFlush = $true
    try { $script:interactive = -not [Console]::IsOutputRedirected -and [Console]::WindowHeight -ge 8 -and [Console]::WindowWidth -ge 25 }
    catch { $script:interactive = $false }
    if ($script:interactive) { Clear-Host }
    $inputPath = $env:BUILD_LAUNCHER_INPUT
    $appliedHashPath = Join-Path $buildRoot 'AppliedSource.sha256'
    Assert-SafeDestination $appliedHashPath
    $archiveHash = $null
    # Double-click imports the newest full-source ZIP beside the launcher.
    # Explicit drag-and-drop still takes precedence and can retest any ZIP.
    if ([string]::IsNullOrWhiteSpace($inputPath)) {
        $latest = Get-ChildItem -LiteralPath $root -File -Filter '*FullSource*.zip' |
            Sort-Object -Property @{Expression='LastWriteTimeUtc'; Descending=$true}, @{Expression='Name'; Descending=$false} |
            Select-Object -First 1
        if ($latest) {
            if ($latest.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked archive: $($latest.FullName)" }
            $latestHash = (Get-FileHash -LiteralPath $latest.FullName -Algorithm SHA256).Hash
            $appliedHash = if (Test-Path -LiteralPath $appliedHashPath -PathType Leaf) { [IO.File]::ReadAllText($appliedHashPath).Trim() } else { '' }
            if ($latestHash -ne $appliedHash) {
                $inputPath = $latest.FullName
                Write-BuildLine "Automatic source import: $($latest.Name)" 'Cyan'
            }
            else { Write-BuildLine "Already imported: $($latest.Name). Building local source." }
        }
    }
    $test = -not [string]::IsNullOrWhiteSpace($inputPath)
    $options = @()
    if ($test) {
        if (-not (Test-Path -LiteralPath $inputPath -PathType Leaf)) { throw "File not found: $inputPath" }
        $inputFile = Get-Item -LiteralPath $inputPath
        $options += '-p:TestMode=true'
        if ($inputFile.Extension -ieq '.zip') {
            $archiveHash = (Get-FileHash -LiteralPath $inputFile.FullName -Algorithm SHA256).Hash
            $buildRoot = Join-Path $root '.build'
            $testRoot = Join-Path $buildRoot 'Tests'
            foreach ($folder in @($buildRoot,$testRoot)) {
                [IO.Directory]::CreateDirectory($folder) | Out-Null
                if ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to use a linked build directory: $folder" }
            }
            foreach ($old in @(Get-ChildItem -LiteralPath $testRoot -Directory -Force -Filter 'ModBuildTester_*')) {
                if ($old.Name -match '^ModBuildTester_[a-f0-9]{32}$') { Remove-Extraction $old.FullName }
            }
            $work = Join-Path $testRoot ('ModBuildTester_' + [Guid]::NewGuid().ToString('N'))
            [IO.Directory]::CreateDirectory($work) | Out-Null
            Write-BuildLine "Extracting: $($inputFile.Name)"
            Expand-Archive -LiteralPath $inputFile.FullName -DestinationPath $work -Force
            $project = Find-Project $work
            $liveProject = Find-Project $root
            if ($liveProject.DirectoryName -ine $root) { throw 'Place build.cmd in the working project folder before applying a source ZIP.' }
            # Keep the working project filename even if the incoming project was renamed.
            if ($project.Name -ine $liveProject.Name) {
                $renamed = Join-Path $project.DirectoryName $liveProject.Name
                [IO.File]::Move($project.FullName, $renamed)
                $project = Get-Item -LiteralPath $renamed
            }
            # Validate links before executing any project commands.
            $null = @(Get-SourceFiles $project.DirectoryName)
            $options += @("-p:TestArchiveRoot=$work", "-p:TestSourceDirectory=$($inputFile.DirectoryName)", "-p:LauncherDirectory=$root")
        }
        elseif ($inputFile.Extension -ieq '.csproj') { $project = $inputFile }
        else { throw 'Drag a source ZIP or .csproj onto build.cmd.' }
    }
    else { $project = Find-Project $root }

    Write-BuildLine "Project: $($project.Name)" '' 'Project'
    Show-Console -Force
    $script:stepNumber = 0
    $script:stepCount = if ($test) { 2 } else { 4 }
    # Only standard CLI operations. Validation, deployment and packaging are owned by the shared project.
    $cleanOptions = $options + @('-p:PreserveDeployment=true')
    if (-not $test) { $cleanOptions += '-p:ValidateReleaseInputs=true' }
    Run-Step 'Validate setup and clean Debug' (@('clean',$project.FullName,'-c','Debug','-nologo') + $cleanOptions)
    Run-Step 'Build Debug' (@('build',$project.FullName,'-c','Debug','-nologo') + $options)
    if ($work) {
        $backup = Join-Path $buildRoot ('SourceBackups/' + [Guid]::NewGuid().ToString('N'))
        Assert-SafeDestination $backup
        Apply-Source $project.DirectoryName $backup
        # Record the archive only after successful compilation and source application.
        Assert-SafeDestination $appliedHashPath
        [IO.File]::WriteAllText($appliedHashPath, $archiveHash, [Text.Encoding]::ASCII)
    }
    if (-not $test) {
        Run-Step 'Clean Release' (@('clean',$project.FullName,'-c','Release','-nologo'))
        Run-Step 'Build Release' (@('build',$project.FullName,'-c','Release','-nologo'))
    }
    $exitCode = 0
}
catch {
    if (-not $script:stepReportedError) {
        Write-BuildLine ''
        Write-BuildLine ('ERROR: ' + $_.Exception.Message) 'Red'
    }
    elseif ($script:log) { $script:log.WriteLine($_.Exception.Message) }
}
finally {
    if ($work) {
        try { Remove-Extraction $work }
        catch { Write-BuildLine ('WARNING: Temporary cleanup failed: ' + $_.Exception.Message) 'Yellow'; $exitCode = 1 }
    }
    if ($exitCode -eq 0) { Write-BuildLine ''; Write-BuildLine 'BUILD SUCCEEDED' 'Green' }
    Show-Console -Force
    if ($script:log) { $script:log.Dispose() }
    if ($locked) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
}
exit $exitCode
