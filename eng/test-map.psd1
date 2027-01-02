@{
    # Docs-only changes run eng/check-docs.ps1 and 0 .NET builds/tests.
    DocsOnlyGlobs = @(
        '*.md',
        'docs/**',
        'apps/*/docs/**',
        'apps/*/*.md',
        '.gitignore',
        '.gitattributes',
        'apps/*/LICENSE*',
        'apps/*/THIRD-PARTY-NOTICES*'
    )

    # Repo-wide build/dependency changes: T0 runs a fast smoke set, T1 (-Impact) escalates to T2 (-Full).
    GlobalEscalationGlobs = @(
        'Fufu.slnx',
        '*.slnf',
        'Directory.Build.props',
        'Directory.Build.targets',
        'Directory.Packages.props',
        'global.json',
        'build/**',
        'eng/test.ps1',
        'eng/test-map.psd1',
        'eng/test-offline.ps1',
        'eng/release.ps1',
        '.github/workflows/build.yml',
        '.github/workflows/release-fufucode.yml'
    )

    # Single source of truth for monorepo .NET test projects (consumed by eng/test.ps1 & eng/test-offline.ps1).
    TestProjects = @{
        'FuFuCode.Rendering.Tests' = @{ Path = 'apps/FuFuCode/tests/FuFuCode.Rendering.Tests/FuFuCode.Rendering.Tests.csproj'; Runner = 'console'; Priority = 3 }
        'FuFuCode.Setup.Tests'     = @{ Path = 'apps/FuFuCode/tests/FuFuCode.Setup.Tests/FuFuCode.Setup.Tests.csproj'; Runner = 'console'; Priority = 3 }
        'FuFuCode.Fumo.Tests'       = @{ Path = 'apps/FuFuCode/tests/FuFuCode.Fumo.Tests/FuFuCode.Fumo.Tests.csproj'; Runner = 'console'; AllArgs = @('--all'); Priority = 1 }
        'FuFuCode.Host.Tests'       = @{ Path = 'apps/FuFuCode/tests/FuFuCode.Host.Tests/FuFuCode.Host.Tests.csproj'; Runner = 'console'; HasWorkspace = $true; Priority = 5 }
        'FuFuCode.App.Tests'        = @{ Path = 'apps/FuFuCode/tests/FuFuCode.App.Tests/FuFuCode.App.Tests.csproj'; Runner = 'console'; Priority = 3 }
        'FuFuCode.Fui.Tests'        = @{ Path = 'apps/FuFuCode/tests/FuFuCode.Fui.Tests/FuFuCode.Fui.Tests.csproj'; Runner = 'console'; ForceColor = $true; Priority = 4 }
        'FuFuCode.Extensions.Tests' = @{ Path = 'apps/FuFuCode/tests/FuFuCode.Extensions.Tests/FuFuCode.Extensions.Tests.csproj'; Runner = 'console'; Priority = 6 }
        'Jiii.Core.Tests'       = @{ Path = 'apps/Jiii/tests/Jiii.Core.Tests/Jiii.Core.Tests.csproj'; Runner = 'xunit'; Priority = 4 }
        'Amadeus.Mind.Tests'     = @{ Path = 'apps/Amadeus/tests/Amadeus.Mind.Tests/Amadeus.Mind.Tests.csproj'; Runner = 'xunit'; Priority = 4 }
        'Amadeus.Host.Tests'     = @{ Path = 'apps/Amadeus/tests/Amadeus.Host.Tests/Amadeus.Host.Tests.csproj'; Runner = 'xunit'; Priority = 4 }
        'Amadeus.Audition.Tests' = @{ Path = 'apps/Amadeus/tests/Amadeus.Audition.Tests/Amadeus.Audition.Tests.csproj'; Runner = 'xunit'; Priority = 4 }
        'Amadeus.Telegram.Tests' = @{ Path = 'apps/Amadeus/tests/Amadeus.Telegram.Tests/Amadeus.Telegram.Tests.csproj'; Runner = 'xunit'; Priority = 4 }
    }

    # Single source of truth for non-.NET script/frontend/packaging suites (consumed by test.ps1 and test-offline.ps1).
    ScriptSuites = @(
        @{ Name = 'ext.fufu-magpie'; Tool = 'node'; Args = @('--test', 'extensions/fufucode/fufu-magpie/tests/fufucode.agent.test.js'); WorkDir = '.'; Probe = 'extensions/fufucode/fufu-magpie/tests/fufucode.agent.test.js' }
        @{ Name = 'ext.browser-extension-src'; Tool = 'bun'; Args = @('test'); WorkDir = 'extensions/fufucode/browser-extension-src'; Probe = 'extensions/fufucode/browser-extension-src/package.json' }
        @{ Name = 'src.web'; Tool = 'bun'; Args = @('test'); WorkDir = 'apps/FuFuCode/src/Web'; Probe = 'apps/FuFuCode/src/Web/package.json' }
        @{ Name = 'packaging.archive'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/packaging/test-archive.ps1'); WorkDir = '.'; Probe = 'eng/packaging/test-archive.ps1' }
        @{ Name = 'packaging.plugin-staging'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/packaging/test-plugin-staging.ps1'); WorkDir = '.'; Probe = 'eng/packaging/test-plugin-staging.ps1' }
        @{ Name = 'packaging.collect-notices'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/packaging/test-collect-notices.ps1'); WorkDir = '.'; Probe = 'eng/packaging/test-collect-notices.ps1' }
        @{ Name = 'guard.docs'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/ci/test-docs.ps1'); WorkDir = '.'; Probe = 'eng/ci/test-docs.ps1' }
        @{ Name = 'guard.privacy'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'eng/ci/privacy-guard.ps1'); WorkDir = '.'; Probe = 'eng/ci/privacy-guard.ps1' }
    )

    # The first matching rule for each path contributes its suites/scripts (deduplicated).
    # Optional per-suite key: Tier = 'impact' schedules that suite only on T1 (-Impact).
    Rules = @(
        @{
            Name = 'shared-rendering'
            Globs = @('packages/FuFuCode.Rendering/**', 'apps/FuFuCode/tests/FuFuCode.Rendering.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Rendering.Tests' }
                @{ Project = 'FuFuCode.Fui.Tests'; FastCases = @('diagram-render','formula-typst-tikz','markdown-features'); ImpactTags = @('fast','heavy') }
            )
        }
        @{
            Name = 'fumo-kernel-core'
            Globs = @('packages/Fumo.Kernel/Kernel/Capabilities*', 'packages/Fumo.Kernel/Backend/PureCSharpAgentContract.cs', 'packages/FuFuCode.App.Abstractions/**')
            EscalateToFull = $true
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('kernel', 'microkernel', 'contracts'); ImpactTags = @('fast') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:protocol:'); ImpactCases = @('arch', 'daemon:protocol:') }
                @{ Project = 'Amadeus.Mind.Tests'; Tier = 'impact' }
                @{ Project = 'Jiii.Core.Tests'; Tier = 'impact' }
            )
        }
        @{
            Name = 'session-directories'
            Globs = @(
                'packages/Fumo.Kernel/Kernel/WorkspaceTrajectory.cs',
                'packages/FuFuCode.Core/SessionPrimaryWorkspaceSwitch.cs',
                'apps/FuFuCode/src/FuFuCode.Fui/Workbench/TuiController.Directories.cs'
            )
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('session-directories'); ImpactCases = @('session-directories', 'permission-governance', 'permission-locks') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('session-directories'); ImpactCases = @('session-directories', 'daemon:protocol:') }
                @{ Project = 'FuFuCode.Fui.Tests'; FastCases = @('session-directories'); ImpactTags = @('fast') }
                @{ Project = 'FuFuCode.App.Tests'; FastCases = @('session-directories'); ImpactCases = @('session-directories', 'labmem') }
            )
        }
        @{
            Name = 'fumo-permissions-elevation'
            Globs = @('packages/Fumo.Kernel/Kernel/Permission*', 'packages/Fumo.Kernel/Kernel/ModelAuthority*', 'packages/Fumo/Security/**', 'packages/Fumo/Primitives/AskUser*', 'packages/FuFuCode.Core/Approvals/**', 'packages/FuFuCode.Core/Backend/Permission*', 'packages/FuFuCode.Core/Backend/CapabilityRegistry*')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('permission-governance', 'permission-locks', 'elevation', 'kernel-locks', 'team-grants'); ImpactCases = @('permission-governance', 'permission-locks', 'elevation', 'kernel-locks', 'team-grants', 'security', 'session-directories') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:elevation:', 'daemon:surface: ui.*'); ImpactCases = @('daemon:elevation:', 'daemon:surface: ui.*', 'daemon:approval:', 'session-directories') }
            )
        }
        @{
            Name = 'fumo-kernel'
            Globs = @('packages/Fumo.Kernel/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('kernel', 'microkernel', 'kernel-events', 'event-window', 'kernel-inbound', 'inbound-wake', 'scheduler', 'services', 'stateless-inference', 'tool-recovery', 'participant-mind'); ImpactTags = @('fast') }
                @{ Project = 'Amadeus.Mind.Tests'; Tier = 'impact' }
                @{ Project = 'Jiii.Core.Tests'; Tier = 'impact' }
            )
        }
        @{
            Name = 'fumo-protocols'
            Globs = @('packages/Fumo.Protocols/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('protocols', 'sse', 'contracts', 'catalog'); ImpactCases = @('protocols', 'sse', 'contracts', 'catalog', 'streaming', 'loop', '12', '16') }
                @{ Project = 'Jiii.Core.Tests'; Tier = 'impact' }
            )
        }
        @{
            Name = 'fumo-coding'
            Globs = @('packages/Fumo.Coding/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('coding'); ImpactCases = @('coding', 'grep', 'output', 'shell', 'contracts') }
                @{ Project = 'Jiii.Core.Tests'; Tier = 'impact' }
            )
        }
        @{
            Name = 'fumo-scripting'
            Globs = @('packages/Fumo.Scripting/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('scripts', 'csharp', 'sources', 'stateless-inference'); ImpactCases = @('scripts', 'csharp', 'sources', 'team-grants', 'stateless-inference') }
            )
        }
        @{
            Name = 'fumo-workspace'
            Globs = @('packages/Fumo/Workspace/**', 'third_party/Starry/**', 'third_party/Starry.lock.json')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('workspace-batch', 'logical-workspace'); ImpactCases = @('workspace-batch', 'logical-workspace', 'gitsnapshot', 'checkpoint-backend') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmem: workspace'); ImpactCases = @('daemon:labmem: workspace', 'daemon:labmem: interrupted export'); Workspace = $true }
            )
        }
        @{
            Name = 'shared-processes'
            Globs = @('packages/shared/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('microkernel', 'shell'); ImpactCases = @('microkernel', 'shell', 'sandbox') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('external-agent'); ImpactCases = @('external-agent') }
            )
        }
        @{
            Name = 'fumo-library'
            Globs = @('packages/Fumo/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastTags = @('fast'); ImpactCases = @('grep', 'output', '19', 'shell', 'context', 'sandbox', 'gitsnapshot', 'checkpoint-backend', 'security', 'session-directories') }
            )
        }
        @{
            Name = 'amadeus-telegram'
            Globs = @('apps/Amadeus/src/Amadeus.Telegram/**', 'apps/Amadeus/tests/Amadeus.Telegram.Tests/**')
            Suites = @(
                @{ Project = 'Amadeus.Telegram.Tests' }
                @{ Project = 'Amadeus.Host.Tests'; Tier = 'impact' }
            )
        }
        @{
            Name = 'amadeus-host'
            Globs = @('apps/Amadeus/src/Amadeus.Host/**', 'apps/Amadeus/tests/Amadeus.Host.Tests/**')
            Suites = @(
                @{ Project = 'Amadeus.Host.Tests' }
            )
        }
        @{
            Name = 'amadeus-audition'
            Globs = @('apps/Amadeus/tools/Amadeus.Audition/**', 'apps/Amadeus/tests/Amadeus.Audition.Tests/**')
            Suites = @(
                @{ Project = 'Amadeus.Audition.Tests' }
            )
        }
        @{
            Name = 'amadeus'
            Globs = @('apps/Amadeus/src/**', 'apps/Amadeus/tests/**', 'apps/Amadeus/tools/**')
            Suites = @(
                @{ Project = 'Amadeus.Mind.Tests' }
                @{ Project = 'Amadeus.Host.Tests' }
                @{ Project = 'Amadeus.Audition.Tests' }
            )
        }
        @{
            Name = 'jiii'
            Globs = @('apps/Jiii/src/**', 'apps/Jiii/tests/**', 'apps/Jiii/shared/**', 'apps/Jiii/scripts/verify.ps1', 'apps/Jiii/scripts/sandbox/**', 'apps/Jiii/scripts/native-git/**')
            Suites = @(
                @{ Project = 'Jiii.Core.Tests' }
            )
        }
        @{
            Name = 'labmem-daemon'
            Globs = @('apps/FuFuCode/src/FuFuCode.Daemon/Labmem/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmem: deterministic simulation', 'daemon:labmem: store and tools', 'daemon:labmem: conversation hooks', 'daemon:labmem: shared topology', 'daemon:labmem: team frame wire', 'labmem-handover'); ImpactCases = @('daemon:labmem:', 'session-directories', 'labmem-handover') }
            )
        }
        @{
            Name = 'browser-relay'
            Globs = @('packages/FuFuCode.BrowserRelay/**', 'packages/FuFuCode.Core/Hosting/BrowserRelayModels.cs', 'apps/FuFuCode/src/FuFuCode.Daemon/HostBrowserRelayService*', 'packages/FuFuCode.Extensions.Sdk/*Browser*Bridge*')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:h7:'); ImpactCases = @('browser-relay', 'daemon:h7') }
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('browser-use'); ImpactCases = @('browser-use') }
            )
        }
        @{
            Name = 'daemon-general'
            Globs = @('apps/FuFuCode/src/FuFuCode.Daemon/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:protocol:', 'daemon:endpoint:', 'daemon:handshake:', 'daemon:labmem: deterministic simulation', 'labmem-handover'); ImpactCases = @('arch', 'daemon', 'session-directories', 'labmem-handover') }
            )
        }
        @{
            Name = 'updates'
            Globs = @('packages/FuFuCode.Updates/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('updates','cli-update'); ImpactCases = @('updates','cli-update','arch') }
            )
        }
        @{
            Name = 'core-general'
            Globs = @('packages/FuFuCode.Core/**', 'packages/FuFuCode.Imports/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('history', 'attention', 'review-fixes', 'arch', 'daemon:protocol:', 'daemon:surface: ui.*', 'labmem-handover'); ImpactCases = @('history', 'claude-import', 'adoption', 'attention', 'review-fixes', 'a13', 'settings', 'arch', 'daemon:protocol:', 'daemon:remote:', 'daemon:surface:', 'session-directories', 'labmem-handover') }
            )
        }
        @{
            Name = 'cli'
            Globs = @('apps/FuFuCode/src/FuFuCode.Cli/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('cli-update', 'daemon:closure-cli:'); ImpactCases = @('cli', 'cli-update', 'daemon:closure-cli:', 'daemon:labmem: CLI and MCP', 'session-directories') }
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
                @{ Project = 'FuFuCode.App.Tests'; FastCases = @('startup', 'labmem', 'streaming-rebuilder', 'dock-interaction', 'timeline-history', 'session-directories'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'ext-browser-src'
            Globs = @('extensions/fufucode/browser-extension-src/**', 'extensions/fufucode/browser-extension-mv3/**')
            Scripts = @('ext.browser-extension-src')
        }
        @{
            Name = 'ext-magpie'
            Globs = @('extensions/fufucode/fufu-magpie/**')
            Scripts = @('ext.fufu-magpie')
        }
        # Check the archive boundary without building the dormant projects or running active extension cases.
        @{
            Name = 'ext-archive'
            Globs = @('extensions/future/**')
            Scripts = @('packaging.plugin-staging')
        }
        @{
            Name = 'external-agent'
            Globs = @('packages/Fumo.Acp/**', 'extensions/fufucode/backend-acp/**', 'extensions/fufucode/backend-antigravity/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('external-agent'); ImpactCases = @('external-agent') }
            )
        }
        @{
            Name = 'ext-contracts'
            Globs = @('packages/Fumo.Extensions/**', 'packages/FuFuCode.Extensions.Sdk/**')
            Scripts = @('packaging.plugin-staging')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('install','runtime','sidebar'); ImpactTags = @('fast','heavy') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('arch','updates'); ImpactCases = @('arch','updates') }
            )
        }
        @{
            Name = 'ext-build'
            Globs = @('extensions/Directory.Build.targets')
            Scripts = @('packaging.plugin-staging')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('install', 'runtime', 'sidebar'); ImpactTags = @('fast', 'heavy') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('arch', 'updates'); ImpactCases = @('arch', 'updates') }
            )
        }
        @{
            Name = 'ext-sound'
            Globs = @('extensions/fufucode/sound/**')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('sound'); ImpactCases = @('sound', 'capabilities') }
            )
        }
        @{
            Name = 'ext-dotnet'
            Globs = @('extensions/fufucode/**')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('capabilities', 'browser-use', 'antifufu', 'sidebar', 'sound'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'setup-installer'
            Globs = @('apps/FuFuCode/src/FuFuCode.Setup/**', 'apps/FuFuCode/src/FuFuCode.Setup.Fancy/**', 'apps/FuFuCode/tests/FuFuCode.Setup.Tests/**', 'apps/FuFuCode/tools/fufucode-setup-stub/**', 'third_party/FuFuVrm/**', 'third_party/FuFuVrm.lock.json', 'eng/sync-fufuvrm.ps1')
            Suites = @(
                @{ Project = 'FuFuCode.Setup.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'native-launchers'
            Globs = @('apps/FuFuCode/tools/**')
            Scripts = @('packaging.archive')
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
        @{
            Name = 'docs-guard'
            Globs = @('eng/ci/test-docs.ps1', 'eng/check-docs.ps1', 'apps/*/scripts/check-docs.ps1')
            Scripts = @('guard.docs', 'guard.privacy')
        }
        @{
            Name = 'eng-guards'
            Globs = @('eng/ci/**', 'eng/git/**', 'eng/sync-starry.ps1')
            Scripts = @('guard.privacy')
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
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmem: workspace'); Workspace = $true }
            )
        }
        @{
            Name = 'tests-host-general'
            Globs = @('apps/FuFuCode/tests/FuFuCode.Host.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmem: deterministic simulation', 'daemon:protocol:', 'arch', 'labmem-handover'); ImpactCases = @('daemon', 'arch', 'history', 'attention', 'review-fixes', 'settings', 'browser-relay', 'session-directories', 'labmem-handover') }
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
