#requires -Version 7.0
<#
.SYNOPSIS
    Isolated targeted tests for retire-legacy-workspaces.ps1.

.DESCRIPTION
    Creates a brand-new test root under the C: system Temp directory, builds real
    throwaway Git repositories/worktrees there, and removes everything in finally.
    It never reads or writes the real FuFuCode data root, Public Documents pool,
    R: drive, or this repository's Git metadata. The script under test is always
    given an explicit temp -DataRoot (or a temp FUFUCODE_DATA_ROOT environment
    variable for the default-root test).
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

if (-not [System.OperatingSystem]::IsWindows) {
    throw 'test-retire-legacy-workspaces.ps1 expects Windows.'
}

$script:Utf8 = [System.Text.UTF8Encoding]::new($false)
$script:Passed = 0
$script:TargetScript = Join-Path $PSScriptRoot 'retire-legacy-workspaces.ps1'
if (-not (Test-Path -LiteralPath $script:TargetScript -PathType Leaf)) {
    throw ('找不到目标脚本：' + $script:TargetScript)
}

$tempBase = [System.IO.Path]::GetTempPath()
$tempDrive = [System.IO.Path]::GetPathRoot($tempBase)
if ($tempDrive -notmatch '^[Cc]:\\$') {
    throw ('系统 Temp 不在 C: 盘，拒绝运行测试：' + $tempBase)
}
$script:TestRoot = Join-Path $tempBase ('retire-legacy-workspaces-test-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $script:TestRoot) {
    throw ('测试临时目录冲突：' + $script:TestRoot)
}
New-Item -ItemType Directory -Path $script:TestRoot | Out-Null

function Assert-True {
    param([bool]$Condition, [string]$Label)
    if (-not $Condition) { throw ('FAIL: ' + $Label) }
    Write-Host ('PASS ' + $Label)
    $script:Passed++
}

function Assert-Contains {
    param([string]$Text, [string]$Needle, [string]$Label)
    if ($null -eq $Text -or -not $Text.Contains($Needle, [System.StringComparison]::Ordinal)) {
        throw ('FAIL: {0} (missing [{1}])' -f $Label, $Needle)
    }
    Write-Host ('PASS ' + $Label)
    $script:Passed++
}

function Assert-NotContains {
    param([string]$Text, [string]$Needle, [string]$Label)
    if ($null -ne $Text -and $Text.Contains($Needle, [System.StringComparison]::Ordinal)) {
        throw ('FAIL: {0} (unexpected [{1}])' -f $Label, $Needle)
    }
    Write-Host ('PASS ' + $Label)
    $script:Passed++
}

function Assert-ContainsIgnoreCase {
    param([string]$Text, [string]$Needle, [string]$Label)
    if ($null -eq $Text -or $Text.IndexOf($Needle, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
        throw ('FAIL: {0} (missing [{1}])' -f $Label, $Needle)
    }
    Write-Host ('PASS ' + $Label)
    $script:Passed++
}

function Assert-NotContainsIgnoreCase {
    param([string]$Text, [string]$Needle, [string]$Label)
    if ($null -ne $Text -and $Text.IndexOf($Needle, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
        throw ('FAIL: {0} (unexpected [{1}])' -f $Label, $Needle)
    }
    Write-Host ('PASS ' + $Label)
    $script:Passed++
}

function Convert-GitPathsForCompare {
    param([string]$Text)
    return $Text.Replace('/', '\')
}

function Assert-OutputLine {
    param($Result, [string]$Prefix, [string]$Label)
    $lines = @($Result.Output -split "`r?`n" | Where-Object { $_.StartsWith($Prefix, [System.StringComparison]::Ordinal) })
    if ($lines.Count -eq 0) {
        throw ('FAIL: {0} (no line starting with [{1}]){2}{3}' -f $Label, $Prefix, [Environment]::NewLine, $Result.Output)
    }
    Write-Host ('PASS ' + $Label)
    $script:Passed++
}

function Invoke-TestGit {
    param(
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][string[]]$Arguments,
        [switch]$AllowFailure
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = 'git'
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = $WorkingDirectory
    foreach ($arg in $Arguments) { [void]$psi.ArgumentList.Add([string]$arg) }
    foreach ($key in @($psi.Environment.Keys)) {
        if ($key.StartsWith('GIT_', [System.StringComparison]::OrdinalIgnoreCase)) { [void]$psi.Environment.Remove($key) }
    }
    $psi.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $psi.Environment['GIT_CONFIG_GLOBAL'] = 'NUL'
    $psi.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        $process.StandardInput.Close()
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $out = $outTask.GetAwaiter().GetResult()
        $err = $errTask.GetAwaiter().GetResult()
        if (-not $AllowFailure -and $process.ExitCode -ne 0) {
            throw ('git {0} failed ({1}): {2}' -f ($Arguments -join ' '), $process.ExitCode, $err)
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; StdOut = $out; StdErr = $err }
    }
    finally { $process.Dispose() }
}

function Invoke-TestCmd {
    param([string[]]$Arguments)
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = 'cmd.exe'
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    foreach ($arg in $Arguments) { [void]$psi.ArgumentList.Add([string]$arg) }
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        $out = $process.StandardOutput.ReadToEnd()
        $err = $process.StandardError.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw ('cmd {0} failed ({1}): {2} {3}' -f ($Arguments -join ' '), $process.ExitCode, $out, $err) }
        return $out
    }
    finally { $process.Dispose() }
}

function New-Junction {
    param([string]$Link, [string]$Target)
    [void](Invoke-TestCmd @('/d', '/c', 'mklink', '/J', $Link, $Target))
    if (-not (Test-Path -LiteralPath $Link)) { throw ('junction 创建失败：' + $Link) }
}

function Write-JsonText {
    param([string]$Path, $Object)
    $json = $Object | ConvertTo-Json -Depth 20 -Compress
    Write-FileTextForce $Path $json
}

function Write-FileTextForce {
    param([string]$Path, [string]$Text)
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        $item = Get-Item -LiteralPath $Path -Force
        if ($item.Attributes -ne [System.IO.FileAttributes]::Normal) {
            $item.Attributes = [System.IO.FileAttributes]::Normal
        }
    }
    [System.IO.File]::WriteAllText($Path, $Text, $script:Utf8)
}

