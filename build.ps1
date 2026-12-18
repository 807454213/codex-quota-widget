$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw '需要 Windows .NET Framework 4.8。' }
$destination = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
$references = @('System.dll', 'System.Core.dll', 'System.Management.dll', 'System.Web.Extensions.dll', 'System.Xaml.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += '/reference:' + (Join-Path $framework 'WPF\WindowsBase.dll')
$references += '/reference:' + (Join-Path $framework 'WPF\PresentationCore.dll')
$references += '/reference:' + (Join-Path $framework 'WPF\PresentationFramework.dll')
& (Join-Path $PSScriptRoot 'restore-webview.ps1') -Destination $destination
$references += @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll') | ForEach-Object { '/reference:' + (Join-Path $destination $_) }
$sources = @('Program.cs', 'QuotaBackend.cs', 'QuotaAlerts.cs', 'ResetRadar.cs', 'ChatGptLifecycle.cs', 'MembershipInfo.cs', 'WidgetWindow.cs', 'SettingsDialogs.cs', 'BillingPage.cs', 'BillingWindow.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$buildArgs = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/utf8output', '/codepage:65001', ('/out:' + (Join-Path $destination 'CodexQuotaWidget.exe')), ('/win32manifest:' + (Join-Path $PSScriptRoot 'app.manifest')))
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'widget.ico')) { $buildArgs += '/win32icon:' + (Join-Path $PSScriptRoot 'widget.ico') }
& $compiler @buildArgs @references @sources
if ($LASTEXITCODE -ne 0) { throw '编译失败。' }
Write-Output (Join-Path $destination 'CodexQuotaWidget.exe')
