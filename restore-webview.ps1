param([Parameter(Mandatory = $true)][string]$Destination)
$ErrorActionPreference = 'Stop'
$version = '1.0.3537.50'
$sha256 = '5EA526BBD728ADDA0DA4D31219267E96460494A427E4894C4E09D9F320F4B9AA'
$cache = Join-Path $Destination 'webview-sdk'
New-Item -ItemType Directory -Force -Path $cache | Out-Null
$name = "microsoft.web.webview2.$version.nupkg"
$package = Join-Path $cache $name
if (!(Test-Path -LiteralPath $package) -or (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $sha256) {
    $uri = "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/$name"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $package -TimeoutSec 180
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $sha256) { throw 'WebView2 SDK checksum mismatch.' }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$files = @{
    'lib/net462/Microsoft.Web.WebView2.Core.dll' = 'Microsoft.Web.WebView2.Core.dll'
    'lib/net462/Microsoft.Web.WebView2.Wpf.dll' = 'Microsoft.Web.WebView2.Wpf.dll'
    'LICENSE.txt' = 'WebView2-LICENSE.txt'
    'NOTICE.txt' = 'WebView2-NOTICE.txt'
}
foreach ($cpu in 'x86', 'x64', 'arm64') {
    $path = "runtimes/win-$cpu/native/WebView2Loader.dll"
    $files[$path] = $path
}
$zip = [IO.Compression.ZipFile]::OpenRead($package)
try {
    foreach ($pair in $files.GetEnumerator()) {
        $target = Join-Path $Destination $pair.Value
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($pair.Key), $target, $true)
    }
} finally { $zip.Dispose() }
