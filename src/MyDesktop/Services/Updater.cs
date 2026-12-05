using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using MyDesktop.Core;
using MyDesktop.Views;

namespace MyDesktop.Services;

/// <summary>
/// 更新的状态，设置「关于」页按它显示。
/// </summary>
internal enum UpdateStatus
{
	/// <summary>
	/// 没在检查：显示上次检查的时间（跳过某个版本后另有提示）。
	/// </summary>
	Idle,
	/// <summary>
	/// 手动检查中（后台的自动检查不显示这个状态）。
	/// </summary>
	Checking,
	UpToDate,
	/// <summary>
	/// 有新版本，等用户点「立即更新」或「跳过此版本」。
	/// </summary>
	Available,
	Downloading,
	/// <summary>
	/// 下载完了，正在核对签名。
	/// </summary>
	Verifying,
	/// <summary>
	/// 已启动安装程序（或正在等系统的管理员确认），安装程序会让本程序退出。
	/// </summary>
	Installing,
	/// <summary>
	/// 检查、下载、校验或启动安装失败；Latest 不为空时是下载这一版时失败的，可以再点「立即更新」重试。
	/// </summary>
	Failed,
}

/// <summary>
/// 自动更新：从 GitHub 发行版查询最新版本，下载安装包，核对签名后静默安装。
/// 安装程序会先让正在运行的本程序正常退出，装完再以原来的用户身份重新启动它（安装包参数 /autoupdate=1）。
/// 启动约 1 分钟后检查一次，之后每天一次；也可以在托盘菜单和设置里手动检查。
/// 不弹对话框：随程序一直存活，维护检查和下载的状态（Status 等），设置「关于」页订阅 StateChanged 显示；关掉设置窗口只是退订，下载照常进行。
/// 自动检查发现新版本时只在通知区提示，点通知和托盘「检查更新…」都是打开「关于」页并手动检查一次。
/// </summary>
internal sealed class Updater
{
	const string LatestReleaseApi = "https://api.github.com/repos/mizepeng/my-desktop/releases/latest";
	const string ReleasesApi = "https://api.github.com/repos/mizepeng/my-desktop/releases?per_page=30";
	const string ReleasesPage = "https://github.com/mizepeng/my-desktop/releases/latest";
	const string TagPathPrefix = "/mizepeng/my-desktop/releases/tag/";
	const string DownloadBase = "https://github.com/mizepeng/my-desktop/releases/download/";
	const string ChangelogAtTag = "https://raw.githubusercontent.com/mizepeng/my-desktop/{0}/docs/CHANGELOG.md";
	const string InstallerPrefix = "MyDesktop-Setup-";
	const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);
	const int ERROR_CANCELLED = 1223;

	static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
	static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
	static readonly HttpClient Http = CreateClient();

	/// <summary>
	/// 发行版安装包签名证书的指纹，取自随程序嵌入的 installer/MyDesktop.cer。
	/// </summary>
	static readonly string PublisherThumbprint = LoadPublisherThumbprint();

	/// <summary>
	/// 下载的安装包放在临时目录的这个文件夹里。
	/// </summary>
	static string DownloadFolder => Path.Combine(Path.GetTempPath(), "MyDesktop-Update");

	readonly FenceManager _manager;
	readonly DispatcherTimer _timer;
	// 正在进行的手动、自动检查：连点手动检查合并成一次，手动检查遇到后台检查时等它结束再按手动的策略查一次
	Task _manualCheck = Task.CompletedTask;
	Task _autoCheck = Task.CompletedTask;
	// 显示着的新版本是不是手动检查得到的：后台检查的结果在点「立即更新」时先按手动策略重查一次再下载
	bool _releaseFromManual;
	CancellationTokenSource? _downloadCancel;

	/// <summary>
	/// 一个发行版。Notes 为 null 表示这次取不到发行说明（更新日志和 GitHub 接口都没读到），不同于发行说明本身为空。
	/// </summary>
	public sealed record Release(Version Version, string Tag, string? Notes, string AssetName, string AssetUrl, long AssetSize)
	{
		public string PageUrl => $"https://github.com{TagPathPrefix}{Tag}";
	}

	public Updater(FenceManager manager)
	{
		_manager = manager;
		_timer = new DispatcherTimer { Interval = StartupDelay };
		_timer.Tick += (_, _) =>
		{
			// 每次启动 1 分钟后都检查一次；之后每小时看一次距上次检查是否已满一天
			bool startup = _timer.Interval == StartupDelay;
			_timer.Interval = TimeSpan.FromHours(1);
			if (startup && !IsBusy)
			{
				CleanDownloads();
			}
			var last = _manager.Settings.LastUpdateCheck;
			if (_manager.Settings.AutoCheckUpdates && (startup || last == null || DateTime.Now - last.Value >= CheckInterval))
			{
				_ = CheckAsync(false);
			}
		};
	}

	/// <summary>
	/// 当前程序的版本（主、次、修订三段）。
	/// </summary>
	public static Version CurrentVersion => Normalize(typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0));

	public UpdateStatus Status { get; private set; }

	/// <summary>
	/// 发现的新版本（Available、Downloading、Verifying、Installing，以及下载这一版时失败的 Failed）；其余为 null。
	/// </summary>
	public Release? Latest { get; private set; }

	/// <summary>
	/// 下载进度，0～1。
	/// </summary>
	public double Progress { get; private set; }

	/// <summary>
	/// Failed 时是失败的原因，其余状态下是附带的一句提示（已跳过某版本、已取消下载等），没有时为 null。
	/// </summary>
	public string? Message { get; private set; }

	/// <summary>
	/// 状态变了（在界面线程上发出）。
	/// </summary>
	public event Action? StateChanged;

	/// <summary>
	/// 正在下载、校验或启动安装：这期间不再检查，以免盖掉进度。
	/// </summary>
	bool IsInstalling => Status is UpdateStatus.Downloading or UpdateStatus.Verifying or UpdateStatus.Installing;

	bool IsBusy => IsInstalling || !_manualCheck.IsCompleted || !_autoCheck.IsCompleted;

	public void Start() => _timer.Start();

	public void Stop() => _timer.Stop();

	void SetState(UpdateStatus status, Release? latest, string? message = null)
	{
		Status = status;
		Latest = latest;
		Message = message;
		StateChanged?.Invoke();
	}

	/// <summary>
	/// 检查新版本。手动检查在「关于」页显示检查中、已是最新、失败或发现新版本，正在检查时再点合并成一次；
	/// 自动检查不显示过程，只在有新版本、且没被跳过时在通知区提示。正在下载、安装时都不检查。
	/// </summary>
	public Task CheckAsync(bool manual)
	{
		if (IsInstalling)
		{
			return Task.CompletedTask;
		}
		if (manual)
		{
			if (_manualCheck.IsCompleted)
			{
				_manualCheck = CheckManuallyAsync();
			}
			return _manualCheck;
		}
		if (!_manualCheck.IsCompleted || !_autoCheck.IsCompleted)
		{
			return Task.CompletedTask;
		}
		_autoCheck = CheckInBackgroundAsync();
		return _autoCheck;
	}

	async Task CheckManuallyAsync()
	{
		SetState(UpdateStatus.Checking, null);
		// 后台检查还没结束时等它结束，再按手动的策略实际查一次：自动检查不为「页面跳转可能滞后」多问接口
		await _autoCheck;
		Release? release;
		try
		{
			release = await FetchLatestAsync(true);
		}
		catch (Exception ex)
		{
			Log.Warn("检查更新失败", ex);
			Fail($"无法获取最新版本信息：{ex.Message}", null);
			return;
		}
		RecordCheck();
		if (release == null || release.Version <= CurrentVersion)
		{
			Log.Info($"手动检查更新：已是最新版本 {CurrentVersion.ToString(3)}");
			SetState(UpdateStatus.UpToDate, null);
			return;
		}
		// 手动检查不管是否跳过过这个版本
		Log.Info($"手动检查更新：发现新版本 {release.Tag}");
		_releaseFromManual = true;
		SetState(UpdateStatus.Available, release);
	}

	async Task CheckInBackgroundAsync()
	{
		Release? release;
		try
		{
			release = await FetchLatestAsync(false);
		}
		catch (Exception ex)
		{
			Log.Warn("自动检查更新失败", ex);
			return;
		}
		RecordCheck();
		if (release == null || release.Version <= CurrentVersion || string.Equals(release.Tag, _manager.Settings.SkippedVersion, StringComparison.OrdinalIgnoreCase))
		{
			// 「关于」页空闲时显示的上次检查时间变了
			if (Status == UpdateStatus.Idle)
			{
				StateChanged?.Invoke();
			}
			return;
		}
		Log.Info($"自动检查更新：发现新版本 {release.Tag}");
		// 用户正在看手动检查的结果、或正在下载时（等后台检查期间开始的），不拿后台结果盖掉
		if (Status is UpdateStatus.Idle or UpdateStatus.UpToDate or UpdateStatus.Failed)
		{
			_releaseFromManual = false;
			SetState(UpdateStatus.Available, release);
		}
		// 点通知时打开「关于」页重新检查一次，不用这次的结果：通知可能隔了很久才点，这期间接口限流多半已经恢复、也可能又发了新版本
		_manager.ShowNotification($"MyDesktop {release.Version.ToString(3)} 已发布", $"当前版本 {CurrentVersion.ToString(3)}，点击查看更新内容并更新。",
				_manager.ShowUpdateInSettings);
	}

	void RecordCheck()
	{
		_manager.Settings.LastUpdateCheck = DateTime.Now;
		_manager.SaveSoon();
	}

	/// <summary>
	/// 失败：设置窗口关着时（比如下载期间关掉了）另在通知区提示，点开进「关于」页看原因、重试。
	/// </summary>
	void Fail(string reason, Release? release)
	{
		SetState(UpdateStatus.Failed, release, reason);
		if (!_manager.IsSettingsOpen)
		{
			_manager.ShowNotification("MyDesktop 更新失败", $"{reason}\n点击查看详情。", () => _manager.ShowSettingsPage("关于"));
		}
	}

	/// <summary>
	/// 「立即更新」：显示的是后台检查的结果时，先按手动策略重查，同一版本才下载；查到更新的版本就换成它的说明，等用户再点一次。
	/// </summary>
	public async Task InstallAsync()
	{
		if (Latest is not Release release || Status is not (UpdateStatus.Available or UpdateStatus.Failed))
		{
			return;
		}
		if (!_releaseFromManual)
		{
			await CheckAsync(true);
			if (Status != UpdateStatus.Available || Latest is not Release checkedRelease || checkedRelease.Version != release.Version)
			{
				return;
			}
			release = checkedRelease;
		}
		await DownloadAndInstallAsync(release);
	}

	/// <summary>
	/// 「跳过此版本」：自动检查不再提示这个版本，回到空闲。
	/// </summary>
	public void Skip()
	{
		if (Latest is not Release release || Status is not (UpdateStatus.Available or UpdateStatus.Failed))
		{
			return;
		}
		_manager.Settings.SkippedVersion = release.Tag;
		_manager.SaveSoon();
		Log.Info($"跳过版本 {release.Tag}");
		SetState(UpdateStatus.Idle, null, $"已跳过 {release.Tag}");
	}

	/// <summary>
	/// 「取消」：只有点它才停止下载（关掉设置窗口不停）。
	/// </summary>
	public void CancelDownload() => _downloadCancel?.Cancel();

	public static void OpenReleasesPage() => OpenPage(ReleasesPage);

	public static void OpenPage(Release release) => OpenPage(release.PageUrl);

	/// <summary>
	/// 取最新正式版：先走发行版页面加更新日志（不占 api.github.com 的匿名额度，见 FetchLatestFromPageAsync），
	/// 这条路失败时退回 GitHub 接口；页面这条路取到了版本但读不到更新日志时，再向接口要一次发行说明，接口也不行就照常提示到发行版页面查看。
	/// 手动检查时页面给出的版本不比当前新，也再问一次接口：刚发布的一两分钟里 /releases/latest 的跳转还停在上一版，接口已经是新版（2026-11-28 实测）。
	/// 两边版本不一致时取较高的那个；自动检查不为此多占接口额度，下次检查自然能取到。
	/// </summary>
	static async Task<Release?> FetchLatestAsync(bool manual)
	{
		Release page;
		try
		{
			page = await FetchLatestFromPageAsync();
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
		{
			Log.Warn("从发行版页面取最新版本失败，改用 GitHub 接口", ex);
			return await FetchLatestFromApiAsync();
		}
		bool pageMayLag = manual && page.Version <= CurrentVersion;
		if (page.Notes != null && !pageMayLag)
		{
			return page;
		}
		try
		{
			var api = await FetchLatestFromApiAsync();
			if (api != null && api.Version >= page.Version)
			{
				if (api.Version > page.Version)
				{
					Log.Info($"GitHub 接口给出的最新版本 {api.Tag} 比发行版页面（{page.Tag}）新，页面的跳转还没更新，以接口为准");
				}
				return api;
			}
			Log.Warn($"GitHub 接口给出的最新版本（{api?.Tag ?? "无"}）比发行版页面（{page.Tag}）旧，以页面为准");
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or KeyNotFoundException)
		{
			Log.Warn("向 GitHub 接口核对最新版本、补取发行说明失败，以发行版页面为准", ex);
		}
		return page;
	}

	/// <summary>
	/// 备用路径：GitHub 接口 api.github.com，匿名时同一 IP 每小时只有 60 次，公司网、校园网等共用出口的用户容易碰到限流，限流时抛异常。
	/// </summary>
	static async Task<Release?> FetchLatestFromApiAsync()
	{
		using var response = await Http.GetAsync(LatestReleaseApi);
		if (IsRateLimited(response))
		{
			throw new InvalidOperationException($"GitHub 接口被限流（{DescribeRateLimit(response)}）");
		}
		response.EnsureSuccessStatusCode();
		using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		var root = json.RootElement;
		var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
		if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version))
		{
			return null;
		}
		foreach (var asset in root.GetProperty("assets").EnumerateArray())
		{
			var name = asset.GetProperty("name").GetString() ?? string.Empty;
			if (name.StartsWith(InstallerPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
			{
				var notes = root.TryGetProperty("body", out var body) ? FormatNotes(body.GetString() ?? string.Empty) : string.Empty;
				if (Normalize(version) > CurrentVersion)
				{
					notes = await NotesSinceAsync(Normalize(version), notes);
				}
				return new Release(Normalize(version), tag, notes, name, asset.GetProperty("browser_download_url").GetString() ?? string.Empty,
						asset.GetProperty("size").GetInt64());
			}
		}
		return null;
	}

	/// <summary>
	/// 主路径：不走 api.github.com，没有匿名接口每小时 60 次的限制。
	/// 版本号取自发行版页面 /releases/latest 跳转到的 /releases/tag/vX.Y.Z，安装包地址按发布时的固定命名（Build-Installer.ps1 输出的 MyDesktop-Setup-X.Y.Z.exe）拼出来，
	/// 再用 HEAD 请求确认安装包存在并取得大小。发行说明读该标签下的 docs/CHANGELOG.md（见 NotesFromChangelogAsync），取不到时 Notes 为 null；
	/// 下载后照常核对签名证书。版本号或安装包对不上时抛异常，由 FetchLatestAsync 退回 GitHub 接口。
	/// </summary>
	static async Task<Release> FetchLatestFromPageAsync()
	{
		using var pageRequest = new HttpRequestMessage(HttpMethod.Head, ReleasesPage);
		using var page = await Http.SendAsync(pageRequest);
		page.EnsureSuccessStatusCode();
		// HttpClient 自动跟随跳转，RequestUri 是最终到达的地址
		var final = page.RequestMessage?.RequestUri;
		var path = final?.AbsolutePath ?? string.Empty;
		var tag = path.StartsWith(TagPathPrefix, StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(path[TagPathPrefix.Length..]) : string.Empty;
		if (!Version.TryParse(tag.TrimStart('v', 'V'), out var parsed))
		{
			throw new InvalidOperationException($"发行版页面跳转到了意料之外的地址：{final}");
		}
		var version = Normalize(parsed);
		var name = $"{InstallerPrefix}{version.ToString(3)}.exe";
		var url = $"{DownloadBase}{tag}/{name}";
		using var assetRequest = new HttpRequestMessage(HttpMethod.Head, url);
		using var asset = await Http.SendAsync(assetRequest);
		if (!asset.IsSuccessStatusCode)
		{
			throw new InvalidOperationException($"{tag} 的安装包 {name} 不存在或无法访问（{(int)asset.StatusCode} {asset.ReasonPhrase}）");
		}
		long size = asset.Content.Headers.ContentLength ?? throw new InvalidOperationException($"取不到 {tag} 安装包的大小");
		// 不比当前版本新时用不到发行说明，不去读，免得把「没有比当前更新的条目」误记成读不到更新日志
		bool newer = version > CurrentVersion;
		var notes = newer ? await NotesFromChangelogAsync(tag, version) : string.Empty;
		Log.Info($"从发行版页面取到最新版本 {tag}，安装包 {url}（{size} 字节），"
				+ (!newer ? "不比当前版本新" : notes == null ? "发行说明需到发行版页面查看" : "发行说明取自该标签的更新日志"));
		return new Release(version, tag, notes, name, url, size);
	}

	/// <summary>
	/// 主路径的发行说明：读该标签下的 docs/CHANGELOG.md（raw.githubusercontent.com 不占 api.github.com 的匿名额度）。
	/// 发行说明的「本版更新」就是更新日志里这一版的条目，所以内容一致；隔了几个版本时和 NotesSinceAsync 一样列出当前版本之后的每一版。
	/// 取不到或格式对不上时记日志、返回 null，对话框照常提示到发行版页面查看，不耽误更新。
	/// </summary>
	static async Task<string?> NotesFromChangelogAsync(string tag, Version latest)
	{
		try
		{
			var markdown = await Http.GetStringAsync(string.Format(ChangelogAtTag, Uri.EscapeDataString(tag)));
			var sections = new List<(Version Version, List<string> Lines)>();
			List<string>? current = null;
			foreach (var line in markdown.Replace("\r", string.Empty).Split('\n'))
			{
				if (line.StartsWith("## ", StringComparison.Ordinal))
				{
					// 每一版的标题形如「## 1.12.0（2026-11-21）」
					var head = line[3..];
					int end = head.IndexOf('（');
					current = null;
					if (Version.TryParse((end > 0 ? head[..end] : head).Trim(), out var parsed))
					{
						var version = Normalize(parsed);
						if (version > CurrentVersion && version <= latest)
						{
							current = [];
							sections.Add((version, current));
						}
					}
					continue;
				}
				current?.Add(line);
			}
			if (!sections.Any(x => x.Version == latest))
			{
				Log.Warn($"{tag} 的更新日志里没有 {latest.ToString(3)} 这一版，发行说明需到发行版页面查看");
				return null;
			}
			var formatted = sections.OrderByDescending(x => x.Version)
					.Select(x => (x.Version, Notes: FormatNotes("## 本版更新\n" + string.Join("\n", x.Lines))))
					.ToList();
			return formatted.Count == 1
					? formatted[0].Notes
					: string.Join("\n\n", formatted.Select(x => $"# {x.Version.ToString(3)} 版\n{x.Notes}"));
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
		{
			Log.Warn($"读取 {tag} 的更新日志失败，发行说明需到发行版页面查看", ex);
			return null;
		}
	}

	/// <summary>
	/// 匿名接口额度用完时 GitHub 返回 403（rate limit exceeded）或 429。
	/// </summary>
	static bool IsRateLimited(HttpResponseMessage response) => response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;

	/// <summary>
	/// 日志里写明限流的状态码和额度恢复时间（取自 X-RateLimit-Reset）。
	/// </summary>
	static string DescribeRateLimit(HttpResponseMessage response)
	{
		var text = $"{(int)response.StatusCode} {response.ReasonPhrase}";
		if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) && long.TryParse(values.FirstOrDefault(), out var reset))
		{
			text += $"，额度在 {DateTimeOffset.FromUnixTimeSeconds(reset).LocalDateTime:HH:mm} 恢复";
		}
		return text;
	}

	/// <summary>
	/// 隔了好几个版本没更新时，把当前版本之后每一版的「本版更新」都列出来（新的在前，每一版前面一行版本号）；
	/// 只差一个版本时和原来一样只列这一版。只是多给的信息，取不到时记日志、退回只列最新一版，不耽误更新。
	/// </summary>
	static async Task<string> NotesSinceAsync(Version latest, string latestNotes)
	{
		try
		{
			using var response = await Http.GetAsync(ReleasesApi);
			response.EnsureSuccessStatusCode();
			using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
			var sections = new List<(Version Version, string Notes)>();
			foreach (var item in json.RootElement.EnumerateArray())
			{
				if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean()
						|| !Version.TryParse((item.GetProperty("tag_name").GetString() ?? string.Empty).TrimStart('v', 'V'), out var parsed))
				{
					continue;
				}
				var version = Normalize(parsed);
				if (version > CurrentVersion && version <= latest)
				{
					sections.Add((version, item.TryGetProperty("body", out var body) ? FormatNotes(body.GetString() ?? string.Empty) : string.Empty));
				}
			}
			if (sections.Count <= 1)
			{
				return latestNotes;
			}
			return string.Join("\n\n", sections.OrderByDescending(x => x.Version).Select(x => $"# {x.Version.ToString(3)} 版\n{x.Notes}"));
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
		{
			Log.Warn("读取历次发行说明失败，只列最新一版的更新内容", ex);
			return latestNotes;
		}
	}

	/// <summary>
	/// 发行说明是 Markdown：只取「本版更新」一节（没有时取开头几行），去掉 Markdown 记号，免得对话框太长。
	/// </summary>
	static string FormatNotes(string markdown)
	{
		var lines = markdown.Replace("\r", string.Empty).Split('\n');
		int start = Array.FindIndex(lines, l => l.TrimStart('#', ' ').StartsWith("本版更新", StringComparison.Ordinal));
		var picked = start >= 0
				? lines.Skip(start + 1).TakeWhile(l => !l.StartsWith('#'))
				: lines.Where(l => !l.StartsWith('#')).Take(8);
		var text = new StringBuilder();
		// 按条目的种类（「新增：…」冒号前的部分）分组：每组前加小标题、条目去掉种类前缀，组与组之间加分隔线（见 MessageDialog.Separator）
		string? kind = null;
		foreach (var line in picked.Where(l => l.Trim().Length > 0).Take(12))
		{
			var plain = line.Trim().Replace("**", string.Empty).Replace("`", string.Empty);
			if (!plain.StartsWith("- ", StringComparison.Ordinal))
			{
				text.AppendLine(plain);
				continue;
			}
			var item = plain[2..];
			int colon = item.IndexOf('：');
			if (colon > 0 && KindTitle(item[..colon]) is string title)
			{
				var itemKind = item[..colon];
				if (itemKind != kind)
				{
					if (kind != null)
					{
						text.AppendLine(MessageDialog.Separator);
					}
					text.AppendLine("## " + title);
					kind = itemKind;
				}
				item = item[(colon + 1)..];
			}
			text.AppendLine("• " + item);
		}
		return text.ToString().TrimEnd();
	}

	/// <summary>
	/// 更新日志里条目的种类在更新窗口里的小标题；不是这几种时返回 null，那一条照原样列出。
	/// </summary>
	static string? KindTitle(string kind) => kind switch
	{
		"新增" => "新增功能",
		"改进" => "功能改进",
		"修复" => "问题修复",
		_ => null,
	};

	async Task DownloadAndInstallAsync(Release release)
	{
		var file = Path.Combine(DownloadFolder, release.AssetName);
		// 上次下载好了、只是在管理员确认里取消了安装的，不用重新下载，照样重新核对签名
		if (!File.Exists(file))
		{
			using var cancel = new CancellationTokenSource();
			_downloadCancel = cancel;
			Progress = 0;
			SetState(UpdateStatus.Downloading, release);
			try
			{
				await DownloadAsync(release, file, new Progress<double>(value =>
				{
					Progress = value;
					StateChanged?.Invoke();
				}), cancel.Token);
			}
			catch (OperationCanceledException) when (cancel.IsCancellationRequested)
			{
				Log.Info($"取消下载更新 {release.Tag}");
				_releaseFromManual = true;
				SetState(UpdateStatus.Available, release, "已取消下载");
				return;
			}
			catch (Exception ex)
			{
				Log.Warn("下载更新失败", ex);
				Fail($"下载安装包失败：{ex.Message}", release);
				return;
			}
			finally
			{
				_downloadCancel = null;
			}
		}
		SetState(UpdateStatus.Verifying, release);
		if (!await Task.Run(() => IsSignedByPublisher(file)))
		{
			Log.Warn($"安装包签名校验未通过：{file}");
			TryDelete(file);
			Fail("下载的安装包没有通过签名校验，已删除。", release);
			return;
		}
		SetState(UpdateStatus.Installing, release, "正在启动安装程序，请在系统弹出的确认里点「是」");
		try
		{
			// 安装程序需要管理员权限，系统会弹出确认；它会先让本程序正常退出，装完再重新启动
			Process.Start(new ProcessStartInfo(file, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /autoupdate=1") { UseShellExecute = true })?.Dispose();
			Log.Info($"开始安装更新 {release.Tag}");
			SetState(UpdateStatus.Installing, release, "安装程序已启动，MyDesktop 即将退出，装完会自动重新启动");
		}
		catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
		{
			// 用户在管理员确认里点了「否」：退回可以再点「立即更新」的状态，下载好的安装包留着
			Log.Info($"在管理员确认里取消了安装更新 {release.Tag}");
			_releaseFromManual = true;
			SetState(UpdateStatus.Available, release, "已取消安装，可以再点「立即更新」");
		}
		catch (Exception ex)
		{
			Log.Warn("启动安装程序失败", ex);
			Fail($"无法启动安装程序：{ex.Message}", release);
		}
	}

	static async Task DownloadAsync(Release release, string file, IProgress<double> progress, CancellationToken token)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		var partial = file + ".part";
		using (var response = await Http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, token))
		{
			response.EnsureSuccessStatusCode();
			long total = response.Content.Headers.ContentLength ?? release.AssetSize;
			await using var source = await response.Content.ReadAsStreamAsync(token);
			await using var target = File.Create(partial);
			var buffer = new byte[81920];
			long received = 0;
			int read;
			while ((read = await source.ReadAsync(buffer, token)) > 0)
			{
				await target.WriteAsync(buffer.AsMemory(0, read), token);
				received += read;
				if (total > 0)
				{
					progress.Report((double)received / total);
				}
			}
		}
		File.Move(partial, file, true);
	}

	/// <summary>
	/// 安装包必须由 MyDesktop 签名证书签名：系统核对签名完好（证书是自签名的，「根证书不受信任」也算完好），
	/// 并且签名证书正是随程序带着的那一张，防止下载到被替换或篡改的安装包。
	/// </summary>
	static bool IsSignedByPublisher(string file)
	{
		int result = WinTrust.Verify(file);
		if (result != 0 && result != CERT_E_UNTRUSTEDROOT)
		{
			Log.Warn($"安装包签名无效：0x{result:X8}");
			return false;
		}
		try
		{
			// 取签名者证书没有不过时的替代 API（X509CertificateLoader 不能从已签名文件中读取）；签名本身已由 WinVerifyTrust 核对
#pragma warning disable SYSLIB0057
			using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
			return string.Equals(signer.Thumbprint, PublisherThumbprint, StringComparison.OrdinalIgnoreCase);
		}
		catch (CryptographicException)
		{
			return false;
		}
	}

	static string LoadPublisherThumbprint()
	{
		using var stream = typeof(Updater).Assembly.GetManifestResourceStream("MyDesktop.cer")!;
		using var memory = new MemoryStream();
		stream.CopyTo(memory);
		using var certificate = X509CertificateLoader.LoadCertificate(memory.ToArray());
		return certificate.Thumbprint;
	}

	static void OpenPage(string url)
	{
		try
		{
			Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
		}
		catch (Exception ex)
		{
			Log.Warn("打开发行版页面失败", ex);
		}
	}

	/// <summary>
	/// 删掉以前下载的安装包，装完更新后它们就没用了；安装程序还没退出时删不掉，下次启动再删。
	/// </summary>
	static void CleanDownloads()
	{
		try
		{
			if (Directory.Exists(DownloadFolder))
			{
				Directory.Delete(DownloadFolder, true);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Log.Warn("清理下载的安装包失败，下次启动再试", ex);
		}
	}

	static void TryDelete(string file)
	{
		try
		{
			File.Delete(file);
		}
		catch (IOException)
		{
		}
	}

	/// <summary>
	/// 只比较主、次、修订三段，发行版标签 v1.0.2 与程序版本 1.0.2.0 视为相同。
	/// </summary>
	static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

	static HttpClient CreateClient()
	{
		// 默认走系统代理；GitHub 的接口要求带 User-Agent
		var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
		client.DefaultRequestHeaders.UserAgent.ParseAdd($"MyDesktop/{CurrentVersion.ToString(3)}");
		client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
		return client;
	}

	/// <summary>
	/// 调用 WinVerifyTrust 核对文件的 Authenticode 签名，不检查吊销（不联网）。
	/// </summary>
	static class WinTrust
	{
		static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
		const uint WTD_UI_NONE = 2;
		const uint WTD_REVOKE_NONE = 0;
		const uint WTD_CHOICE_FILE = 1;
		const uint WTD_STATEACTION_IGNORE = 0;
		const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		struct WINTRUST_FILE_INFO
		{
			public uint cbStruct;
			public string pcwszFilePath;
			public IntPtr hFile;
			public IntPtr pgKnownSubject;
		}

		[StructLayout(LayoutKind.Sequential)]
		struct WINTRUST_DATA
		{
			public uint cbStruct;
			public IntPtr pPolicyCallbackData;
			public IntPtr pSIPClientData;
			public uint dwUIChoice;
			public uint fdwRevocationChecks;
			public uint dwUnionChoice;
			public IntPtr pFile;
			public uint dwStateAction;
			public IntPtr hWVTStateData;
			public IntPtr pwszURLReference;
			public uint dwProvFlags;
			public uint dwUIContext;
			public IntPtr pSignatureSettings;
		}

		[DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
		static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

		public static int Verify(string file)
		{
			var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = file };
			var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
			try
			{
				Marshal.StructureToPtr(fileInfo, filePointer, false);
				var data = new WINTRUST_DATA
				{
					cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
					dwUIChoice = WTD_UI_NONE,
					fdwRevocationChecks = WTD_REVOKE_NONE,
					dwUnionChoice = WTD_CHOICE_FILE,
					pFile = filePointer,
					dwStateAction = WTD_STATEACTION_IGNORE,
					dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL,
				};
				var action = GenericVerifyV2;
				return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
			}
			finally
			{
				Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePointer);
				Marshal.FreeHGlobal(filePointer);
			}
		}
	}
}
