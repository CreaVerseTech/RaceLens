<#
  构建 RaceLens 的 MSIX / MSIXBUNDLE / MSIXUPLOAD。不需要 Visual Studio。

  用法：
    pwsh -File packaging\build-msix.ps1
    pwsh -File packaging\build-msix.ps1 -Version 1.0.1.0

  产物（artifacts\）：
    RaceLens.msix                     单机安装用，需要先信任 packaging\RaceLens.cer
    RaceLens_<ver>_x64.msixbundle     多包容器，单机安装同样需要信任证书
    RaceLens_<ver>_x64.msixupload     Partner Center 上架用（内含 bundle 与证书）
#>
param(
    [string]$Configuration = 'Release',
    [string]$Version = '1.0.0.0'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$art = Join-Path $root 'artifacts'
$pub = Join-Path $art 'publish'
$pkgDir = $PSScriptRoot
$proj = Join-Path $root 'src\RaceLens.App\RaceLens.App.csproj'
$objDir = Join-Path $root ("src\RaceLens.App\obj\" + $Configuration + "\net8.0-windows10.0.19041.0")

# ---------- 找 SDK 打包工具（MakeAppx / MakePri / SignTool）----------
$globalPkgs = ((& dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
if (-not (Test-Path $globalPkgs)) { throw "找不到 NuGet 全局包目录：$globalPkgs" }
$buildTools = Get-ChildItem (Join-Path $globalPkgs 'microsoft.windows.sdk.buildtools') -Directory -ErrorAction SilentlyContinue |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $buildTools) { throw "找不到 Microsoft.Windows.SDK.BuildTools 包，先跑一次 dotnet restore" }
$toolDir = Get-ChildItem (Join-Path $buildTools.FullName 'bin') -Directory | Sort-Object Name -Descending | Select-Object -First 1
$makeappx = Join-Path $toolDir.FullName 'x64\makeappx.exe'
$makepri  = Join-Path $toolDir.FullName 'x64\makepri.exe'
$signtool = Join-Path $toolDir.FullName 'x64\signtool.exe'
foreach ($t in @($makeappx, $makepri, $signtool)) { if (-not (Test-Path $t)) { throw "缺少工具：$t" } }

# ---------- 签名证书：没有就生成一张自签的 ----------
$pfx = Join-Path $pkgDir 'RaceLens.pfx'
$cer = Join-Path $pkgDir 'RaceLens.cer'
$pfxPassword = 'racelens'
if (-not (Test-Path $pfx)) {
    Write-Host "生成本地签名证书 CN=RaceLens ..."
    $secure = ConvertTo-SecureString -String $pfxPassword -Force -AsPlainText
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=RaceLens' -KeyUsage DigitalSignature `
        -KeyAlgorithm RSA -KeyLength 2048 -NotAfter (Get-Date).AddYears(5)
    Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null
    Export-Certificate -Cert $cert -FilePath $cer | Out-Null
}

# ---------- 1. 发布（关闭 bootstrap：打包后的应用有 package identity，不需要自举）----------
Write-Host "发布 ..."
Remove-Item $pub -Recurse -Force -ErrorAction SilentlyContinue
& dotnet publish $proj -c $Configuration -r win-x64 --self-contained false `
    -p:WindowsAppSdkBootstrapInitialize=false -o $pub -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

# ---------- 2. 拼装包内容 ----------
# XAML 编译产物是 .xbf，打包后靠 resources.pri 定位，必须一起放进去
Copy-Item (Join-Path $objDir 'App.xbf') $pub -Force
Copy-Item (Join-Path $objDir 'MainWindow.xbf') $pub -Force
Copy-Item (Join-Path $pkgDir 'Package.appxmanifest') (Join-Path $pub 'AppxManifest.xml') -Force
Copy-Item (Join-Path $pkgDir 'Assets') $pub -Recurse -Force

# ---------- 3. 不要 resources.pri ----------
# 踩过两次的坑：一旦包里带了自己的 resources.pri，XAML 的 ms-appx:/// 解析就只在这个 pri 里找，
# WinUI 默认主题 Microsoft.UI.Xaml/Themes/themeresources.xaml 找不到，启动直接 XamlParseException。
# 不带 pri 时它会回落到 WindowsAppRuntime 框架包自带的资源，而 MainWindow.xbf 按文件名直接加载。

# ---------- 4. 打 MSIX 并签名 ----------
Write-Host "打包 MSIX ..."
$msix = Join-Path $art 'RaceLens.msix'
Remove-Item $msix -ErrorAction SilentlyContinue
& $makeappx pack /d $pub /p $msix /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx pack 失败" }
& $signtool sign /fd SHA256 /f $pfx /p $pfxPassword $msix | Out-Null
if ($LASTEXITCODE -ne 0) { throw "MSIX 签名失败" }

# ---------- 5. 打 bundle ----------
$stage = Join-Path $art 'bundle-in'
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item $msix (Join-Path $stage "RaceLens_${Version}_x64.msix") -Force
$bundle = Join-Path $art "RaceLens_${Version}_x64.msixbundle"
Remove-Item $bundle -ErrorAction SilentlyContinue
& $makeappx bundle /d $stage /p $bundle /bv $Version /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx bundle 失败" }
& $signtool sign /fd SHA256 /f $pfx /p $pfxPassword $bundle | Out-Null
if ($LASTEXITCODE -ne 0) { throw "bundle 签名失败" }

# ---------- 6. 组 msixupload（Partner Center 要的格式：zip 里放 bundle + 证书）----------
$upIn = Join-Path $art 'upload-in'
Remove-Item $upIn -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $upIn | Out-Null
Copy-Item $bundle (Join-Path $upIn "RaceLens.Huarong_${Version}_x64.msixbundle") -Force
Copy-Item $cer (Join-Path $upIn "RaceLens.Huarong_${Version}_x64.cer") -Force
$upload = Join-Path $art "RaceLens_${Version}_x64.msixupload"
Remove-Item $upload -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $upIn "*") -DestinationPath ($upload + ".zip") -Force
Move-Item ($upload + ".zip") $upload -Force

# ---------- 7. 清理中间目录 ----------
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $upIn -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host     ('MSIX        ' + [math]::Round((Get-Item $msix).Length / 1MB, 1) + ' MB  ' + $msix)
Write-Host     ('BUNDLE      ' + [math]::Round((Get-Item $bundle).Length / 1MB, 1) + ' MB  ' + $bundle)
Write-Host     ('UPLOAD      ' + [math]::Round((Get-Item $upload).Length / 1MB, 1) + ' MB  ' + $upload)
Write-Host ""
Write-Host "本机安装前需要信任证书（管理员 PowerShell）："
Write-Host     ('  Import-Certificate -FilePath ' + $cer + ' -CertStoreLocation Cert:\LocalMachine\Root')