function New-Fixture {
    param([string]$Name)
    $caseRoot = Join-Path $script:TestRoot $Name
    if (Test-Path -LiteralPath $caseRoot) { throw ('fixture 已存在：' + $caseRoot) }
    $data = Join-Path $caseRoot 'data'
    $pool = Join-Path $caseRoot 'pool'
    $views = Join-Path $pool 'v'
    $repo = Join-Path $caseRoot 'repo'
    New-Item -ItemType Directory -Path $data, $views, $repo -Force | Out-Null
    Write-JsonText (Join-Path $data 'workspace-root.json') ([ordered]@{ root = $pool })
    Write-JsonText (Join-Path $pool 'store.json') $data
    [void](Invoke-TestGit $repo @('init', '-q', '--template=', '--initial-branch=main'))
    [void](Invoke-TestGit $repo @('config', 'user.name', 'Retire Test'))
    [void](Invoke-TestGit $repo @('config', 'user.email', 'retire@example.invalid'))
    [void](Invoke-TestGit $repo @('config', 'core.autocrlf', 'false'))
    [System.IO.File]::WriteAllText((Join-Path $repo 'tracked.txt'), "base`n", $script:Utf8)
    [System.IO.File]::WriteAllText((Join-Path $repo '.gitignore'), "*.ign`n", $script:Utf8)
    [void](Invoke-TestGit $repo @('add', '-A'))
    [void](Invoke-TestGit $repo @('commit', '-qm', 'base'))
    $head = (Invoke-TestGit $repo @('rev-parse', 'HEAD')).StdOut.Trim()
    $gitDir = Join-Path $repo '.git'
    return [pscustomobject]@{
        Name = $Name
        Root = $caseRoot
        Data = $data
        Pool = $pool
        Views = $views
        Repo = $repo
        GitDir = $gitDir
        Head = $head
    }
}

function New-RepoCommit {
    param($Fixture, [string]$FileName, [string]$Content)
    [System.IO.File]::WriteAllText((Join-Path $Fixture.Repo $FileName), $Content, $script:Utf8)
    [void](Invoke-TestGit $Fixture.Repo @('add', '-A'))
    [void](Invoke-TestGit $Fixture.Repo @('commit', '-qm', 'extra ' + $FileName))
    return (Invoke-TestGit $Fixture.Repo @('rev-parse', 'HEAD')).StdOut.Trim()
}

function Get-AdminDir {
    param([string]$ViewPath)
    return (Invoke-TestGit $ViewPath @('rev-parse', '--absolute-git-dir')).StdOut.Trim()
}

function New-LegacyRecord {
    param($Fixture, [string]$View, [string]$Admin, [string]$BaseCommit)
    return [ordered]@{
        identity = [ordered]@{
            projectPath = $Fixture.Repo
            projectId = 'fixture-project'
            baseCommit = $BaseCommit
            taskId = $null
            viewRoot = $View
        }
        host = 'chat'
        provider = 'git'
        repository = $Fixture.Repo
        sourceGit = $Fixture.GitDir
        materialization = [ordered]@{
            gitDirectory = $Admin
            baseKey = $null
        }
        dependencies = @()
        ready = $true
    }
}

function Add-LegacyView {
    param(
        $Fixture,
        [string]$Id,
        [scriptblock]$Mutate,
        [switch]$Branch,
        [switch]$NoMetadata
    )
    $view = Join-Path $Fixture.Views $Id
    if ($Branch) {
        $branchName = 'branch-' + $Id
        [void](Invoke-TestGit $Fixture.Repo @('branch', $branchName, $Fixture.Head))
        [void](Invoke-TestGit $Fixture.Repo @('worktree', 'add', '--', $view, $branchName))
    }
    else {
        [void](Invoke-TestGit $Fixture.Repo @('worktree', 'add', '--detach', '--', $view, $Fixture.Head))
    }
    $admin = Get-AdminDir $view
    $record = New-LegacyRecord $Fixture $view $admin $Fixture.Head
    if ($null -ne $Mutate) { & $Mutate $record $view $admin }
    if (-not $NoMetadata) {
        Write-JsonText ($view + '.json') $record
    }
    return [pscustomobject]@{
        Id = $Id
        View = $view
        Meta = ($view + '.json')
        Admin = $admin
        Record = $record
    }
}

function Invoke-RetireScript {
    param(
        [string]$DataRoot,
        [switch]$Execute,
        [switch]$UseEnvOnly
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = [System.Environment]::ProcessPath
    if ([string]::IsNullOrWhiteSpace($psi.FileName)) { throw '无法确定当前 PowerShell 进程路径。' }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = $script:TestRoot
    foreach ($arg in @('-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $script:TargetScript)) {
        [void]$psi.ArgumentList.Add($arg)
    }
    if (-not $UseEnvOnly) {
        [void]$psi.ArgumentList.Add('-DataRoot')
        [void]$psi.ArgumentList.Add($DataRoot)
    }
    if ($Execute) { [void]$psi.ArgumentList.Add('-Execute') }
    # Always pin the child to the isolated temp data root; never allow the real user default.
    if ([string]::IsNullOrWhiteSpace($DataRoot)) { throw '测试必须提供隔离的 DataRoot。' }
    $psi.Environment['FUFUCODE_DATA_ROOT'] = $DataRoot
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output = $outTask.GetAwaiter().GetResult()
            Error = $errTask.GetAwaiter().GetResult()
        }
    }
    finally { $process.Dispose() }
}

function Get-FileSha {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Get-TreeSnapshot {
    param([string]$Root)
    $entries = [System.Collections.Generic.List[string]]::new()
    $stack = [System.Collections.Generic.Stack[string]]::new()
    $stack.Push($Root)
    while ($stack.Count -gt 0) {
        $dir = $stack.Pop()
        foreach ($entry in [System.IO.Directory]::EnumerateFileSystemEntries($dir)) {
            $item = Get-Item -LiteralPath $entry -Force
            $rel = [System.IO.Path]::GetRelativePath($Root, $entry)
            if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -or $null -ne $item.LinkTarget) {
                $entries.Add('L|' + $rel)
                continue
            }
            if ($item.PSIsContainer) {
                $entries.Add('D|' + $rel)
                $stack.Push($entry)
            }
            else {
                $entries.Add('F|' + $rel + '|' + (Get-FileSha $entry))
            }
        }
    }
    $sorted = $entries.ToArray()
    [System.Array]::Sort($sorted, [System.StringComparer]::Ordinal)
    return ($sorted -join "`n")
}

