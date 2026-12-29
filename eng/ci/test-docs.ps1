# Exercise the real guard without requiring or changing any developer's private documents.
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$tmp = [IO.Directory]::CreateTempSubdirectory('fufu-docs-').FullName
$jiii = 'apps/Jiii'
$check = 'eng/check-docs.ps1'
$wrapper = "$jiii/scripts/check-docs.ps1"
$docsRel = 'docs'
$fcDocs = "$docsRel/products/fufucode"
$jiiiDocs = "$docsRel/products/jiii"
$header = "status current 2026-12-26`n"

function Write-DocFixture([string]$RelativePath, [string]$Content) {
    $file = Join-Path $tmp $RelativePath
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::WriteAllText($file, $Content)
}

function Assert-DocResult {
    param([string]$Entry, [string[]]$Flags, [string[]]$Findings, [string[]]$Forbidden = @())
    $text = & pwsh -NoProfile -File (Join-Path $tmp $Entry) @Flags 2>&1 | Out-String
    $expected = [int]($Findings.Count -gt 0)
    if ($LASTEXITCODE -ne $expected) { throw "Unexpected status from $Entry ($LASTEXITCODE) $text" }
    foreach ($signal in $Findings) {
        if (!$text.Contains($signal)) { throw "Missing finding $signal in $text" }
    }
    foreach ($signal in $Forbidden) {
        if ($text.Contains($signal)) { throw "Unexpected finding $signal in $text" }
    }
}

