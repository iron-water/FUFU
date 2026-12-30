#requires -Version 7.0
<#
.SYNOPSIS
    Read-only report (default) and opt-in retirement of legacy FuFuCode Git worktree views.

.DESCRIPTION
    Old provider "git" created worktrees under <pool>\v\<10-hex-id> with sibling <view>.json.
    Without -Execute nothing changes. With -Execute, plain `git worktree remove` (no forcing,
    no stale-registration cleanup) runs only after proving:
      * a FuFuCode pool bound to DataRoot by store.json (Views=<pool>\v); an explicit root in
        workspace-root.json is the only root considered (no other drive/fallback is probed;
        this script has no fixed-drive enumeration);
      * metadata is a legacy provider="git", ready WorkspaceRecord matching viewRoot/baseCommit,
        with no execution intent/history store;
      * real bidirectional Git ownership: view .git file <-> admin gitdir backlink, admin dir
        directly under <common>\worktrees, commondir matches metadata sourceGit, and
        `git worktree list --porcelain` reports exactly one detached entry at baseCommit;
      * clean state: no linked/reparse path (pool, view, git dirs or view tree), no worktree or
        Git lock/in-progress markers, no pool workspace.lock holder, no .exec-lease, no
        submodule, no assume-unchanged/skip-worktree index flags, no staged/unstaged/untracked/
        ignored/unmerged files; HEAD is reachable from a ref.
    Everything else is BLOCKED and untouched. Records, owner files and other data are never
    modified or deleted; view-local Git configuration is never trusted.
    Real WorkspacePool usage verified: Views=Root/v, options=workspace-root.json, owner=store.json,
    lock=FileShare.None on <Root>\workspace.lock (checked read-only here, never created/written).

.PARAMETER DataRoot
    FuFuCode data root; default $env:FUFUCODE_DATA_ROOT then %LOCALAPPDATA%\FuFuCode.
.PARAMETER Execute
    Perform `git worktree remove` for verified eligible views. Otherwise strictly read-only.
.NOTES
    Exit: 0 done (BLOCKED allowed), 1 removal failed, 2 unsafe/invalid input or busy/foreign pool.
#>
[CmdletBinding()]
param([string]$DataRoot, [switch]$Execute)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$script:Win = [OperatingSystem]::IsWindows()
$script:Cmp = if ($script:Win) { [StringComparer]::OrdinalIgnoreCase } else { [StringComparer]::Ordinal }
$script:Utf8 = [System.Text.UTF8Encoding]::new($false, $true)
$script:Null = if ($script:Win) { 'NUL' } else { '/dev/null' }
$script:Cwd = $null

class Blocked : System.Exception {
    [string]$Code
    Blocked([string]$code, [string]$message) : base($message) { $this.Code = $code }
}
class Row {
    [string]$Id; [string]$Path; [string]$State = 'BLOCKED'
    [System.Collections.Generic.List[string]]$Why; [string]$Detail = ''; [string]$Hash = ''; [string]$Admin = ''; [string]$Common = ''
    Row([string]$id, [string]$path) { $this.Id = $id; $this.Path = $path; $this.Why = [System.Collections.Generic.List[string]]::new() }
    [void] Add([string]$code) { if (-not [string]::IsNullOrWhiteSpace($code) -and -not $this.Why.Contains($code)) { $this.Why.Add($code) } }
}