function Remove-TreeNoFollow {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer) {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -or $null -ne $item.LinkTarget) {
            [System.IO.Directory]::Delete($Path, $false)
            return
        }
        foreach ($child in [System.IO.Directory]::EnumerateFileSystemEntries($Path)) {
            Remove-TreeNoFollow $child
        }
        $item.Attributes = [System.IO.FileAttributes]::Directory
        [System.IO.Directory]::Delete($Path, $false)
    }
    else {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -or $null -ne $item.LinkTarget) {
            [System.IO.File]::Delete($Path)
            return
        }
        $item.Attributes = [System.IO.FileAttributes]::Normal
        [System.IO.File]::Delete($Path)
    }
}

function Remove-TestTree {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        try {
            Remove-TreeNoFollow $Path
            return
        }
        catch {
            Start-Sleep -Milliseconds 150
        }
    }
    throw ('无法清理测试临时目录：' + $Path)
}

$cleanupError = $null
try {
    # ---------------------------------------------------------------
    # Case 1: default list is read-only; explicit switch removes clean view.
    # ---------------------------------------------------------------
    $fx1 = New-Fixture 'happy-clean'
    $v1 = Add-LegacyView $fx1 '1111111111'
    [System.IO.File]::WriteAllText(($v1.View + '.fumo-owner.json'), '{"taskId":"task-1","createdUtc":"2026-01-01T00:00:00Z","processId":1}', $script:Utf8)
    [System.IO.File]::WriteAllText((Join-Path $fx1.Data 'keep.txt'), 'keep', $script:Utf8)
    $metaSha1 = Get-FileSha $v1.Meta
    $ownerSha1 = Get-FileSha ($v1.View + '.fumo-owner.json')
    $snapshot1 = Get-TreeSnapshot $fx1.Root

    $list1 = Invoke-RetireScript -DataRoot $fx1.Data
    Assert-True ($list1.ExitCode -eq 0) 'case1: list exit 0'
    Assert-OutputLine $list1 ("ELIGIBLE|1111111111|reason=ok|") 'case1: list marks clean legacy view ELIGIBLE'
    Assert-NotContains $list1.Output 'REMOVED|' 'case1: list does not remove'
    Assert-True ((Get-TreeSnapshot $fx1.Root) -ceq $snapshot1) 'case1: default list leaves every file byte-identical'
    Assert-True (Test-Path -LiteralPath $v1.View) 'case1: list leaves view in place'
    Assert-True (Test-Path -LiteralPath $v1.Admin) 'case1: list leaves Git admin dir in place'

    $exec1 = Invoke-RetireScript -DataRoot $fx1.Data -Execute
    Assert-True ($exec1.ExitCode -eq 0) 'case1: execute exit 0'
    Assert-OutputLine $exec1 ("REMOVED|1111111111|reason=ok|") 'case1: execute removes clean legacy view'
    Assert-Contains $exec1.Output 'SUMMARY|mode=execute|total=1|eligible=1|blocked=0|removed=1|failed=0' 'case1: execute summary counts'
    Assert-True (-not (Test-Path -LiteralPath $v1.View)) 'case1: view directory removed'
    Assert-True (-not (Test-Path -LiteralPath $v1.Admin)) 'case1: Git worktree admin dir removed'
    Assert-True ((Test-Path -LiteralPath $v1.Meta) -and ((Get-FileSha $v1.Meta) -ceq $metaSha1)) 'case1: sibling metadata record preserved byte-for-byte'
    Assert-True ((Test-Path -LiteralPath ($v1.View + '.fumo-owner.json')) -and ((Get-FileSha ($v1.View + '.fumo-owner.json')) -ceq $ownerSha1)) 'case1: owner file preserved'
    Assert-True (Test-Path -LiteralPath (Join-Path $fx1.Data 'keep.txt')) 'case1: unrelated data file preserved'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $fx1.Pool 'workspace.lock'))) 'case1: script did not create a pool lock file'
    $wtList1 = Convert-GitPathsForCompare (Invoke-TestGit $fx1.Repo @('worktree', 'list', '--porcelain')).StdOut
    Assert-NotContainsIgnoreCase $wtList1 $v1.View 'case1: Git no longer registers the view'
    Assert-ContainsIgnoreCase $wtList1 $fx1.Repo 'case1: main worktree remains registered'
    Assert-True ((Invoke-TestGit $fx1.Repo @('rev-parse', 'HEAD')).StdOut.Trim() -ceq $fx1.Head) 'case1: source HEAD unchanged'

    $listAfter1 = Invoke-RetireScript -DataRoot $fx1.Data
    Assert-OutputLine $listAfter1 'BLOCKED|1111111111|reason=view-missing|' 'case1: subsequent list reports preserved orphan metadata only'
    Assert-True ((Get-FileSha $v1.Meta) -ceq $metaSha1) 'case1: orphan metadata still untouched'

    # ---------------------------------------------------------------
    # Case 2: ownership boundaries, user worktree, old chat workspace-views.
    # ---------------------------------------------------------------
    $fx2 = New-Fixture 'ownership-boundaries'
    $eligible2 = Add-LegacyView $fx2 '2222222222'
    $branch2 = Add-LegacyView $fx2 '2222222223' -Branch
    $noMeta2 = Add-LegacyView $fx2 '2222222224' -NoMetadata
    $fakeDirView2 = Join-Path $fx2.Views '2222222225'
    New-Item -ItemType Directory -Path (Join-Path $fakeDirView2 '.git') -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $fakeDirView2 '.git\HEAD'), 'ref: refs/heads/main', $script:Utf8)
    $fakeRecord2 = New-LegacyRecord $fx2 $fakeDirView2 (Join-Path $fx2.Repo '.git\worktrees\fake-dir') $fx2.Head
    Write-JsonText ($fakeDirView2 + '.json') $fakeRecord2
    $metaOnly2 = Join-Path $fx2.Views '2222222226'
    Write-JsonText ($metaOnly2 + '.json') (New-LegacyRecord $fx2 $metaOnly2 (Join-Path $fx2.Repo '.git\worktrees\nope') $fx2.Head)

    # A real user worktree outside the pool Views, a valid-looking outside copy, and old Chat views.
    $userWt = Join-Path $fx2.Root 'user-worktree'
    [void](Invoke-TestGit $fx2.Repo @('worktree', 'add', '--detach', '--', $userWt, $fx2.Head))
    $outsideView = Join-Path $fx2.Root 'outside\3333333333'
    New-Item -ItemType Directory -Path $outsideView -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $outsideView 'marker.txt'), 'outside', $script:Utf8)
    Write-JsonText ($outsideView + '.json') (New-LegacyRecord $fx2 $outsideView (Join-Path $fx2.Repo '.git') $fx2.Head)
    $chatGuid = [Guid]::NewGuid().ToString('N')
    $chatView = Join-Path $fx2.Data ('workspace-views\' + $chatGuid)
    [void](Invoke-TestGit $fx2.Repo @('worktree', 'add', '--detach', '--', $chatView, $fx2.Head))
    $chatBases = Join-Path $fx2.Data 'workspace-views\bases'
    New-Item -ItemType Directory -Path $chatBases -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $chatBases 'keep.txt'), 'base', $script:Utf8)
    $metaShaBranch2 = Get-FileSha $branch2.Meta
    $metaShaNoMeta2 = if (Test-Path -LiteralPath $noMeta2.Meta) { Get-FileSha $noMeta2.Meta } else { $null }
    $metaShaFake2 = Get-FileSha ($fakeDirView2 + '.json')

    $list2 = Invoke-RetireScript -DataRoot $fx2.Data
    Assert-OutputLine $list2 'ELIGIBLE|2222222222|reason=ok|' 'case2: managed detached legacy view eligible'
    Assert-OutputLine $list2 'BLOCKED|2222222223|reason=head-not-detached|' 'case2: branch worktree blocked as user worktree'
    Assert-OutputLine $list2 'BLOCKED|2222222224|reason=no-metadata|' 'case2: unowned view without FuFuCode metadata blocked'
    Assert-OutputLine $list2 'BLOCKED|2222222225|reason=not-linked-worktree|' 'case2: .git directory is not a linked worktree'
    Assert-OutputLine $list2 'BLOCKED|2222222226|reason=view-missing|' 'case2: metadata without view directory only reported'
    Assert-OutputLine $list2 ("BLOCKED|{0}|reason=not-pool-views|" -f $chatGuid) 'case2: old Chat workspace-views entry reported only'
    Assert-NotContains $list2.Output ('|3333333333|') 'case2: worktree outside pool Views is not scanned'

    $exec2 = Invoke-RetireScript -DataRoot $fx2.Data -Execute
    Assert-True ($exec2.ExitCode -eq 0) 'case2: execute exit 0 with blocked items'
    Assert-OutputLine $exec2 'REMOVED|2222222222|reason=ok|' 'case2: only eligible managed view removed'
    Assert-True (-not (Test-Path -LiteralPath $eligible2.View)) 'case2: eligible view removed'
    Assert-True ((Test-Path -LiteralPath $branch2.View) -and ((Get-FileSha $branch2.Meta) -ceq $metaShaBranch2)) 'case2: branch worktree and metadata untouched'
    Assert-True ((Test-Path -LiteralPath $noMeta2.View) -and $null -eq $metaShaNoMeta2 -and -not (Test-Path -LiteralPath $noMeta2.Meta)) 'case2: no-metadata view untouched'
    Assert-True ((Test-Path -LiteralPath $fakeDirView2) -and ((Get-FileSha ($fakeDirView2 + '.json')) -ceq $metaShaFake2)) 'case2: .git-directory view untouched'
    Assert-True ((Test-Path -LiteralPath ($metaOnly2 + '.json')) -and (-not (Test-Path -LiteralPath $metaOnly2))) 'case2: orphan metadata untouched'
    Assert-True ((Test-Path -LiteralPath $userWt) -and ((Invoke-TestGit $userWt @('rev-parse', 'HEAD')).StdOut.Trim() -ceq $fx2.Head)) 'case2: user worktree outside pool untouched'
    Assert-ContainsIgnoreCase (Convert-GitPathsForCompare (Invoke-TestGit $fx2.Repo @('worktree', 'list', '--porcelain')).StdOut) $userWt 'case2: user worktree still registered'
    Assert-True ((Test-Path -LiteralPath $outsideView) -and (Test-Path -LiteralPath ($outsideView + '.json'))) 'case2: outside copy untouched'
    Assert-True ((Test-Path -LiteralPath $chatView) -and (Test-Path -LiteralPath (Join-Path $chatView '.git'))) 'case2: old Chat worktree untouched'
    Assert-ContainsIgnoreCase (Convert-GitPathsForCompare (Invoke-TestGit $fx2.Repo @('worktree', 'list', '--porcelain')).StdOut) $chatView 'case2: old Chat worktree still registered'
    Assert-True (Test-Path -LiteralPath (Join-Path $chatBases 'keep.txt')) 'case2: workspace-views/bases untouched'

    # ---------------------------------------------------------------
    # Case 3: staged, unstaged, untracked, ignored, unmerged-like changes.
    # ---------------------------------------------------------------
    $fx3 = New-Fixture 'dirty-states'
    $dirtyStaged = Add-LegacyView $fx3 'a000000001'
    $dirtyUnstaged = Add-LegacyView $fx3 'a000000002'
    $dirtyUntracked = Add-LegacyView $fx3 'a000000003'
    $dirtyIgnored = Add-LegacyView $fx3 'a000000004'
    [System.IO.File]::WriteAllText((Join-Path $dirtyStaged.View 'tracked.txt'), "staged`n", $script:Utf8)
    [void](Invoke-TestGit $dirtyStaged.View @('add', 'tracked.txt'))
    [System.IO.File]::WriteAllText((Join-Path $dirtyUnstaged.View 'tracked.txt'), "unstaged`n", $script:Utf8)
    [System.IO.File]::WriteAllText((Join-Path $dirtyUntracked.View 'new-file.txt'), 'untracked', $script:Utf8)
    New-Item -ItemType Directory -Path (Join-Path $dirtyIgnored.View 'ignored-dir') -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $dirtyIgnored.View 'ignored-dir\cache.ign'), 'ignored', $script:Utf8)
    $snapshot3 = Get-TreeSnapshot $fx3.Root
    $exec3 = Invoke-RetireScript -DataRoot $fx3.Data -Execute
    Assert-OutputLine $exec3 'BLOCKED|a000000001|reason=dirty-staged|' 'case3: staged change blocked'
    Assert-OutputLine $exec3 'BLOCKED|a000000002|reason=dirty-unstaged|' 'case3: unstaged change blocked'
    Assert-OutputLine $exec3 'BLOCKED|a000000003|reason=dirty-untracked|' 'case3: untracked file blocked'
    Assert-OutputLine $exec3 'BLOCKED|a000000004|reason=dirty-ignored|' 'case3: ignored nested file blocked'
    Assert-True ($exec3.ExitCode -eq 0) 'case3: execute with only blocked items exit 0'
    Assert-True ((Get-TreeSnapshot $fx3.Root) -ceq $snapshot3) 'case3: execute leaves dirty views, admin dirs and metadata unchanged'

    # ---------------------------------------------------------------
    # Case 4: links/reparse points (inside view, view junction, pool link).
    # ---------------------------------------------------------------
    $fx4 = New-Fixture 'links'
    $linkedView = Add-LegacyView $fx4 'b000000001'
    $linkTarget = Join-Path $fx4.Root 'link-target'
    New-Item -ItemType Directory -Path $linkTarget -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $linkTarget 'outside.txt'), 'do not delete', $script:Utf8)
    $insideLink = Join-Path $linkedView.View 'linked-dir'
    New-Junction $insideLink $linkTarget
    $realWt = Join-Path $fx4.Root 'real-detached-wt'
    [void](Invoke-TestGit $fx4.Repo @('worktree', 'add', '--detach', '--', $realWt, $fx4.Head))
    $realAdmin = Get-AdminDir $realWt
    $junctionView = Join-Path $fx4.Views 'b000000002'
    New-Junction $junctionView $realWt
    Write-JsonText ($junctionView + '.json') (New-LegacyRecord $fx4 $junctionView $realAdmin $fx4.Head)
    $snapshot4 = Get-TreeSnapshot $fx4.Root
    $exec4 = Invoke-RetireScript -DataRoot $fx4.Data -Execute
    Assert-OutputLine $exec4 'BLOCKED|b000000001|reason=link|' 'case4: link inside view tree blocked'
    Assert-OutputLine $exec4 'BLOCKED|b000000002|reason=link|' 'case4: junction view path blocked'
    Assert-True ($exec4.ExitCode -eq 0) 'case4: execute with links exit 0 (blocked only)'
    Assert-True ((Get-TreeSnapshot $fx4.Root) -ceq $snapshot4) 'case4: link fixtures left completely unchanged'
    Assert-True (Test-Path -LiteralPath (Join-Path $linkTarget 'outside.txt')) 'case4: junction target outside view preserved'
    Assert-True (Test-Path -LiteralPath $realWt) 'case4: real worktree behind junction preserved'

    # Pool root junction is refused before scanning anything.
    $fx4b = New-Fixture 'pool-link'
    $poolLinkView = Add-LegacyView $fx4b 'b000000003'
    $linkedPool = Join-Path $fx4b.Root 'pool-junction'
    New-Junction $linkedPool $fx4b.Pool
    $fx4bData = Join-Path $fx4b.Root 'data2'
    New-Item -ItemType Directory -Path $fx4bData | Out-Null
    Write-JsonText (Join-Path $fx4bData 'workspace-root.json') ([ordered]@{ root = $linkedPool })
    $snapshot4b = Get-TreeSnapshot $fx4b.Root
    $res4b = Invoke-RetireScript -DataRoot $fx4bData -Execute
    Assert-True ($res4b.ExitCode -eq 2) 'case4b: linked pool root refused with exit 2'
    Assert-Contains $res4b.Output 'ERROR|' 'case4b: linked pool root reports ERROR'
    Assert-True ((Get-TreeSnapshot $fx4b.Root) -ceq $snapshot4b) 'case4b: linked pool fixture untouched'
    Assert-True (Test-Path -LiteralPath $poolLinkView.View) 'case4b: view behind linked pool untouched'

    # ---------------------------------------------------------------
    # Case 5: registration/ownership tampering is never trusted.
    # ---------------------------------------------------------------
    $fx5 = New-Fixture 'ownership-tamper'
    $backlinkView = Add-LegacyView $fx5 'c000000001'
    $wrongBacklink = Join-Path $fx5.Views 'ffffffffff\.git'
    Write-FileTextForce (Join-Path $backlinkView.Admin 'gitdir') $wrongBacklink

    $sourceView = Add-LegacyView $fx5 'c000000002'
    # Point sourceGit to a different valid-looking Git dir (the view's own admin) -> source-git-mismatch.
    $sourceRecord = New-LegacyRecord $fx5 $sourceView.View $sourceView.Admin $fx5.Head
    $sourceRecord.sourceGit = $sourceView.Admin
    Write-JsonText $sourceView.Meta $sourceRecord

    $ownedGitView = Join-Path $fx5.Views 'c000000003'
    [void](Invoke-TestGit $fx5.Repo @('worktree', 'add', '--detach', '--', $ownedGitView, $fx5.Head))
    $ownedAdmin = Get-AdminDir $ownedGitView
    $evilAdmin = Join-Path $fx5.Views 'evil-admin'
    New-Item -ItemType Directory -Path $evilAdmin -Force | Out-Null
    Write-FileTextForce (Join-Path $ownedGitView '.git') ('gitdir: ' + $evilAdmin)
    Write-JsonText ($ownedGitView + '.json') (New-LegacyRecord $fx5 $ownedGitView $evilAdmin $fx5.Head)

    $wrongDirView = Add-LegacyView $fx5 'c000000004'
    $wrongDirRecord = New-LegacyRecord $fx5 $wrongDirView.View (Join-Path $fx5.Repo '.git\worktrees\other') $fx5.Head
    Write-JsonText $wrongDirView.Meta $wrongDirRecord

    $mismatchView = Add-LegacyView $fx5 'c000000005' -Mutate {
        param($record, $view, $admin)
        $record.identity.viewRoot = Join-Path $view '..\c000000099'
    }
    $snapshot5 = Get-TreeSnapshot $fx5.Root
    $exec5 = Invoke-RetireScript -DataRoot $fx5.Data -Execute
    Assert-OutputLine $exec5 'BLOCKED|c000000001|reason=backlink-mismatch|' 'case5: admin gitdir backlink mismatch blocked'
    Assert-OutputLine $exec5 'BLOCKED|c000000002|reason=source-git-mismatch|' 'case5: metadata sourceGit mismatch blocked'
    Assert-OutputLine $exec5 'BLOCKED|c000000003|reason=view-owned-git|' 'case5: view-owned admin dir blocked'
    Assert-OutputLine $exec5 'BLOCKED|c000000004|reason=git-directory-mismatch|' 'case5: metadata gitDirectory mismatch blocked'
    Assert-OutputLine $exec5 'BLOCKED|c000000005|reason=metadata-view-mismatch|' 'case5: metadata viewRoot mismatch blocked'
    Assert-True ($exec5.ExitCode -eq 0) 'case5: tampered ownership items are blocked, not failed'
    Assert-True ((Get-TreeSnapshot $fx5.Root) -ceq $snapshot5) 'case5: all tampered ownership fixtures untouched'

    # ---------------------------------------------------------------
    # Case 6: worktree lock, git lock/progress markers, execution lease, pool lock.
    # ---------------------------------------------------------------
    $fx6 = New-Fixture 'locks'
    $lockedView = Add-LegacyView $fx6 'd000000001'
    [void](Invoke-TestGit $fx6.Repo @('worktree', 'lock', '--reason', 'test-lock', '--', $lockedView.View))
    $indexLockView = Add-LegacyView $fx6 'd000000002'
    [System.IO.File]::WriteAllText((Join-Path $indexLockView.Admin 'index.lock'), 'lock', $script:Utf8)
    $leaseView = Add-LegacyView $fx6 'd000000003'
    [System.IO.File]::WriteAllText(($leaseView.View + '.exec-lease'), 'lease', $script:Utf8)
    $mergeView = Add-LegacyView $fx6 'd000000004'
    [System.IO.File]::WriteAllText((Join-Path $mergeView.Admin 'MERGE_HEAD'), $fx6.Head, $script:Utf8)
    $snapshot6 = Get-TreeSnapshot $fx6.Root
    $exec6 = Invoke-RetireScript -DataRoot $fx6.Data -Execute
    Assert-OutputLine $exec6 'BLOCKED|d000000001|reason=locked|' 'case6: git worktree lock blocked'
    Assert-OutputLine $exec6 'BLOCKED|d000000002|reason=locked|' 'case6: index.lock blocked'
    Assert-OutputLine $exec6 'BLOCKED|d000000003|reason=execution-lease|' 'case6: execution lease sibling blocked'
    Assert-OutputLine $exec6 'BLOCKED|d000000004|reason=git-in-progress|' 'case6: in-progress Git state blocked'
    Assert-True ($exec6.ExitCode -eq 0) 'case6: locked views reported blocked'
    Assert-True ((Get-TreeSnapshot $fx6.Root) -ceq $snapshot6) 'case6: locked/progress fixtures untouched'

    $fx6b = New-Fixture 'pool-lock'
    $poolLockView = Add-LegacyView $fx6b 'd000000005'
    $poolLockPath = Join-Path $fx6b.Pool 'workspace.lock'
    $lockStream = [System.IO.FileStream]::new($poolLockPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    try {
        $res6b = Invoke-RetireScript -DataRoot $fx6b.Data -Execute
        Assert-True ($res6b.ExitCode -eq 2) 'case6b: held pool lock refuses execution'
        Assert-Contains $res6b.Output 'ERROR|' 'case6b: held pool lock reported as ERROR'
        Assert-True (Test-Path -LiteralPath $poolLockView.View) 'case6b: view untouched while pool lock held'
    }
    finally { $lockStream.Dispose() }
    $exec6b = Invoke-RetireScript -DataRoot $fx6b.Data -Execute
    Assert-True ($exec6b.ExitCode -eq 0) 'case6b: released pool lock allows removal'
    Assert-OutputLine $exec6b 'REMOVED|d000000005|reason=ok|' 'case6b: view removed after lock released'

    # ---------------------------------------------------------------
    # Case 7: HEAD drift, unique commits, unreachable reflog entries, branch worktree.
    # ---------------------------------------------------------------
    $fx7 = New-Fixture 'head-and-commits'
    $headMismatch = Add-LegacyView $fx7 'e000000001'
    $newMainHead = New-RepoCommit $fx7 'second.txt' "second`n"
    $mismatchRecord = New-LegacyRecord $fx7 $headMismatch.View $headMismatch.Admin $newMainHead
    Write-JsonText $headMismatch.Meta $mismatchRecord

    $uniqueCommitView = Add-LegacyView $fx7 'e000000002'
    [void](Invoke-TestGit $uniqueCommitView.View @('-c', 'user.name=Retire Test', '-c', 'user.email=retire@example.invalid', 'commit', '--allow-empty', '-qm', 'unique'))
    $uniqueOid = (Invoke-TestGit $uniqueCommitView.View @('rev-parse', 'HEAD')).StdOut.Trim()
    $uniqueRecord = New-LegacyRecord $fx7 $uniqueCommitView.View $uniqueCommitView.Admin $uniqueOid
    Write-JsonText $uniqueCommitView.Meta $uniqueRecord

    $reflogView = Add-LegacyView $fx7 'e000000003'
    [void](Invoke-TestGit $reflogView.View @('-c', 'user.name=Retire Test', '-c', 'user.email=retire@example.invalid', 'commit', '--allow-empty', '-qm', 'temporary unique'))
    [void](Invoke-TestGit $reflogView.View @('reset', '--hard', '-q', $fx7.Head))

    $branchView7 = Add-LegacyView $fx7 'e000000004' -Branch
    $snapshot7 = Get-TreeSnapshot $fx7.Root
    $exec7 = Invoke-RetireScript -DataRoot $fx7.Data -Execute
    Assert-OutputLine $exec7 'BLOCKED|e000000001|reason=head-mismatch|' 'case7: HEAD/baseCommit mismatch blocked'
    Assert-OutputLine $exec7 'BLOCKED|e000000002|reason=unique-commit|' 'case7: unreachable unique commit blocked'
    Assert-OutputLine $exec7 'BLOCKED|e000000003|reason=unique-commit|' 'case7: unreachable reflog commit blocked'
    Assert-OutputLine $exec7 'BLOCKED|e000000004|reason=head-not-detached|' 'case7: branch worktree blocked'
    Assert-True ($exec7.ExitCode -eq 0) 'case7: head/commit safety blocks are not failures'
    Assert-True ((Get-TreeSnapshot $fx7.Root) -ceq $snapshot7) 'case7: head/commit fixtures untouched'

    # ---------------------------------------------------------------
    # Case 8: legacy provider variants, corrupt metadata, pool boundary, and env default.
    # ---------------------------------------------------------------
    $fx8 = New-Fixture 'metadata-and-boundary'
    $eligible8 = Add-LegacyView $fx8 'f000000001'
    $refsView = Join-Path $fx8.Views 'f000000002'
    New-Item -ItemType Directory -Path $refsView -Force | Out-Null
    $refsRecord = New-LegacyRecord $fx8 $refsView (Join-Path $refsView '.git') $fx8.Head
    $refsRecord.provider = 'refs'
    Write-JsonText ($refsView + '.json') $refsRecord
    $starryView = Join-Path $fx8.Views 'f000000003'
    New-Item -ItemType Directory -Path (Join-Path $starryView '.git') -Force | Out-Null
    $starryRecord = New-LegacyRecord $fx8 $starryView (Join-Path $starryView '.git') $fx8.Head
    $starryRecord.provider = 'starry'
    Write-JsonText ($starryView + '.json') $starryRecord
    $corruptView = Join-Path $fx8.Views 'f000000004'
    New-Item -ItemType Directory -Path $corruptView -Force | Out-Null
    [System.IO.File]::WriteAllText(($corruptView + '.json'), '{not valid json', $script:Utf8)
    $notReadyView = Add-LegacyView $fx8 'f000000005' -Mutate {
        param($record, $view, $admin)
        $record.ready = $false
    }
    $execIntentView = Add-LegacyView $fx8 'f000000006' -Mutate {
        param($record, $view, $admin)
        $record.requiresSessionExecution = $true
    }
    $historyView = Add-LegacyView $fx8 'f000000007' -Mutate {
        param($record, $view, $admin)
        $record.historyStoreKey = 'store-key'
    }
    $chatGuid8 = [Guid]::NewGuid().ToString('N')
    $chatDir8 = Join-Path $fx8.Data ('workspace-views\' + $chatGuid8)
    New-Item -ItemType Directory -Path $chatDir8 -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $chatDir8 'marker.txt'), 'legacy chat', $script:Utf8)
    $starrySha8 = Get-FileSha ($starryView + '.json')
    $snapshot8 = Get-TreeSnapshot $fx8.Root
    $envList8 = Invoke-RetireScript -DataRoot $fx8.Data -UseEnvOnly
    Assert-True ($envList8.ExitCode -eq 0) 'case8: FUFUCODE_DATA_ROOT default resolution exit 0'
    Assert-OutputLine $envList8 'BLOCKED|f000000002|reason=not-git-worktree|' 'case8: legacy refs provider reported but not processed'
    Assert-NotContains $envList8.Output '|f000000003|' 'case8: current starry provider ignored by legacy tool'
    Assert-OutputLine $envList8 'BLOCKED|f000000004|reason=invalid-metadata|' 'case8: corrupt metadata blocked'
    Assert-OutputLine $envList8 'BLOCKED|f000000005|reason=metadata-not-ready|' 'case8: not-ready record blocked'
    Assert-OutputLine $envList8 'BLOCKED|f000000006|reason=execution-intent|' 'case8: execution intent record blocked'
    Assert-OutputLine $envList8 'BLOCKED|f000000007|reason=not-git-worktree|' 'case8: historyStoreKey record blocked'
    Assert-OutputLine $envList8 ("BLOCKED|{0}|reason=not-pool-views|" -f $chatGuid8) 'case8: old Chat folder reported only'
    Assert-OutputLine $envList8 'ELIGIBLE|f000000001|reason=ok|' 'case8: clean managed legacy view eligible via FUFUCODE_DATA_ROOT'
    Assert-True ((Get-TreeSnapshot $fx8.Root) -ceq $snapshot8) 'case8: list via FUFUCODE_DATA_ROOT changes nothing'

    $exec8 = Invoke-RetireScript -DataRoot $fx8.Data -Execute
    Assert-True ($exec8.ExitCode -eq 0) 'case8: execute removes only eligible and leaves the rest'
    Assert-OutputLine $exec8 'REMOVED|f000000001|reason=ok|' 'case8: eligible view removed amid blocked variants'
    Assert-True (-not (Test-Path -LiteralPath $eligible8.View)) 'case8: eligible view gone'
    Assert-True ((Test-Path -LiteralPath $refsView) -and (Test-Path -LiteralPath ($refsView + '.json'))) 'case8: refs legacy view untouched'
    Assert-True ((Test-Path -LiteralPath $starryView) -and ((Get-FileSha ($starryView + '.json')) -ceq $starrySha8)) 'case8: starry view untouched'
    Assert-True ((Test-Path -LiteralPath $corruptView) -and (Test-Path -LiteralPath ($corruptView + '.json'))) 'case8: corrupt metadata fixture untouched'
    Assert-True ((Test-Path -LiteralPath $notReadyView.View) -and (Test-Path -LiteralPath $execIntentView.View) -and (Test-Path -LiteralPath $historyView.View)) 'case8: blocked metadata views untouched'
    Assert-True ((Test-Path -LiteralPath $chatDir8) -and (Test-Path -LiteralPath (Join-Path $chatDir8 'marker.txt'))) 'case8: old Chat folder untouched'
    Assert-True ((Test-Path -LiteralPath (Join-Path $refsView '.git')) -eq $false) 'case8: refs fixture was never given a worktree admin'

    # Store binding mismatch must refuse the entire untrusted pool.
    $fx8b = New-Fixture 'store-mismatch'
    $mismatchView8b = Add-LegacyView $fx8b 'f000000008'
    Write-JsonText (Join-Path $fx8b.Pool 'store.json') (Join-Path $fx8b.Root 'other-data-root')
    $snapshot8b = Get-TreeSnapshot $fx8b.Root
    $res8b = Invoke-RetireScript -DataRoot $fx8b.Data -Execute
    Assert-True ($res8b.ExitCode -eq 2) 'case8b: pool store binding mismatch refused with exit 2'
    Assert-Contains $res8b.Output 'ERROR|' 'case8b: store mismatch reports ERROR'
    Assert-True ((Get-TreeSnapshot $fx8b.Root) -ceq $snapshot8b) 'case8b: foreign-bound pool untouched'
    Assert-True (Test-Path -LiteralPath $mismatchView8b.View) 'case8b: view inside foreign-bound pool untouched'

    # ---------------------------------------------------------------
    # Case 9: submodule worktrees are never auto-removed.
    # ---------------------------------------------------------------
    $fx9 = New-Fixture 'submodule'
    $subRepo = Join-Path $fx9.Root 'sub-repo'
    New-Item -ItemType Directory -Path $subRepo | Out-Null
    [void](Invoke-TestGit $subRepo @('init', '-q', '--template=', '--initial-branch=main'))
    [void](Invoke-TestGit $subRepo @('config', 'user.name', 'Retire Test'))
    [void](Invoke-TestGit $subRepo @('config', 'user.email', 'retire@example.invalid'))
    [System.IO.File]::WriteAllText((Join-Path $subRepo 'sub.txt'), "sub`n", $script:Utf8)
    [void](Invoke-TestGit $subRepo @('add', '-A'))
    [void](Invoke-TestGit $subRepo @('commit', '-qm', 'sub base'))
    [void](Invoke-TestGit $fx9.Repo @('-c', 'protocol.file.allow=always', 'submodule', 'add', $subRepo, 'sub'))
    [void](Invoke-TestGit $fx9.Repo @('commit', '-qm', 'add submodule'))
    $fx9Head = (Invoke-TestGit $fx9.Repo @('rev-parse', 'HEAD')).StdOut.Trim()
    $subView = Join-Path $fx9.Views 'aa00000001'
    [void](Invoke-TestGit $fx9.Repo @('worktree', 'add', '--detach', '--', $subView, $fx9Head))
    $subAdmin = Get-AdminDir $subView
    Write-JsonText ($subView + '.json') (New-LegacyRecord $fx9 $subView $subAdmin $fx9Head)
    $snapshot9 = Get-TreeSnapshot $fx9.Root
    $exec9 = Invoke-RetireScript -DataRoot $fx9.Data -Execute
    Assert-OutputLine $exec9 'BLOCKED|aa00000001|reason=submodule|' 'case9: worktree containing a submodule blocked'
    Assert-True ($exec9.ExitCode -eq 0) 'case9: submodule block is not a failure'
    Assert-True ((Get-TreeSnapshot $fx9.Root) -ceq $snapshot9) 'case9: submodule fixture untouched'

    # ---------------------------------------------------------------
    # Case 10: assume-unchanged / skip-worktree hidden modifications are never removed.
    # ---------------------------------------------------------------
    $fx10 = New-Fixture 'hidden-index-flags'
    $assumeView = Add-LegacyView $fx10 'ac00000001'
    $skipView = Add-LegacyView $fx10 'ac00000002'
    $skipCleanView = Add-LegacyView $fx10 'ac00000003'
    [System.IO.File]::WriteAllText((Join-Path $assumeView.View 'tracked.txt'), "hidden-assume`n", $script:Utf8)
    [void](Invoke-TestGit $assumeView.View @('update-index', '--assume-unchanged', 'tracked.txt'))
    [System.IO.File]::WriteAllText((Join-Path $skipView.View 'tracked.txt'), "hidden-skip`n", $script:Utf8)
    [void](Invoke-TestGit $skipView.View @('update-index', '--skip-worktree', 'tracked.txt'))
    [void](Invoke-TestGit $skipCleanView.View @('update-index', '--skip-worktree', 'tracked.txt'))
    Assert-True ((Invoke-TestGit $assumeView.View @('status', '--porcelain')).StdOut.Trim() -eq '') 'case10: assume-unchanged fixture is invisible to ordinary git status'
    Assert-True ((Invoke-TestGit $skipView.View @('status', '--porcelain')).StdOut.Trim() -eq '') 'case10: skip-worktree fixture is invisible to ordinary git status'
    $snapshot10 = Get-TreeSnapshot $fx10.Root
    $exec10 = Invoke-RetireScript -DataRoot $fx10.Data -Execute
    Assert-OutputLine $exec10 'BLOCKED|ac00000001|reason=assume-unchanged|' 'case10: assume-unchanged hidden change blocked'
    Assert-OutputLine $exec10 'BLOCKED|ac00000002|reason=skip-worktree|' 'case10: skip-worktree hidden change blocked'
    Assert-OutputLine $exec10 'BLOCKED|ac00000003|reason=skip-worktree|' 'case10: flagged entry blocked when context is uncertain'
    Assert-True ($exec10.ExitCode -eq 0) 'case10: hidden index flag blocks are not failures'
    Assert-True ((Get-TreeSnapshot $fx10.Root) -ceq $snapshot10) 'case10: hidden-index fixtures untouched (no accidental removal)'

    # ---------------------------------------------------------------
    # Case 11: static guard - no fixed-drive probing in the retirement script.
    # ---------------------------------------------------------------
    $scriptText = [System.IO.File]::ReadAllText($script:TargetScript)
    foreach ($forbidden in @('GetDrives', 'DriveInfo', 'Get-PSDrive', 'Get-Volume', '--force', 'prune')) {
        Assert-True (-not $scriptText.Contains($forbidden, [System.StringComparison]::OrdinalIgnoreCase)) ('case11: retirement script does not use ' + $forbidden)
    }
    Assert-True ($scriptText.Contains('workspace-root.json') -and $scriptText.Contains('workspace.lock')) 'case11: script reads verified real WorkspacePool paths'
}
finally {
    try {
        Remove-TestTree $script:TestRoot
        if (Test-Path -LiteralPath $script:TestRoot) { throw ('清理后目录仍存在：' + $script:TestRoot) }
    }
    catch {
        $cleanupError = $_.Exception.Message
    }
}

if ($null -ne $cleanupError) {
    Write-Host ('FAIL cleanup: ' + $cleanupError)
    exit 1
}
Write-Host ('retire-legacy-workspaces tests passed: ' + $script:Passed + ' assertions; temp root removed')
exit 0