try {
    # Copy the real checker; the product wrapper is overridden by its owner, so only
    # fall back to the same forwarding shape when it has not landed yet.
    Write-DocFixture $check ([IO.File]::ReadAllText((Join-Path $repo $check)))
    $wrapperSource = Join-Path $repo $wrapper
    if (Test-Path -LiteralPath $wrapperSource -PathType Leaf) {
        Write-DocFixture $wrapper ([IO.File]::ReadAllText($wrapperSource))
    } else {
        Write-DocFixture $wrapper @'
param([string]$Root = (Join-Path $PSScriptRoot '..'), [switch]$UpdateBaseline, [switch]$Detailed)
$check = Join-Path $PSScriptRoot '../../../eng/check-docs.ps1'
& $check -Scope Jiii -Root $Root -Detailed:$Detailed -UpdateBaseline:$UpdateBaseline
exit $LASTEXITCODE
'@
    }

    # A public checkout has no private docs. A 'tmp' ancestor must not mask the fixture.
    Assert-DocResult $check @() @()
    Assert-DocResult $wrapper @() @()

    # Valid relocated layout: root docs, relocated product docs, app roots as source roots.
    Write-DocFixture "$docsRel/README.md" ($header + "[mono](design/monorepo.md) [fc](products/fufucode/README.md) [jiii](products/jiii/README.md) [old-fc](../apps/FuFuCode/docs/README.md) [old-jiii](../apps/Jiii/docs/README.md)")
    Write-DocFixture "$docsRel/design/monorepo.md" ($header + "[root](../README.md) [guard](../../eng/check-docs.ps1) [code](../../apps/FuFuCode/src/FuFuCode.Core/Wired.cs)")
    Write-DocFixture "$docsRel/archive/README.md" "[root](../README.md)"
    Write-DocFixture "$docsRel/archive/old.md" '[then](gone.md)'

    Write-DocFixture 'apps/FuFuCode/AGENTS.md' "[docs]($docsRel/README.md)"
    Write-DocFixture 'apps/FuFuCode/src/FuFuCode.Core/Wired.cs' "// $docsRel/design/guide.md`n"
    Write-DocFixture 'apps/FuFuCode/tests/FuFuCode.Host.Tests/WiredTests.cs' "// $docsRel/design/guide.md`n"
    Write-DocFixture 'packages/Shared/Util.cs' "// $docsRel/design/guide.md`n"
    Write-DocFixture 'extensions/future/example/Frozen.cs' "// $docsRel/retired.md`n"
    Write-DocFixture "$fcDocs/.docs-check-baseline.json" '{"errors":[],"warns":[]}'
    Write-DocFixture "$fcDocs/README.md" ($header + "[guide](design/guide.md) [agents](../AGENTS.md) [source](../src/FuFuCode.Core/Wired.cs)")
    Write-DocFixture "$fcDocs/design/README.md" ($header + "[guide](guide.md)")
    Write-DocFixture "$fcDocs/design/guide.md" ($header + "[index](../README.md) [legacy](../../src/FuFuCode.Core/Wired.cs) [physical](../../../../apps/FuFuCode/src/FuFuCode.Core/Wired.cs) [shared](../../../../packages/Shared/Util.cs)")

    Write-DocFixture 'apps/Jiii/AGENTS.md' "[docs]($docsRel/README.md)"
    Write-DocFixture 'apps/Jiii/src/Jiii.Core/App.cs' "// $docsRel/design/guide.md`n"
    Write-DocFixture 'apps/Jiii/tests/Jiii.Core.Tests/AppTests.cs' "// $docsRel/design/guide.md`n"
    Write-DocFixture 'apps/Jiii/scripts/jiii-control.ps1' "# $docsRel/products/jiii/design/guide.md`n"
    Write-DocFixture "$jiiiDocs/.docs-check-baseline.json" '{"errors":[],"warns":[]}'
    Write-DocFixture "$jiiiDocs/README.md" ($header + "[guide](design/guide.md) [agents](../AGENTS.md) [wrapper](../scripts/check-docs.ps1)")
    Write-DocFixture "$jiiiDocs/design/guide.md" ($header + "[index](../README.md) [src](../../src/Jiii.Core/App.cs) [tests](../../tests/Jiii.Core.Tests/AppTests.cs) [guard](../../scripts/check-docs.ps1)")

    Assert-DocResult $check @() @()
    Assert-DocResult $check @('-All') @()
    Assert-DocResult $check @('-Scope', 'Repository') @()

    # Negative fixtures: root link, product orphan and broken links, source short references.
    Write-DocFixture "$docsRel/README.md" ($header + "[mono](design/monorepo.md) [bad](missing-root.md)")
    Write-DocFixture "$fcDocs/design/orphan.md" $header
    Write-DocFixture "$fcDocs/README.md" ($header + '[bad](missing-desktop.md)')
    Write-DocFixture 'extensions/fufucode/live/Live.cs' "// $docsRel/missing-active.md`n"
    Assert-DocResult $check @('-Scope', 'Repository') @('missing-root.md') @('missing-desktop.md', 'orphan.md', 'missing-active.md')

    Write-DocFixture "$jiiiDocs/README.md" ($header + '[bad](missing-mobile.md)')
    Write-DocFixture 'apps/Jiii/tests/Jiii.Core.Tests/AppTests.cs' "// $docsRel/missing-code.md`n"
    Write-DocFixture 'apps/Jiii/app/lib/Old.cs' "// $docsRel/missing-flutter.md`n"
    Write-DocFixture 'apps/Jiii/app/docs/README.md' '[bad](missing-flutter-doc.md)'
    Write-DocFixture 'apps/Amadeus/docs/README.md' '[bad](missing-frozen-link.md)'

    $findings = @('missing-root.md', 'orphan.md', 'missing-desktop.md', 'missing-active.md', 'missing-mobile.md', 'missing-code.md')
    Assert-DocResult $check @('-All') ($findings + 'missing-frozen-link.md') @('missing-flutter', 'missing-flutter-doc')
    Assert-DocResult $check @('-Scope', 'FuFuCode') @('missing-desktop.md', 'orphan.md', 'missing-active.md') @('missing-root.md', 'missing-mobile.md', 'missing-code.md')
    Assert-DocResult $wrapper @() @('missing-mobile.md', 'missing-code.md') @('missing-desktop.md', 'missing-root.md', 'missing-flutter')

    # A failure in the first scope must still fail the aggregate when the last scope is green.
    Write-DocFixture "$jiiiDocs/README.md" ($header + '[guide](design/guide.md)')
    Write-DocFixture 'apps/Jiii/tests/Jiii.Core.Tests/AppTests.cs' "// $docsRel/design/guide.md`n"
    Assert-DocResult $wrapper @() @()
    Assert-DocResult $check @() @('missing-root.md', 'missing-desktop.md', 'missing-active.md', 'orphan.md')

    # The product baseline belongs to the relocated docs domain, not to the app source root.
    & pwsh -NoProfile -File (Join-Path $tmp $check) -Scope FuFuCode -UpdateBaseline | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Updating the FuFuCode fixture baseline failed.' }
    if (!(Test-Path -LiteralPath (Join-Path $tmp "$fcDocs/.docs-check-baseline.json") -PathType Leaf)) {
        throw 'Product baseline was not written under the relocated docs domain.'
    }
    if (Test-Path -LiteralPath (Join-Path $tmp 'apps/FuFuCode/docs/.docs-check-baseline.json')) {
        throw 'Product baseline must not be written under the app source root.'
    }
    Assert-DocResult $check @('-Scope', 'FuFuCode') @()
    Write-Host 'PASS relocated product docs, domain baselines, source short references, archived sources, Jiii wrapper forwarding and failure propagation.'
} finally {
    [IO.Directory]::Delete($tmp, $true)
}