function Fail([string]$Code, [string]$Message = '') { throw [Blocked]::new($Code, $(if ([string]::IsNullOrWhiteSpace($Message)) { $Code } else { $Message })) }
function Full([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path.IndexOf([char]0) -ge 0) { throw [System.ArgumentException]::new('invalid path') }
    $p = $Path
    if ($script:Win) { $p = $p.Replace('/', '\'); if ($p.StartsWith('\\')) { throw [System.ArgumentException]::new('UNC/device rejected') } }
    if (-not [System.IO.Path]::IsPathFullyQualified($p)) { throw [System.ArgumentException]::new('relative path: ' + $Path) }
    $f = [System.IO.Path]::GetFullPath($p); $root = [System.IO.Path]::GetPathRoot($f)
    if ($script:Win -and $root -notmatch '^[A-Za-z]:\\$') { throw [System.ArgumentException]::new('bad volume: ' + $root) }
    if ($f.Length -gt $root.Length) { $f = $f.TrimEnd([char[]]@('\', '/')) }
    return $f
}
function Same([string]$A, [string]$B) { try { return $script:Cmp.Equals((Full $A), (Full $B)) } catch { return $false } }
function Under([string]$Child, [string]$Parent) {
    $c = Full $Child; $p = Full $Parent
    if ($script:Cmp.Equals($c, $p)) { return $true }
    $rel = [System.IO.Path]::GetRelativePath($p, $c)
    return -not [System.IO.Path]::IsPathRooted($rel) -and $rel -ne '..' -and -not $rel.StartsWith('..' + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::Ordinal)
}
function ChildOf([string]$Child, [string]$Parent) { return Same ([System.IO.Path]::GetDirectoryName((Full $Child))) (Full $Parent) }
function Info([string]$Path) {
    try { return Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    catch {
        $e = $_.Exception
        if ($e -is [System.Management.Automation.ItemNotFoundException] -or $e -is [System.IO.FileNotFoundException] -or $e -is [System.IO.DirectoryNotFoundException]) { return $null }
        throw
    }
}
function IsLink($Item) { return $null -ne $Item -and ((($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) -or ($null -ne $Item.LinkTarget)) }
function NoLinks([string]$Path) {
    $c = Full $Path
    while ($true) {
        if (IsLink (Info $c)) { throw [System.IO.IOException]::new('link in path: ' + $c) }
        $parent = [System.IO.Path]::GetDirectoryName($c)
        if ([string]::IsNullOrEmpty($parent) -or (Same $parent $c)) { break }
        $c = $parent
    }
}
function ReadText([string]$Path, [int]$MaxBytes = 65536) {
    $it = Info $Path
    if ($null -eq $it) { Fail 'missing' $Path }
    if ($it.PSIsContainer) { Fail 'not-a-file' $Path }
    if (IsLink $it) { Fail 'link' $Path }
    if ([long]$it.Length -gt $MaxBytes) { Fail 'too-large' $Path }
    try { $text = $script:Utf8.GetString([System.IO.File]::ReadAllBytes($Path)) } catch { Fail 'bad-encoding' $Path }
    if ($text.IndexOf([char]0) -ge 0) { Fail 'nul-byte' $Path }
    return $text
}
function ReadLine([string]$Path, [int]$MaxBytes = 4096) {
    $t = (ReadText $Path $MaxBytes).TrimEnd("`r", "`n")
    if ($t.IndexOfAny([char[]]@("`r", "`n")) -ge 0) { Fail 'multiline' $Path }
    return $t
}
function ResolvePtr([string]$Raw, [string]$Base) {
    if ([string]::IsNullOrWhiteSpace($Raw) -or $Raw.IndexOfAny([char[]]@("`r", "`n", [char]0)) -ge 0) { throw [System.IO.InvalidDataException]::new('bad pointer') }
    $p = if ($script:Win) { $Raw.Replace('/', '\') } else { $Raw }
    if ([System.IO.Path]::IsPathFullyQualified($p)) { return Full $p }
    return Full ([System.IO.Path]::Combine($Base, $p))
}
function RequireDir([string]$Path, [string]$MissingCode) {
    $it = Info $Path
    if ($null -eq $it -or -not $it.PSIsContainer) { Fail $MissingCode $Path }
    if (IsLink $it) { Fail 'link' $Path }
    try { NoLinks $Path } catch [System.IO.IOException] { Fail 'link' $Path }
}
function Sha256([byte[]]$Bytes) { return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant() }
function Field($Record, [string]$Name) {
    if ($null -eq $Record -or $Record -isnot [System.Collections.IDictionary]) { return $null }
    $key = $null
    foreach ($k in $Record.Keys) {
        if ([string]::Equals([string]$k, $Name, [System.StringComparison]::OrdinalIgnoreCase)) { if ($null -ne $key) { return $null }; $key = $k }
    }
    if ($null -eq $key) { return $null }
    return ,$Record[$key]
}
function Str($Record, [string]$Name) {
    $v = Field $Record $Name
    if ($v -isnot [string] -or [string]::IsNullOrWhiteSpace($v)) { Fail 'invalid-metadata' ('field ' + $Name) }
    return [string]$v
}
function PathStr($Record, [string]$Name) {
    $v = Str $Record $Name
    try { return Full $v } catch { Fail 'invalid-metadata' ('path ' + $Name) }
}

# Git is always run from the neutral data root with inherited GIT_* removed, system/global
# config disabled, optional locks disabled, hooks/fsmonitor/pager disabled, never from the view.
function InvokeGit([string[]]$Arguments, [int]$TimeoutMs = 120000) {
    if ([string]::IsNullOrWhiteSpace($script:Cwd)) { throw [System.InvalidOperationException]::new('cwd not set') }
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = 'git'; $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false); $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = $script:Cwd
    foreach ($a in $Arguments) { [void]$psi.ArgumentList.Add([string]$a) }
    foreach ($k in @($psi.Environment.Keys)) { if ($k.StartsWith('GIT_', [System.StringComparison]::OrdinalIgnoreCase)) { [void]$psi.Environment.Remove($k) } }
    $psi.Environment['GIT_CONFIG_NOSYSTEM'] = '1'; $psi.Environment['GIT_CONFIG_GLOBAL'] = $script:Null
    $psi.Environment['GIT_TERMINAL_PROMPT'] = '0'; $psi.Environment['GIT_OPTIONAL_LOCKS'] = '0'
    $p = [System.Diagnostics.Process]::Start($psi)
    try {
        $p.StandardInput.Close(); $outTask = $p.StandardOutput.ReadToEndAsync(); $errTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($TimeoutMs)) { try { $p.Kill($true) } catch { }; throw [System.TimeoutException]::new('git timed out') }
        return [pscustomobject]@{ Code = $p.ExitCode; Out = $outTask.GetAwaiter().GetResult(); Err = $errTask.GetAwaiter().GetResult() }
    } finally { $p.Dispose() }
}
function GitDir([string]$GitDir, [string]$WorkTree, [string[]]$Command) {
    $a = [System.Collections.Generic.List[string]]::new()
    foreach ($x in @('--no-pager', '--no-optional-locks', '-c', ('core.hooksPath=' + $script:Null), '-c', 'core.fsmonitor=false',
        '-c', 'core.pager=cat', '-c', 'core.longpaths=true', ('--git-dir=' + $GitDir))) { $a.Add($x) }
    if (-not [string]::IsNullOrWhiteSpace($WorkTree)) { $a.Add('--work-tree=' + $WorkTree) }
    foreach ($x in $Command) { $a.Add($x) }
    $r = InvokeGit $a.ToArray()
    if ($r.Code -ne 0) { Fail 'git-verification-failed' $r.Err.Trim() }
    return $r.Out
}
function AssertReachable([string]$CommonDir, [string]$Commit) {
    $out = GitDir $CommonDir $null @('for-each-ref', ('--contains=' + $Commit), '--count=1', '--format=%(refname)')
    if ([string]::IsNullOrWhiteSpace($out)) { Fail 'unique-commit' $Commit }
}

function Test-Candidate([string]$Id, [string]$ViewPath, [string]$MetaPath, [string]$ViewsPath) {
    $row = [Row]::new($Id, $ViewPath)
    try {
        if (-not (ChildOf $ViewPath $ViewsPath)) { Fail 'not-in-pool-views' $ViewPath }
        $mi = Info $MetaPath
        if ($null -eq $mi) { Fail 'no-metadata' $MetaPath }
        if ($mi.PSIsContainer -or (IsLink $mi)) { Fail 'link' $MetaPath }
        if ([long]$mi.Length -gt 1048576) { Fail 'invalid-metadata' 'metadata too large' }
        $bytes = [System.IO.File]::ReadAllBytes($MetaPath); $row.Hash = Sha256 $bytes
        try { $text = $script:Utf8.GetString($bytes); $record = $text | ConvertFrom-Json -AsHashtable -Depth 64 -ErrorAction Stop }
        catch { Fail 'invalid-metadata' 'json/encoding' }
        if ($record -isnot [System.Collections.IDictionary]) { Fail 'invalid-metadata' 'root' }

        $provider = Field $record 'provider'
        if ($provider -isnot [string]) { Fail 'invalid-metadata' 'provider' }
        if ($provider -cne 'git') {
            if ($provider -ceq 'refs' -or $provider -ceq 'snapshot') { Fail 'not-git-worktree' $provider }
            $row.State = 'IGNORE'; return $row
        }
        if ((Field $record 'ready') -isnot [bool]) { Fail 'invalid-metadata' 'ready' }
        if (-not [bool](Field $record 'ready')) { Fail 'metadata-not-ready' }
        $retired = Field $record 'retired'
        if ($null -ne $retired -and $retired -isnot [bool]) { Fail 'invalid-metadata' 'retired' }
        if ($retired -eq $true) { Fail 'metadata-retired' }
        if ($null -ne (Field $record 'historyStoreKey')) { Fail 'not-git-worktree' 'historyStoreKey' }
        $rs = Field $record 'requiresSessionExecution'
        if ($null -ne $rs -and $rs -isnot [bool]) { Fail 'invalid-metadata' 'requiresSessionExecution' }
        if ($rs -eq $true) { Fail 'execution-intent' }
        foreach ($name in @('executionProviderId', 'executionBinding', 'executionIntentProviderId')) {
            if ($null -ne (Field $record $name)) { Fail 'execution-intent' $name }
        }
        [void](Str $record 'host')

        $identity = Field $record 'identity'
        if ($identity -isnot [System.Collections.IDictionary]) { Fail 'invalid-metadata' 'identity' }
        if (-not (Same (PathStr $identity 'viewRoot') $ViewPath)) { Fail 'metadata-view-mismatch' }
        [void](Full (Str $identity 'projectPath'))
        $baseRaw = Str $identity 'baseCommit'
        if ($baseRaw -notmatch '^([0-9a-fA-F]{40}|[0-9a-fA-F]{64})$') { Fail 'invalid-base-commit' $baseRaw }
        $base = $baseRaw.ToLowerInvariant()

        $repository = PathStr $record 'repository'; $sourceGit = PathStr $record 'sourceGit'
        $mat = Field $record 'materialization'
        if ($mat -isnot [System.Collections.IDictionary]) { Fail 'invalid-metadata' 'materialization' }
        $metaAdmin = PathStr $mat 'gitDirectory'
        if ((Under $repository $ViewsPath) -or (Under $sourceGit $ViewsPath) -or (Under $metaAdmin $ViewsPath)) { Fail 'view-owned-git' }
        $deps = Field $record 'dependencies'
        if ($null -eq $deps -or $deps -isnot [System.Array]) { Fail 'invalid-metadata' 'dependencies' }

        $vi = Info $ViewPath
        if ($null -eq $vi) { Fail 'view-missing' $ViewPath }
        if (-not $vi.PSIsContainer) { Fail 'view-not-directory' $ViewPath }
        if (IsLink $vi) { Fail 'link' $ViewPath }
        try { NoLinks $ViewPath } catch [System.IO.IOException] { Fail 'link' $ViewPath }
        if ($null -ne (Info ($ViewPath + '.exec-lease'))) { Fail 'execution-lease' }

        $dotGit = Join-Path $ViewPath '.git'; $gi = Info $dotGit
        if ($null -eq $gi) { Fail 'missing-gitfile' $dotGit }
        if ($gi.PSIsContainer) { Fail 'not-linked-worktree' $dotGit }
        if (IsLink $gi) { Fail 'link' $dotGit }
        $gitLine = ReadLine $dotGit 65536
        if (-not $gitLine.StartsWith('gitdir: ', [System.StringComparison]::Ordinal)) { Fail 'gitfile-invalid' $dotGit }
        try { $admin = ResolvePtr $gitLine.Substring(8) $ViewPath } catch { Fail 'gitfile-invalid' $dotGit }
        if (Under $admin $ViewsPath) { Fail 'view-owned-git' $admin }
        RequireDir $admin 'admin-missing'
        if (-not (Same $admin $metaAdmin)) { Fail 'git-directory-mismatch' }

        try { $common = ResolvePtr (ReadLine (Join-Path $admin 'commondir')) $admin }
        catch [Blocked] { if ($_.Exception.Code -eq 'link') { throw }; Fail 'commondir-invalid' $admin }
        catch { Fail 'commondir-invalid' $admin }
        if (Under $common $ViewsPath) { Fail 'view-owned-git' $common }
        RequireDir $common 'commondir-missing'
        $ch = Info (Join-Path $common 'HEAD'); $co = Info (Join-Path $common 'objects')
        if ($null -eq $ch -or $ch.PSIsContainer -or (IsLink $ch)) { Fail 'invalid-common-git' 'HEAD' }
        if ($null -eq $co -or -not $co.PSIsContainer -or (IsLink $co)) { Fail 'invalid-common-git' 'objects' }

        $worktrees = Join-Path $common 'worktrees'
        if (-not (ChildOf $admin $worktrees)) { Fail 'registration-path-mismatch' $admin }
        $leaf = [System.IO.Path]::GetFileName($admin)
        if ([string]::IsNullOrWhiteSpace($leaf) -or $leaf -eq '.' -or $leaf -eq '..') { Fail 'registration-path-mismatch' $admin }
        RequireDir $worktrees 'registration-path-mismatch'

        RequireDir $sourceGit 'source-git-missing'
        $sourceCommon = $sourceGit; $sm = Join-Path $sourceGit 'commondir'
        if ($null -ne (Info $sm)) {
            try { $sourceCommon = ResolvePtr (ReadLine $sm) $sourceGit }
            catch [Blocked] { if ($_.Exception.Code -eq 'link') { throw }; Fail 'source-git-invalid' $sm }
            catch { Fail 'source-git-invalid' $sm }
        }
        if ((Same $sourceGit $admin) -or -not (Same $sourceCommon $common)) { Fail 'source-git-mismatch' }

        try { $back = ResolvePtr (ReadLine (Join-Path $admin 'gitdir')) $admin }
        catch [Blocked] { if ($_.Exception.Code -eq 'link') { throw }; Fail 'backlink-invalid' $admin }
        catch { Fail 'backlink-invalid' $admin }
        if (-not (Same $back $dotGit)) { Fail 'backlink-mismatch' $back }

        $head = ReadLine (Join-Path $admin 'HEAD')
        if ($head.StartsWith('ref: ', [System.StringComparison]::Ordinal)) { Fail 'head-not-detached' $head }
        if ($head -notmatch '^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$') { Fail 'invalid-head' $head }
        if ($head.ToLowerInvariant() -cne $base) { Fail 'head-mismatch' $head }

        $idx = Info (Join-Path $admin 'index')
        if ($null -eq $idx -or $idx.PSIsContainer -or (IsLink $idx)) { Fail 'invalid-index' $admin }
        foreach ($name in @('locked', 'index.lock', 'HEAD.lock', 'config.lock', 'packed-refs.lock', 'commondir.lock', 'gitdir.lock', 'shallow.lock')) {
            if ($null -ne (Info (Join-Path $admin $name))) { Fail 'locked' $name }
        }
        foreach ($name in @('MERGE_HEAD', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'REBASE_HEAD', 'BISECT_LOG', 'BISECT_START', 'AUTO_MERGE', 'rebase-merge', 'rebase-apply', 'sequencer')) {
            if ($null -ne (Info (Join-Path $admin $name))) { Fail 'git-in-progress' $name }
        }

        $porcelain = GitDir $common $null @('worktree', 'list', '--porcelain')
        $viewBlocks = @()
        foreach ($block in ($porcelain -split "`r?`n`r?`n")) {
            $lines = @($block -split "`r?`n" | Where-Object { $_.Length -gt 0 })
            if ($lines.Count -gt 0 -and $lines[0].StartsWith('worktree ', [System.StringComparison]::Ordinal) -and (Same $lines[0].Substring(9) $ViewPath)) {
                $viewBlocks += ,$lines
            }
        }
        if ($viewBlocks.Count -ne 1) { Fail 'git-registration-mismatch' ('listed=' + $viewBlocks.Count) }
        $blockLines = $viewBlocks[0]
        if (@($blockLines | Where-Object { $_ -ceq 'detached' }).Count -ne 1) { Fail 'head-not-detached' }
        if (@($blockLines | Where-Object { $_ -cmatch '^HEAD ' -and $_.Substring(5).Trim().ToLowerInvariant() -ceq $base }).Count -ne 1) { Fail 'git-registration-mismatch' 'HEAD' }
        if (@($blockLines | Where-Object { $_ -cmatch '^(locked|prunable|branch) ' }).Count -gt 0) { Fail 'git-registration-mismatch' 'special block' }

        if ((GitDir $common $null @('cat-file', '-t', $base)).Trim() -cne 'commit') { Fail 'head-missing' $base }
        AssertReachable $common $base

        $reflog = Join-Path $admin 'logs\HEAD'
        if ($null -ne (Info $reflog)) {
            if (IsLink (Info $reflog) -or (Info $reflog).PSIsContainer) { Fail 'link' 'reflog' }
            foreach ($line in ((ReadText $reflog 4194304) -split "`r?`n")) {
                if ([string]::IsNullOrEmpty($line)) { continue }
                if ($line -notmatch '^[0-9a-fA-F]{40,64} ([0-9a-fA-F]{40,64}) ') { Fail 'git-verification-failed' 'reflog' }
                $oid = $Matches[1].ToLowerInvariant()
                if ($oid -match '^0+$' -or $oid -ceq $base) { continue }
                AssertReachable $common $oid
            }
        }

        foreach ($entry in ((GitDir $admin $ViewPath @('ls-files', '-v', '-s', '-z')).Split([char]0))) {
            if ([string]::IsNullOrEmpty($entry)) { continue }
            $tag = $entry[0]
            if ($tag -ceq 'S' -or $tag -ceq 's') { Fail 'skip-worktree' $entry }
            if ([char]::IsLower($tag)) { Fail 'assume-unchanged' $entry }
            if ($tag -cne 'H') { Fail 'index-state' $entry }
            if ($entry.Length -ge 8 -and $entry.Substring(2, 6) -ceq '160000') { Fail 'submodule' $entry }
        }

        $stack = [System.Collections.Generic.Stack[string]]::new(); $stack.Push($ViewPath)
        while ($stack.Count -gt 0) {
            $dir = $stack.Pop()
            try { $entries = [System.IO.Directory]::EnumerateFileSystemEntries($dir) } catch { Fail 'unreadable' $dir }
            foreach ($entry in $entries) {
                $item = Info $entry
                if ($null -eq $item) { Fail 'unsafe-state' $entry }
                if (IsLink $item) { Fail 'link' $entry }
                if ($item.PSIsContainer) { $stack.Push($entry) }
            }
        }

        $status = GitDir $admin $ViewPath @('status', '--porcelain=v1', '-z', '--untracked-files=all', '--ignored=matching', '--ignore-submodules=none', '--no-renames')
        if ($status.Length -gt 0) {
            $dirty = 'dirty-unknown'
            foreach ($entry in $status.Split([char]0)) {
                if ([string]::IsNullOrEmpty($entry) -or $entry.Length -lt 3) { continue }
                $xy = $entry.Substring(0, 2)
                if ($xy -ceq '??') { $dirty = 'dirty-untracked'; break }
                if ($xy -ceq '!!') { $dirty = 'dirty-ignored'; break }
                if (@('DD', 'AU', 'UD', 'UA', 'DU', 'AA', 'UU') -contains $xy) { $dirty = 'dirty-unmerged'; break }
                if ($xy[0] -ne ' ') { $dirty = 'dirty-staged'; break }
                if ($xy[1] -ne ' ') { $dirty = 'dirty-unstaged'; break }
            }
            Fail $dirty 'working tree not clean'
        }

        $mn = Info $MetaPath
        if ($null -eq $mn -or $mn.PSIsContainer -or (IsLink $mn)) { Fail 'unsafe-state' 'metadata changed' }
        if ((Sha256 ([System.IO.File]::ReadAllBytes($MetaPath))) -cne $row.Hash) { Fail 'metadata-changed' $MetaPath }

        $row.Admin = $admin; $row.Common = $common; $row.State = 'ELIGIBLE'; $row.Detail = 'clean legacy git worktree; list only'
        return $row
    }
    catch [Blocked] { $row.Add($_.Exception.Code); $row.Detail = $_.Exception.Message; return $row }
    catch { $row.Add('unreadable'); $row.Detail = $_.Exception.GetType().Name + ': ' + $_.Exception.Message; return $row }
}

function Get-DefaultRoot {
    $envRoot = [System.Environment]::GetEnvironmentVariable('FUFUCODE_DATA_ROOT')
    if (-not [string]::IsNullOrWhiteSpace($envRoot)) { return $envRoot }
    if ($script:Win) {
        $local = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::LocalApplicationData)
        if (-not [string]::IsNullOrWhiteSpace($local)) { return (Join-Path $local 'FuFuCode') }
    }
    $xdg = [System.Environment]::GetEnvironmentVariable('XDG_DATA_HOME'); if (-not [string]::IsNullOrWhiteSpace($xdg)) { return (Join-Path $xdg 'FuFuCode') }
    $homeDir = [System.Environment]::GetEnvironmentVariable('HOME'); if (-not [string]::IsNullOrWhiteSpace($homeDir)) { return (Join-Path $homeDir '.local/share/FuFuCode') }
    throw [System.InvalidOperationException]::new('无法确定 FuFuCode 数据根：请设置 FUFUCODE_DATA_ROOT 或 -DataRoot。')
}
function Test-PoolBinding([string]$PoolRoot, [string]$DataRootPath, [bool]$Required) {
    $store = Join-Path $PoolRoot 'store.json'; $it = Info $store
    if ($null -eq $it) { if ($Required) { throw [System.IO.IOException]::new('工作区根缺少 store.json：' + $PoolRoot) }; return $false }
    if ($it.PSIsContainer -or (IsLink $it)) { throw [System.IO.IOException]::new('store.json 是链接或目录：' + $store) }
    $value = $null; try { $value = (ReadText $store 4096) | ConvertFrom-Json -ErrorAction Stop } catch { $value = $null }
    if ($value -isnot [string]) { if ($Required) { throw [System.IO.InvalidDataException]::new('store.json 无效：' + $store) }; return $false }
    if (-not (Same $value $DataRootPath)) { if ($Required) { throw [System.IO.IOException]::new('工作区根已绑定其他数据根：' + $PoolRoot) }; return $false }
    return $true
}
function Get-PoolRoot([string]$DataRootPath) {
    $settings = Join-Path $DataRootPath 'workspace-root.json'; $si = Info $settings
    if ($null -ne $si) {
        if ($si.PSIsContainer -or (IsLink $si)) { throw [System.IO.IOException]::new('workspace-root.json 是链接或目录。') }
        if ([long]$si.Length -gt 65536) { throw [System.IO.IOException]::new('workspace-root.json 过大。') }
        try { $options = (ReadText $settings 65536) | ConvertFrom-Json -AsHashtable -Depth 16 -ErrorAction Stop }
        catch { throw [System.IO.InvalidDataException]::new('workspace-root.json 不是有效 JSON。') }
        if ($options -isnot [System.Collections.IDictionary]) { throw [System.IO.InvalidDataException]::new('workspace-root.json 不是对象。') }
        $rootValue = Field $options 'root'
        if ($null -ne $rootValue) {
            if ($rootValue -isnot [string] -or [string]::IsNullOrWhiteSpace($rootValue)) { throw [System.IO.InvalidDataException]::new('workspace-root.json 的 root 无效。') }
            $root = $null; try { $root = Full $rootValue } catch { throw [System.IO.InvalidDataException]::new('workspace-root.json 的 root 路径无效。') }
            if ($script:Cmp.Equals($root, [System.IO.Path]::GetPathRoot($root)) -or (Under $root $DataRootPath) -or (Under $DataRootPath $root)) {
                throw [System.IO.InvalidDataException]::new('工作区根与数据根重叠或是卷根：' + $root)
            }
            NoLinks $root
            if (-not [System.IO.Directory]::Exists($root)) { return $null }
            if (-not (Test-PoolBinding $root $DataRootPath $true)) { return $null }
            return $root
        }
    }
    # No explicit root: only the documented deterministic fallback; never enumerate fixed drives.
    $key = (Sha256 ([System.Text.Encoding]::UTF8.GetBytes($(if ($script:Win) { $DataRootPath.ToUpperInvariant() } else { $DataRootPath })))).Substring(0, 10)
    if ($script:Win) {
        $commonDocs = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::CommonDocuments)
        if ([string]::IsNullOrWhiteSpace($commonDocs)) { return $null }
        $fallback = Join-Path $commonDocs ('Fumo\' + $key)
    } else { $fallback = Join-Path $DataRootPath 'workspaces' }
    $fi = Info $fallback
    if ($null -eq $fi -or -not $fi.PSIsContainer -or (IsLink $fi)) { return $null }
    try { NoLinks $fallback } catch { return $null }
    if (-not (Test-PoolBinding $fallback $DataRootPath $false)) { return $null }
    return $fallback
}
function Get-Candidates([string]$ViewsPath) {
    $map = @{}
    foreach ($entry in [System.IO.Directory]::EnumerateFileSystemEntries($ViewsPath)) {
        $name = [System.IO.Path]::GetFileName($entry)
        if ($name -match '^[0-9a-fA-F]{10}$') {
            $id = $name.ToLowerInvariant()
            if (-not $map.ContainsKey($id)) { $map[$id] = [pscustomobject]@{ Id = $id; ViewName = $name; MetaName = $name + '.json' } } else { $map[$id].ViewName = $name }
        } elseif ($name -match '^([0-9a-fA-F]{10})\.json$') {
            $id = $Matches[1].ToLowerInvariant(); $b = $name.Substring(0, 10)
            if (-not $map.ContainsKey($id)) { $map[$id] = [pscustomobject]@{ Id = $id; ViewName = $b; MetaName = $name } } else { $map[$id].MetaName = $name }
        }
    }
    foreach ($id in ($map.Keys | Sort-Object)) {
        $c = $map[$id]
        [pscustomobject]@{ Id = $c.Id; ViewPath = Join-Path $ViewsPath $c.ViewName; MetaPath = Join-Path $ViewsPath $c.MetaName }
    }
}
function FieldText([string]$Text) { if ($null -eq $Text) { return '' }; return ($Text -replace '[|\r\n]', ' ').Trim() }
function Write-Row([Row]$Row) {
    $why = if ($Row.Why.Count -gt 0) { $Row.Why -join ',' } else { 'ok' }
    Write-Output ('{0}|{1}|reason={2}|path={3}|detail={4}' -f $Row.State, $Row.Id, $why, (FieldText $Row.Path), (FieldText $Row.Detail))
}

$exitCode = 0
try {
    $dataRoot = Full $(if (-not [string]::IsNullOrWhiteSpace($DataRoot)) { $DataRoot } else { Get-DefaultRoot })
    $di = Info $dataRoot
    if ($null -eq $di -or -not $di.PSIsContainer -or (IsLink $di)) { throw [System.IO.IOException]::new('FuFuCode 数据根不存在或是链接：' + $dataRoot) }
    try { NoLinks $dataRoot } catch [System.IO.IOException] { throw [System.IO.IOException]::new('数据根路径包含链接：' + $dataRoot) }
    $script:Cwd = $dataRoot
    if ($null -eq (Get-Command git -CommandType Application -ErrorAction SilentlyContinue)) { throw [System.InvalidOperationException]::new('找不到 git 可执行文件。') }

    $poolRoot = Get-PoolRoot $dataRoot
    $rows = [System.Collections.Generic.List[Row]]::new()
    if ($null -ne $poolRoot) {
        $lockPath = Join-Path $poolRoot 'workspace.lock'; $li = Info $lockPath
        if ($null -ne $li) {
            if ($li.PSIsContainer -or (IsLink $li)) { throw [System.IO.IOException]::new('workspace.lock 是链接或目录：' + $lockPath) }
            $probe = $null
            try { $probe = [System.IO.FileStream]::new($lockPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite) }
            catch { throw [System.IO.IOException]::new('工作区池 workspace.lock 正被占用：' + $poolRoot) }
            finally { if ($null -ne $probe) { $probe.Dispose() } }
        }
        $viewsPath = Join-Path $poolRoot 'v'; $vi = Info $viewsPath
        if ($null -ne $vi) {
            if (-not $vi.PSIsContainer -or (IsLink $vi)) { throw [System.IO.IOException]::new('工作区池 Views 无效：' + $viewsPath) }
            try { NoLinks $viewsPath } catch [System.IO.IOException] { throw [System.IO.IOException]::new('Views 路径包含链接：' + $viewsPath) }
            foreach ($c in (Get-Candidates $viewsPath)) {
                $row = Test-Candidate -Id $c.Id -ViewPath $c.ViewPath -MetaPath $c.MetaPath -ViewsPath $viewsPath
                if ($row.State -cne 'IGNORE') { $rows.Add($row) }
            }
        }
    }
    $legacyRoot = Join-Path $dataRoot 'workspace-views'; $legacy = Info $legacyRoot
    if ($null -ne $legacy -and $legacy.PSIsContainer -and -not (IsLink $legacy)) {
        try {
            foreach ($entry in [System.IO.Directory]::EnumerateFileSystemEntries($legacyRoot)) {
                $name = [System.IO.Path]::GetFileName($entry)
                if ($name -notmatch '^[0-9a-fA-F]{32}$') { continue }
                $row = [Row]::new($name.ToLowerInvariant(), $entry)
                if (IsLink (Info $entry)) { $row.Add('link') }
                $row.Add('not-pool-views'); $row.Detail = '旧 Chat 视图不在工作区池 Views 下，只报告不处理'; $rows.Add($row)
            }
        } catch { }
    }

    $mode = if ($Execute) { 'execute' } else { 'list' }
    $eligible = 0; $blocked = 0; $removed = 0; $failed = 0
    foreach ($row in $rows) {
        if ($row.State -ceq 'ELIGIBLE' -and $Execute) {
            $recheck = Test-Candidate -Id $row.Id -ViewPath $row.Path -MetaPath ($row.Path + '.json') -ViewsPath ([System.IO.Path]::GetDirectoryName($row.Path))
            if ($recheck.State -cne 'ELIGIBLE' -or $recheck.Hash -cne $row.Hash) {
                $row.State = 'BLOCKED'
                foreach ($code in $recheck.Why) { $row.Add($code) }
                if ($recheck.Why.Count -eq 0) { $row.Add('changed-before-removal') }
                $row.Detail = 'revalidation failed: ' + $recheck.Detail; $blocked++; Write-Row $row; continue
            }
            $eligible++
            $removeArgs = [System.Collections.Generic.List[string]]::new()
            foreach ($a in @('--no-pager', '--no-optional-locks', '-c', ('core.hooksPath=' + $script:Null), '-c', 'core.fsmonitor=false',
                '-c', 'core.pager=cat', '-c', 'core.longpaths=true', ('--git-dir=' + $recheck.Common), 'worktree', 'remove', '--', $row.Path)) { $removeArgs.Add($a) }
            try { $res = InvokeGit $removeArgs.ToArray() }
            catch { $row.State = 'FAILED'; $row.Add('remove-failed'); $row.Detail = $_.Exception.Message; $failed++; Write-Row $row; continue }
            $viewLeft = $null -ne (Info $row.Path); $adminLeft = $null -ne (Info $recheck.Admin)
            if ($res.Code -eq 0 -and -not $viewLeft -and -not $adminLeft) {
                $row.State = 'REMOVED'; $row.Detail = 'git worktree remove 完成；元数据记录保持原样'; $removed++
            } else {
                $row.State = 'FAILED'; $row.Add('remove-failed')
                $row.Detail = $res.Err.Trim() + $(if ($viewLeft) { ' (view remains)' } else { '' }) + $(if ($adminLeft) { ' (admin remains)' } else { '' })
                if ([string]::IsNullOrWhiteSpace($row.Detail)) { $row.Detail = 'exit=' + $res.Code }
                $failed++
            }
            Write-Row $row
        } elseif ($row.State -ceq 'ELIGIBLE') { $eligible++; Write-Row $row }
        else { $blocked++; if ($row.Why.Count -eq 0) { $row.Add('unsafe-state') }; Write-Row $row }
    }
    Write-Output ('SUMMARY|mode={0}|total={1}|eligible={2}|blocked={3}|removed={4}|failed={5}' -f $mode, $rows.Count, $eligible, $blocked, $removed, $failed)
    if ($Execute -and $failed -gt 0) { $exitCode = 1 }
}
catch { Write-Output ('ERROR|' + (FieldText $_.Exception.Message)); $exitCode = 2 }
exit $exitCode
