param([string[]]$Only = @())
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$destination = Join-Path $PSScriptRoot 'bin'
$product = & (Join-Path $PSScriptRoot 'build.ps1')
if (-not (Test-Path -LiteralPath $product)) { throw '未生成小组件。' }

$references = @('System.dll', 'System.Core.dll', 'System.Management.dll', 'System.Web.Extensions.dll',
    'System.Xaml.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll', 'WPF\WindowsBase.dll',
    'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += '/reference:' + $product
$references += @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll') | ForEach-Object { '/reference:' + (Join-Path $destination $_) }

$suites = @('QuotaAlertsTests', 'ResetRadarTests', 'ChatGptLifecycleTests', 'MembershipInfoTests',
    'WindowRowsUiCheck', 'QuotaAlertsUiCheck', 'ResetCardConsumeUiCheck', 'WidgetIntegrationTests', 'BillingPageTests', 'BackendTests')
foreach ($name in $Only) {
    if ($suites -notcontains $name) { throw "未知测试 $name" }
}
foreach ($name in $suites) {
    if ($Only.Count -gt 0 -and $Only -notcontains $name) { continue }
    Write-Output "=== $name ==="
    $testExe = Join-Path $destination ($name + '.exe')
    $source = Join-Path $PSScriptRoot ($name + '.cs')
    & $compiler /nologo /target:exe /utf8output /codepage:65001 ('/out:' + $testExe) @references $source
    if ($LASTEXITCODE -ne 0) { throw "$name 编译失败。" }
    if ($name -in 'WindowRowsUiCheck', 'QuotaAlertsUiCheck') { & $testExe $product }
    else { & $testExe }
    if ($LASTEXITCODE -ne 0) { throw "$name 测试失败。" }
}
