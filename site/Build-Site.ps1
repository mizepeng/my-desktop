<#
.SYNOPSIS
	组装 MyDesktop 官网，可选在本机预览。

.DESCRIPTION
	官网是 site/ 目录下手写的静态页面（HTML、CSS、原生 JS），没有框架，也没有构建工具。
	本脚本把这些页面和仓库里的内容一起放进输出目录，网站里的内容都只有一份来源：
	  - docs/CHANGELOG.md、docs/THANKS.md 复制到 data/，页面用 JS 读出来显示；
	  - 最新正式版 Release 的版本号、发布时间、安装包地址、大小和 SHA-256 用 gh 读出，写进 data/release.json；
	  - 程序图标 src/MyDesktop/Assets/app.png、app.ico 复制成 assets/img/app.png、favicon.ico。
	GitHub Actions（.github/workflows/site.yml）和本机预览用的都是这个脚本，两边组装出来的网站一样。

	本机预览（要先用 gh auth login 登录过 GitHub）：
	  powershell -ExecutionPolicy Bypass -File site/Build-Site.ps1 -Serve
	然后打开 http://localhost:8080/ ，按 Ctrl+C 停止。输出目录默认是 artifacts/site（已被 git 忽略）。
	预览时页面直接读 site/ 里的文件，改完刷新就能看到；更新日志、致谢和版本信息要重新运行脚本才会更新。

	上线（由开发者本人操作，只需做一次）：
	  1. 把含 site/ 和 .github/workflows/site.yml 的提交合进 main 并推送；
	  2. 打开 GitHub 仓库的 Settings → Pages，Build and deployment 的 Source 选「GitHub Actions」；
	  3. 在 Actions 页手动运行一次「官网」工作流，完成后网址是 https://mizepeng.github.io/my-desktop/ 。
	之后每次发布 Release，或者推送到 main 的提交改了 site/、更新日志、致谢、程序图标，网站都会自动重新部署。

	改链接：国内下载、商店页面、介绍视频的地址在 site/assets/site.js 开头的 SITE 里，填上后对应按钮自动出现。
	官网不影响自动更新：自动更新读的是 GitHub 发行版和 docs/CHANGELOG.md，网站只读不改；docs/CHANGELOG.md 不能挪位置。
#>
param(
	# 输出目录，默认是仓库下的 artifacts/site
	[string]$Out = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/site'),
	# 组装完在本机起一个静态文件服务器预览
	[switch]$Serve,
	[int]$Port = 8080
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path $PSScriptRoot -Parent
$repoName = 'mizepeng/my-desktop'
$Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)

