# 本产品的验证和总仓使用相同的规则。保留从产品目录运行的入口。
[CmdletBinding()]
param(
    [string]$Root = (Join-Path $PSScriptRoot '..'),
    [switch]$UpdateBaseline,
    [switch]$Detailed
)
$ErrorActionPreference = 'Stop'
$check = Join-Path $PSScriptRoot '../../../eng/check-docs.ps1'
& $check -Scope Jiii -Root $Root -Detailed:$Detailed -UpdateBaseline:$UpdateBaseline
exit $LASTEXITCODE
