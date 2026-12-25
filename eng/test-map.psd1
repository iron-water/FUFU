@{
    # Docs-only changes run eng/check-docs.ps1 and 0 .NET builds/tests.
    DocsOnlyGlobs = @(
        '*.md',
        'apps/*/docs/**',
        'apps/*/*.md',
        '.gitignore',
        '.gitattributes',
        'apps/*/LICENSE*'
    )

    # Repo-wide build/dependency changes: T0 runs a fast smoke set, T1 (-Impact) escalates to T2 (-Full).
    GlobalEscalationGlobs = @(
        'Fufu.slnx',
        'Directory.Build.props',
        'Directory.Build.targets',
        'Directory.Packages.props',
        'global.json',
        'build/**',
        'eng/test.ps1',
        'eng/test-map.psd1',
        'eng/test-offline.ps1',
        'eng/release.ps1',
        '.github/workflows/release-fufucode.yml'
    )

    # Single source of truth for non-.NET script/frontend/packaging suites (consumed by test.ps1 and test-offline.ps1).
    ScriptSuites = @(
        @{ Name = 'ext.fufu-magpie'; Tool = 'node'; Args = @('--test', 'extensions/fufu-magpie/tests/fufucode.agent.test.js'); WorkDir = '.'; Probe = 'extensions/fufu-magpie/tests/fufucode.agent.test.js' }
        @{ Name = 'ext.browser-extension-src'; Tool = 'bun'; Args = @('test'); WorkDir = 'extensions/browser-extension-src'; Probe = 'extensions/browser-extension-src/package.json' }
        @{ Name = 'src.web'; Tool = 'bun'; Args = @('test'); WorkDir = 'apps/FuFuCode/src/Web'; Probe = 'apps/FuFuCode/src/Web/package.json' }
        @{ Name = 'packaging.archive'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/packaging/test-archive.ps1'); WorkDir = '.'; Probe = 'eng/packaging/test-archive.ps1' }
        @{ Name = 'packaging.plugin-staging'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/packaging/test-plugin-staging.ps1'); WorkDir = '.'; Probe = 'eng/packaging/test-plugin-staging.ps1' }
        @{ Name = 'packaging.collect-notices'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/packaging/test-collect-notices.ps1'); WorkDir = '.'; Probe = 'eng/packaging/test-collect-notices.ps1' }
    )

    # Ordered path rules; every matching rule contributes its suites/scripts (deduplicated).
    Rules = @(
        @{
            Name = 'fumo-kernel-core'
            Globs = @('packages/FuFuCode.Fumo.Kernel/Kernel/Capabilities*', 'packages/FuFuCode.Fumo.Kernel/Kernel/PureTypes*', 'packages/FuFuCode.App.Abstractions/**')
            EscalateToFull = $true
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('kernel', 'microkernel', 'contracts'); ImpactTags = @('fast') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:protocol:'); ImpactCases = @('arch', 'daemon:protocol:') }
            )
        }
        @{
            Name = 'fumo-permissions-elevation'
            Globs = @('packages/FuFuCode.Fumo.Kernel/Kernel/Permission*', 'packages/FuFuCode.Fumo.Kernel/Kernel/ModelAuthority*', 'packages/FuFuCode.Fumo/Security/**', 'packages/FuFuCode.Fumo/Primitives/AskUser*', 'packages/FuFuCode.Core/Approvals/**', 'packages/FuFuCode.Core/Backend/Permission*', 'packages/FuFuCode.Core/Backend/CapabilityRegistry*')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('permission-governance', 'permission-locks', 'elevation', 'kernel-locks', 'team-grants'); ImpactCases = @('permission-governance', 'permission-locks', 'elevation', 'kernel-locks', 'team-grants', 'security') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:elevation:', 'daemon:surface: ui.*'); ImpactCases = @('daemon:elevation:', 'daemon:surface: ui.*', 'daemon:approval:') }
            )
        }
        @{
            Name = 'fumo-kernel'
            Globs = @('packages/FuFuCode.Fumo.Kernel/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('kernel', 'microkernel', 'kernel-events', 'kernel-inbound', 'inbound-wake', 'scheduler', 'services'); ImpactTags = @('fast') }
            )
        }
        @{
            Name = 'fumo-protocols'
            Globs = @('packages/FuFuCode.Fumo.Protocols/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('protocols', 'sse', 'contracts', 'catalog'); ImpactCases = @('protocols', 'sse', 'contracts', 'catalog', 'streaming', 'loop', '12', '16') }
            )
        }
        @{
            Name = 'fumo-scripting'
            Globs = @('packages/FuFuCode.Fumo.Scripting/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('scripts', 'csharp', 'sources'); ImpactCases = @('scripts', 'csharp', 'sources', 'team-grants') }
            )
        }
        @{
            Name = 'fumo-workspace'
            Globs = @('packages/FuFuCode.Fumo/Workspace/**', 'third_party/FuFuReFS/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('workspace-batch', 'logical-workspace'); ImpactCases = @('workspace-batch', 'logical-workspace', 'gitsnapshot', 'checkpoint-backend') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: workspace'); ImpactCases = @('daemon:labmen: workspace', 'daemon:labmen: interrupted export'); Workspace = $true }
            )
        }
        @{
            Name = 'fumo-library'
            Globs = @('packages/FuFuCode.Fumo/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastTags = @('fast'); ImpactCases = @('grep', 'output', '19', 'shell', 'context', 'sandbox', 'gitsnapshot', 'checkpoint-backend', 'security') }
            )
        }
        @{
            Name = 'labmen-daemon'
            Globs = @('apps/FuFuCode/src/FuFuCode.Daemon/Labmen/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: deterministic simulation', 'daemon:labmen: store and tools', 'daemon:labmen: conversation hooks', 'daemon:labmen: shared topology', 'daemon:labmen: team frame wire'); ImpactCases = @('daemon:labmen:') }
            )
        }
        @{
            Name = 'browser-relay'
            Globs = @('packages/FuFuCode.Core/BrowserRelay/**', 'apps/FuFuCode/src/FuFuCode.Daemon/HostBrowserRelayService*', 'packages/FuFuCode.Core/Extensions/Host/ExternalBrowserBridge*')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:h7:'); ImpactCases = @('browser-relay', 'daemon:h7') }
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('browser-use'); ImpactCases = @('browser-use') }
            )
        }
        @{
            Name = 'daemon-general'
            Globs = @('apps/FuFuCode/src/FuFuCode.Daemon/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:protocol:', 'daemon:endpoint:', 'daemon:handshake:', 'daemon:labmen: deterministic simulation'); ImpactCases = @('arch', 'daemon') }
            )
        }
        @{
            Name = 'core-general'
            Globs = @('packages/FuFuCode.Core/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('history', 'attention', 'review-fixes', 'arch', 'daemon:protocol:', 'daemon:surface: ui.*'); ImpactCases = @('history', 'claude-import', 'adoption', 'attention', 'review-fixes', 'a13', 'settings', 'arch', 'daemon:protocol:', 'daemon:remote:', 'daemon:surface:') }
            )
        }
        @{
            Name = 'cli'
            Globs = @('apps/FuFuCode/src/FuFuCode.Cli/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('cli-update', 'daemon:closure-cli:'); ImpactCases = @('cli', 'cli-update', 'daemon:closure-cli:', 'daemon:labmen: CLI and MCP') }
            )
        }
        @{
            Name = 'fui'
            Globs = @('apps/FuFuCode/src/FuFuCode.Fui/**', 'packages/FuFuCode.Imaging/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fui.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'app'
            Globs = @('apps/FuFuCode/src/FuFuCode.App/**', 'packages/FuFuCode.App.ExtensionUi/**')
            Suites = @(
                @{ Project = 'FuFuCode.App.Tests'; FastCases = @('labmen', 'streaming-rebuilder', 'dock-interaction', 'timeline-history'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'ext-browser-src'
            Globs = @('extensions/browser-extension-src/**', 'extensions/browser-extension-mv3/**')
            Scripts = @('ext.browser-extension-src')
        }
        @{
            Name = 'ext-magpie'
            Globs = @('extensions/fufu-magpie/**')
            Scripts = @('ext.fufu-magpie')
        }
        @{
            Name = 'ext-dotnet'
            Globs = @('extensions/**')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('capabilities', 'browser-use', 'antifufu', 'sidebar'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'web'
            Globs = @('apps/FuFuCode/src/Web/**')
            Scripts = @('src.web')
        }
        @{
            Name = 'packaging'
            Globs = @('eng/packaging/**')
            Scripts = @('packaging.archive', 'packaging.plugin-staging', 'packaging.collect-notices')
        }
        # Direct test edits run that suite cleanly.
        @{
            Name = 'tests-fumo'
            Globs = @('apps/FuFuCode/tests/FuFuCode.Fumo.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'tests-host'
            Globs = @('apps/FuFuCode/tests/FuFuCode.Host.Tests/Workspace*.cs')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: workspace'); Workspace = $true }
            )
        }
        @{
            Name = 'tests-host-general'
            Globs = @('apps/FuFuCode/tests/FuFuCode.Host.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: deterministic simulation', 'daemon:protocol:', 'arch'); ImpactCases = @('daemon', 'arch', 'history', 'attention', 'review-fixes', 'settings', 'browser-relay') }
            )
        }
        @{
            Name = 'tests-fui'
            Globs = @('apps/FuFuCode/tests/FuFuCode.Fui.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fui.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'tests-app'
            Globs = @('apps/FuFuCode/tests/FuFuCode.App.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.App.Tests'; FastTags = @('fast', 'heavy'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'tests-ext'
            Globs = @('apps/FuFuCode/tests/FuFuCode.Extensions.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastTags = @('fast', 'heavy'); ImpactTags = @('fast', 'heavy') }
            )
        }
    )
}