# 输出目录会被整个清空重建，不能指到仓库或 site 目录本身
foreach ($forbidden in @($repoRoot, $PSScriptRoot)) {
	if ($Out.TrimEnd('\', '/') -eq $forbidden.TrimEnd('\', '/')) {
		throw "输出目录不能是 $forbidden"
	}
}
if (Test-Path $Out) {
	Remove-Item $Out -Recurse -Force
}
New-Item -ItemType Directory -Force $Out | Out-Null

# 1. 手写的页面和素材（脚本本身不放进网站）
Get-ChildItem $PSScriptRoot -Recurse -File | Where-Object { $_.Extension -ne '.ps1' } | ForEach-Object {
	$relative = $_.FullName.Substring($PSScriptRoot.Length + 1)
	$target = Join-Path $Out $relative
	New-Item -ItemType Directory -Force (Split-Path $target -Parent) | Out-Null
	Copy-Item $_.FullName $target
}

# 2. 更新日志和致谢名单，原样复制，由页面上的 JS 解析
$dataDir = Join-Path $Out 'data'
New-Item -ItemType Directory -Force $dataDir | Out-Null
Copy-Item (Join-Path $repoRoot 'docs/CHANGELOG.md') $dataDir
Copy-Item (Join-Path $repoRoot 'docs/THANKS.md') $dataDir

# 3. 程序图标
$imgDir = Join-Path $Out 'assets/img'
New-Item -ItemType Directory -Force $imgDir | Out-Null
Copy-Item (Join-Path $repoRoot 'src/MyDesktop/Assets/app.png') (Join-Path $imgDir 'app.png')
Copy-Item (Join-Path $repoRoot 'src/MyDesktop/Assets/app.ico') (Join-Path $Out 'favicon.ico')

# 4. 最新正式版 Release（不含预发布版，和程序自动更新读的 releases/latest 是同一个）
$json = gh release view --repo $repoName --json tagName,publishedAt,url,assets
if ($LASTEXITCODE -ne 0) {
	throw "gh release view 失败（退出码 $LASTEXITCODE）。本机预览前先运行 gh auth login。"
}
$release = ($json -join "`n") | ConvertFrom-Json
if ($release.tagName -notmatch '^v(\d+\.\d+\.\d+)$') {
	throw "最新 Release 的标签不是 vX.Y.Z 格式：$($release.tagName)"
}
$version = $Matches[1]
$installers = @($release.assets | Where-Object { $_.name -like 'MyDesktop-Setup-*.exe' })
if ($installers.Count -ne 1) {
	throw "最新 Release $($release.tagName) 里应有且只有一个 MyDesktop-Setup-*.exe，实际有 $($installers.Count) 个"
}
$installer = $installers[0]
if ($installer.digest -notmatch '^sha256:([0-9a-f]{64})$') {
	throw "安装包 $($installer.name) 没有 SHA-256 摘要：$($installer.digest)"
}
$sha256 = $Matches[1]
# PowerShell 7 的 ConvertFrom-Json 会把时间字符串转成 DateTime，Windows PowerShell 5.1 不转，这里统一成 UTC 的 ISO 字符串
$publishedAt = $release.publishedAt
if ($publishedAt -is [datetime]) {
	$publishedAt = $publishedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
}
$info = [ordered]@{
	version = $version
	tag = $release.tagName
	publishedAt = $publishedAt
	url = $release.url
	installer = [ordered]@{
		name = $installer.name
		size = $installer.size
		url = $installer.url
		sha256 = $sha256
	}
}
[IO.File]::WriteAllText((Join-Path $dataDir 'release.json'), ($info | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))

Write-Host "官网已组装到 $Out（最新版本 $($release.tagName)）"

if (-not $Serve) {
	return
}

# 本机预览：最简单的静态文件服务器，支持视频需要的 Range 请求
$types = @{
	'.html' = 'text/html; charset=utf-8'
	'.css' = 'text/css; charset=utf-8'
	'.js' = 'text/javascript; charset=utf-8'
	'.json' = 'application/json; charset=utf-8'
	'.md' = 'text/markdown; charset=utf-8'
	'.png' = 'image/png'
	'.jpg' = 'image/jpeg'
	'.ico' = 'image/x-icon'
	'.svg' = 'image/svg+xml'
	'.mp4' = 'video/mp4'
}
$rootFull = [IO.Path]::GetFullPath($Out).TrimEnd('\', '/')
$siteFull = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\', '/')
$listener = [Net.HttpListener]::new()
$listener.Prefixes.Add("http://localhost:$Port/")
$listener.Start()
Write-Host "预览地址：http://localhost:$Port/ （按 Ctrl+C 停止）"
try {
	while ($listener.IsListening) {
		$pending = $listener.GetContextAsync()
		# 分段等待，好让 Ctrl+C 能及时停下
		while (-not $pending.Wait(500)) { }
		$context = $pending.Result
		$request = $context.Request
		$response = $context.Response
		try {
			$urlPath = [Uri]::UnescapeDataString($request.Url.AbsolutePath)
			# 先找 site/ 里的文件，改了页面刷新就能看到；data/、图标这些组装时才生成的文件再到输出目录里找
			$path = $null
			foreach ($root in @($siteFull, $rootFull)) {
				$candidate = [IO.Path]::GetFullPath((Join-Path $root $urlPath.TrimStart('/')))
				if ($candidate.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and $candidate -notlike '*.ps1' -and (Test-Path $candidate)) {
					$path = $candidate
					break
				}
			}
			if (-not $path) {
				$response.StatusCode = 404
				continue
			}
			if (Test-Path $path -PathType Container) {
				if (-not $urlPath.EndsWith('/')) {
					# 目录不带斜杠时跳转，页面里的相对路径才对
					$response.Redirect($urlPath + '/')
					continue
				}
				$path = Join-Path $path 'index.html'
			}
			if (-not (Test-Path $path -PathType Leaf)) {
				$response.StatusCode = 404
				continue
			}
			$ext = [IO.Path]::GetExtension($path).ToLowerInvariant()
			$response.ContentType = if ($types.ContainsKey($ext)) { $types[$ext] } else { 'application/octet-stream' }
			$response.Headers['Cache-Control'] = 'no-cache'
			$response.Headers['Accept-Ranges'] = 'bytes'
			$stream = [IO.File]::OpenRead($path)
			try {
				$length = $stream.Length
				$start = 0
				$end = $length - 1
				$range = $request.Headers['Range']
				if ($range -match '^bytes=(\d*)-(\d*)$') {
					if ($Matches[1] -ne '') {
						$start = [long]$Matches[1]
						if ($Matches[2] -ne '') {
							$end = [Math]::Min([long]$Matches[2], $length - 1)
						}
					}
					else {
						$start = [Math]::Max($length - [long]$Matches[2], 0)
					}
					$response.StatusCode = 206
					$response.Headers['Content-Range'] = "bytes $start-$end/$length"
				}
				$count = $end - $start + 1
				$response.ContentLength64 = $count
				if ($request.HttpMethod -ne 'HEAD') {
					$stream.Seek($start, 'Begin') | Out-Null
					$buffer = New-Object byte[] 65536
					$remaining = $count
					while ($remaining -gt 0) {
						$read = $stream.Read($buffer, 0, [int][Math]::Min($buffer.Length, $remaining))
						if ($read -le 0) {
							break
						}
						$response.OutputStream.Write($buffer, 0, $read)
						$remaining -= $read
					}
				}
			}
			finally {
				$stream.Dispose()
			}
		}
		catch [Net.HttpListenerException] {
			# 浏览器中途取消请求（比如视频跳转），连接已断开，不用处理
		}
		finally {
			$response.Close()
		}
	}
}
finally {
	$listener.Stop()
}
