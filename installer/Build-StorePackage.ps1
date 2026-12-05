<#
.SYNOPSIS
	打商店版（赞助版）MSIX：自带 .NET 运行时发布程序，用 Windows SDK 的 makeappx 打包，用 MyDesktop 证书签名，供本机旁加载测试。
.DESCRIPTION
	在仓库根目录运行：powershell -ExecutionPolicy Bypass -File installer\Build-StorePackage.ps1
	输出 dist\商店版\MyDesktop-<版本>-<方案>.msix。清单是 installer\Store\AppxManifest.xml；上架时由商店重新签名，包标识换成商店分配的值。
	-AutoStart 选开机自启方案（2026-12 实测后定为方案 B）：
		ScheduledTask  默认：删掉清单里的启动任务，程序用计划任务跳板、经应用别名启动（方案 B，见 src\MyDesktop\Core\AutoStart.cs），实测开机后约 25 秒接管完成
		StartupTask    备用：保留清单里的启动任务（方案 A），资源管理器把它排在所有 Run 项之后启动，实测约 50 秒；上架审核不接受计划任务时改用
	需要 Windows 10/11 SDK（makeappx、signtool）和当前用户证书存储里的 CN=MyDesktop 代码签名证书（导入方法见 src\MyDesktop\ShellExtension\Pack-DesktopMenu.ps1）。
	旁加载前要信任签名证书，以管理员身份运行一次（免费版的安装程序也会信任它，卸载免费版时会把它删掉）：
		Import-Certificate -FilePath installer\MyDesktop.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
	安装：Add-AppxPackage <msix 路径>；卸载：Get-AppxPackage MyDesktop | Remove-AppxPackage
#>
param(
	[ValidateSet('StartupTask', 'ScheduledTask')]
	[string]$AutoStart = 'ScheduledTask'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root 'dist\商店版'
$staging = Join-Path $output '暂存'
if (Test-Path $staging) {
	Remove-Item $staging -Recurse -Force
}

$sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$sdk = Get-ChildItem $sdkBin -Directory -ErrorAction SilentlyContinue |
		Where-Object { $_.Name -match '^10\.[\d.]+$' -and (Test-Path (Join-Path $_.FullName 'x64\makeappx.exe')) -and (Test-Path (Join-Path $_.FullName 'x64\signtool.exe')) } |
		Sort-Object { [Version]$_.Name } -Descending |
		Select-Object -First 1
if (-not $sdk) { throw "没有在 $sdkBin 下找到 Windows SDK 的 makeappx.exe 和 signtool.exe，请先安装 Windows SDK" }
$makeappx = Join-Path $sdk.FullName 'x64\makeappx.exe'
$signtool = Join-Path $sdk.FullName 'x64\signtool.exe'

$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
		Where-Object { $_.Subject -eq 'CN=MyDesktop' -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
		Sort-Object NotAfter -Descending |
		Select-Object -First 1
if (-not $cert) { throw '没有找到 CN=MyDesktop 代码签名证书，导入方法见 src\MyDesktop\ShellExtension\Pack-DesktopMenu.ps1' }

# 自带运行时，用户不用另装 .NET；不打成单文件，包里的文件由系统直接读取，不用解压
dotnet publish (Join-Path $root 'src\MyDesktop\MyDesktop.csproj') -c Release -r win-x64 --self-contained true -o $staging -nologo -v q
if ($LASTEXITCODE -ne 0) { throw '发布失败' }
# 免费版的右键菜单扩展包由 csproj 在生成后附带；商店版的菜单在主包清单里，不能带上它
$menuPackage = Join-Path $staging 'MyDesktop.DesktopMenu.msix'
if (Test-Path $menuPackage) {
	Remove-Item $menuPackage
}

# 运行时随包发布，版本不能低于免费版安装程序要求的版本（MyDesktop.iss 的 RuntimeVersion，程序里的 FenceManager.MinimumRuntime 与它同步），
# 否则程序启动后会提示用户去更新运行时，而商店版的用户没法自己更新包里的运行时
$iss = Get-Content (Join-Path $PSScriptRoot 'MyDesktop.iss') -Raw -Encoding UTF8
$minimum = [Version]([regex]::Match($iss, '#define RuntimeVersion "([\d.]+)"').Groups[1].Value)
$runtimeConfig = Get-Content (Join-Path $staging 'MyDesktop.runtimeconfig.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$runtime = [Version](@($runtimeConfig.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')[0].version)
if ($runtime -lt $minimum) { throw "随包发布的 .NET 运行时 $runtime 低于 $minimum，请先更新 .NET SDK" }

$version = [Version](Get-Item (Join-Path $staging 'MyDesktop.exe')).VersionInfo.FileVersion
# 包版本四段数字；商店要求第四段为 0
$packageVersion = "$($version.ToString(3)).0"

$manifest = New-Object Xml.XmlDocument
$manifest.PreserveWhitespace = $true
$manifest.Load((Join-Path $PSScriptRoot 'Store\AppxManifest.xml'))
$ns = New-Object Xml.XmlNamespaceManager $manifest.NameTable
$ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$ns.AddNamespace('desktop', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10')
$manifest.SelectSingleNode('/m:Package/m:Identity', $ns).SetAttribute('Version', $packageVersion)
if ($AutoStart -eq 'ScheduledTask') {
	$startupTask = $manifest.SelectSingleNode("//desktop:Extension[@Category='windows.startupTask']", $ns)
	if (-not $startupTask) { throw '清单里没有找到启动任务（windows.startupTask）' }
	[void]$startupTask.ParentNode.RemoveChild($startupTask)
}
$writer = New-Object IO.StreamWriter((Join-Path $staging 'AppxManifest.xml'), $false, (New-Object Text.UTF8Encoding $false))
try {
	$manifest.Save($writer)
}
finally {
	$writer.Dispose()
}
New-Item -ItemType Directory (Join-Path $staging 'Assets') | Out-Null
Copy-Item (Join-Path $root 'src\MyDesktop\Assets\app.png') (Join-Path $staging 'Assets\logo.png')

$label = if ($AutoStart -eq 'StartupTask') { '启动任务' } else { '计划任务' }
$package = Join-Path $output "MyDesktop-$($version.ToString(3))-$label.msix"
& $makeappx pack /d $staging /p $package /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw '打包失败（makeappx）' }
& $signtool sign /q /fd SHA256 /s My /sha1 $cert.Thumbprint $package
if ($LASTEXITCODE -ne 0) { throw '签名失败（signtool）' }
$signer = (Get-AuthenticodeSignature $package).SignerCertificate
if (-not $signer -or $signer.Thumbprint -ne $cert.Thumbprint) { throw '包的签名不是 CN=MyDesktop 证书' }
Remove-Item $staging -Recurse -Force

Write-Host "商店版包：$package"
Write-Host "包版本：$packageVersion，开机自启：$AutoStart，.NET 运行时：$runtime，大小：$([math]::Round((Get-Item $package).Length / 1MB, 1)) MB"
Write-Host "签名证书：$($signer.Subject) $($signer.Thumbprint)（Windows SDK $($sdk.Name)）"
