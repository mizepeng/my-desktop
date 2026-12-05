; MyDesktop 安装程序（Inno Setup 6）：安装程序本体与桌面右键菜单扩展包，信任扩展包的签名证书，
; 电脑上没有不低于 RuntimeVersion（见下）的 .NET 10 桌面运行时时自动下载安装（和已有的旧版并存，不卸载旧版）。发行版用 installer\Build-Installer.ps1 生成：
; 它先发布程序、再用 ISCC 编译本脚本，最后给安装包签名（程序的自动更新只接受签过名的安装包）。
; 签名证书的公钥 MyDesktop.cer 随仓库放在本目录；更换签名证书后按 src\MyDesktop\ShellExtension\Pack-DesktopMenu.ps1 开头的命令重新导出覆盖它。

; 程序发布在哪个目录：默认 dist\发布；Build-Installer.ps1 打测试包时用 /DPublishFrom= 指定
#ifdef PublishFrom
  #define PublishDir AddBackslash(PublishFrom)
#else
  #define PublishDir AddBackslash(SourcePath) + "..\dist\发布\"
#endif
#define VerMajor
#define VerMinor
#define VerRev
#define VerBuild
#expr GetVersionComponents(PublishDir + "MyDesktop.exe", VerMajor, VerMinor, VerRev, VerBuild)
#define AppVersion Str(VerMajor) + "." + Str(VerMinor) + "." + Str(VerRev)
; 卸载时按指纹删除导入的证书；.cer 是 DER 格式，文件本身的 SHA-1 就是证书指纹
#define CertThumbprint GetSHA1OfFile(AddBackslash(SourcePath) + "MyDesktop.cer")
; 运行时固定版本并校验 SHA-256：电脑上已装的 10.x 都比 RuntimeVersion 旧（或一个都没有）时下载安装。
; 升级版本时三项一起改：SHA-256 取自官方发布信息 https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
; （那里给的是 SHA-512，下载后核对 SHA-512 一致、签名有效，再自己算 SHA-256）
; 程序里也写了一份最低版本和下载链接（src\MyDesktop\Services\FenceManager.cs 的 MinimumRuntime、RuntimeDownloadUrl），低于它时启动后提示更新，要同步修改
#define RuntimeVersion "10.0.14"
#define RuntimeFile "windowsdesktop-runtime-" + RuntimeVersion + "-win-x64.exe"
#define RuntimeUrl "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/" + RuntimeVersion + "/" + RuntimeFile
#define RuntimeSha256 "91c2795a7b1e2480caa83fce9514dc2e2d21e277d9a297311faba6040bad7330"

[Setup]
AppId={{26C2B19F-E49A-4CA1-B523-E8932B5A74F6}
AppName=MyDesktop 桌面分区
AppVersion={#AppVersion}
AppPublisher=MyDesktop
DefaultDirName={autopf}\MyDesktop
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0
OutputDir=..\dist\发布
OutputBaseFilename=MyDesktop-Setup-{#AppVersion}
SetupIconFile=..\src\MyDesktop\Assets\app.ico
UninstallDisplayIcon={app}\MyDesktop.exe
UninstallDisplayName=MyDesktop 桌面分区
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
; 升级时如果还有本程序的进程占用文件（如系统按需启动的右键菜单服务进程），直接结束它们
CloseApplications=force
; 开机自启、右键菜单扩展包都按用户注册，归运行安装程序的这个用户
UsedUserAreasWarning=no

[Languages]
Name: "chs"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "autostart"; Description: "开机自动启动"

[Files]
Source: "{#PublishDir}MyDesktop.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}MyDesktop.DesktopMenu.msix"; DestDir: "{app}"; Flags: ignoreversion
Source: "MyDesktop.cer"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{autoprograms}\MyDesktop 桌面分区"; Filename: "{app}\MyDesktop.exe"
; 「发送到」里的映射分区：资源管理器把选中的文件夹追加在参数后面（见 App.ParseFolders），卸载时随 [Icons] 一起删除
Name: "{usersendto}\MyDesktop 映射分区"; Filename: "{app}\MyDesktop.exe"; Parameters: "--map-folder"; Comment: "把文件夹映射成桌面分区"
; 「发送到」里的智能分区：同上，参数 --smart-folder，每个文件夹弹出智能分区的条件对话框
Name: "{usersendto}\MyDesktop 智能分区"; Filename: "{app}\MyDesktop.exe"; Parameters: "--smart-folder"; Comment: "用文件夹新建智能分区"

[Registry]
; 勾选开机自动启动时写当前用户的 Run 项，程序第一次启动时把它换成登录计划任务（跳板，见 src\MyDesktop\Core\AutoStart.cs）。
; 自动更新时不写：用户在程序里关掉开机自启后，静默升级不能又把它打开
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MyDesktop"; ValueData: """{app}\MyDesktop.exe"" --autostart"; Tasks: autostart; Check: not IsAutoUpdate
; 卸载时删除开机自启（程序里也能开关，不论安装时是否勾选都要删），以及没有扩展包时程序退而写入的注册表右键菜单
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "MyDesktop"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; ValueName: "MyDesktop"; Flags: uninsdeletevalue dontcreatekey
Root: HKCU; Subkey: "Software\Classes\DesktopBackground\Shell\MyDesktop"; Flags: uninsdeletekey dontcreatekey

[Run]
; 勾选开机自动启动时先删掉本用户已有的开机计划任务，只留刚写的 Run 项，由程序启动时换成计划任务：免得重启前两个都在、开机启动两次
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -Command ""Get-ScheduledTask -TaskPath '\' -ErrorAction SilentlyContinue | Where-Object TaskName -eq 'MyDesktop 开机启动（{username}）' | Unregister-ScheduledTask -Confirm:$false"""; Flags: runhidden waituntilterminated; Tasks: autostart; Check: not IsAutoUpdate
; 信任右键菜单扩展包的签名证书，程序启动时会自动注册扩展包
Filename: "{sys}\certutil.exe"; Parameters: "-addstore -f TrustedPeople ""{tmp}\MyDesktop.cer"""; Flags: runhidden; StatusMsg: "正在配置桌面右键菜单…"
Filename: "{app}\MyDesktop.exe"; Description: "启动 MyDesktop"; Flags: nowait postinstall skipifsilent
; 程序自动更新时静默安装（参数 /autoupdate=1），装完以原来的用户身份重新启动它
Filename: "{app}\MyDesktop.exe"; Flags: nowait runasoriginaluser; Check: IsAutoUpdate

[UninstallRun]
; 先让程序正常退出（恢复桌面图标），再注销右键菜单扩展包、删除证书
Filename: "{app}\MyDesktop.exe"; Parameters: "--command exit"; Flags: runhidden waituntilterminated; RunOnceId: "ExitApp"
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -Command ""Get-AppxPackage -Name MyDesktop.DesktopMenu | Remove-AppxPackage"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveMenuPackage"
Filename: "{sys}\certutil.exe"; Parameters: "-delstore TrustedPeople {#CertThumbprint}"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveCertificate"
; 清理各用户的开机自启计划任务（跳板，以及 1.0.9 直接启动主程序的旧任务）
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -Command ""Get-ScheduledTask -TaskPath '\' -ErrorAction SilentlyContinue | Where-Object TaskName -like 'MyDesktop 开机启动*' | Unregister-ScheduledTask -Confirm:$false"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAutoStartTask"

[UninstallDelete]
; 扩展包的注册记录，不删的话重装同一版本时程序会以为已经注册过
Type: files; Name: "{localappdata}\MyDesktop\desktop-menu-package.txt"
Type: dirifempty; Name: "{localappdata}\MyDesktop"
; 自动更新时下载到临时目录的安装包
Type: filesandordirs; Name: "{%TEMP}\MyDesktop-Update"

[Code]
var
	DownloadPage: TDownloadWizardPage;

// 由程序的自动更新启动（命令行带 /autoupdate=1）
function IsAutoUpdate: Boolean;
begin
	Result := ExpandConstant('{param:autoupdate|0}') = '1';
end;

// 把 10.0.14 这样的版本号拆成三段数字；带预览版后缀（如 10.0.0-rc.2.25502.107）或格式不对时返回 False
function ParseRuntimeVersion(Name: String; var Major, Minor, Patch: Integer): Boolean;
var
	P: Integer;
begin
	Result := False;
	if Pos('-', Name) > 0 then
		Exit;
	P := Pos('.', Name);
	if P = 0 then
		Exit;
	Major := StrToIntDef(Copy(Name, 1, P - 1), -1);
	Delete(Name, 1, P);
	P := Pos('.', Name);
	if P = 0 then
		Exit;
	Minor := StrToIntDef(Copy(Name, 1, P - 1), -1);
	Delete(Name, 1, P);
	Patch := StrToIntDef(Name, -1);
	Result := (Major >= 0) and (Minor >= 0) and (Patch >= 0);
end;

// 是否已装 .NET 10 桌面运行时（预览版不算）；RequireMin 为 True 时要不低于 RuntimeVersion。
// 版本号逐段按数字比较，按字符串比较时 10.0.9 会比 10.0.14 大
function FindRuntime(RequireMin: Boolean): Boolean;
var
	FindRec: TFindRec;
	Major, Minor, Patch, MinMajor, MinMinor, MinPatch: Integer;
begin
	Result := False;
	if not ParseRuntimeVersion('{#RuntimeVersion}', MinMajor, MinMinor, MinPatch) then
		RaiseException('RuntimeVersion 格式不对：{#RuntimeVersion}');
	if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\*'), FindRec) then
	begin
		try
			repeat
				if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0)
						and ParseRuntimeVersion(FindRec.Name, Major, Minor, Patch)
						and (Major = MinMajor)
						and (not RequireMin or (Minor > MinMinor) or ((Minor = MinMinor) and (Patch >= MinPatch))) then
					Result := True;
			until Result or not FindNext(FindRec);
		finally
			FindClose(FindRec);
		end;
	end;
end;

// 已装不低于 RuntimeVersion 的运行时就不用下载；只有更旧的 10.x 时也下载安装，和旧版并存，免得用户一直停在很旧的补丁版
function IsRuntimeInstalled: Boolean;
begin
	Result := FindRuntime(True);
end;

procedure InitializeWizard;
begin
	DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
	DownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

// 下载并静默安装运行时；失败时提示，电脑上一个 10.x 都没有时停在「准备安装」页，可以再点「安装」重试（见 NextButtonClick）
function InstallRuntime: Boolean;
var
	ResultCode: Integer;
begin
	Result := False;
	DownloadPage.Clear;
	DownloadPage.Add('{#RuntimeUrl}', '{#RuntimeFile}', '{#RuntimeSha256}');
	DownloadPage.Show;
	try
		try
			DownloadPage.Download;
			Result := True;
		except
			if not DownloadPage.AbortedByUser then
				SuppressibleMsgBox('下载 .NET 桌面运行时失败：' + GetExceptionMessage + #13#10#13#10 + '请检查网络连接后重试。', mbCriticalError, MB_OK, IDOK);
		end;
		if Result then
		begin
			DownloadPage.SetText('正在安装 .NET 桌面运行时，请稍候…', '');
			DownloadPage.ProgressBar.Style := npbstMarquee;
			DownloadPage.ProgressBar.Show;
			// 3010 表示安装成功、需要重启才能完全生效，本程序不受影响
			Result := Exec(ExpandConstant('{tmp}\{#RuntimeFile}'), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
					and ((ResultCode = 0) or (ResultCode = 3010));
			if not Result then
				SuppressibleMsgBox('安装 .NET 桌面运行时失败，错误代码：' + IntToStr(ResultCode), mbCriticalError, MB_OK, IDOK);
		end;
	finally
		DownloadPage.ProgressBar.Style := npbstNormal;
		DownloadPage.Hide;
	end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
	Result := True;
	if (CurPageID = wpReady) and not IsRuntimeInstalled then
	begin
		Result := InstallRuntime;
		// 已有旧版 10.x 时运行时没装上也照样安装 MyDesktop，不然连不上微软下载服务器的用户自动更新一直失败；
		// 程序启动后发现运行时过旧会在通知区提示下载（FenceManager.NotifyIfRuntimeOutdated）。静默安装时不弹窗
		if not Result and FindRuntime(False) then
		begin
			Log('运行时 {#RuntimeVersion} 没有装上，电脑上已有旧版 10.x，继续安装');
			SuppressibleMsgBox('.NET 桌面运行时没有更新成功，将继续安装 MyDesktop，暂时使用电脑上已有的旧版运行时。' + #13#10#13#10
					+ 'MyDesktop 启动后会在通知区提示下载新版运行时。', mbInformation, MB_OK, IDOK);
			Result := True;
		end;
	end;
end;

// 覆盖安装或升级前，用新版程序让正在运行的 MyDesktop 正常退出并恢复桌面图标，不论它是从哪里启动的
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
	ResultCode: Integer;
begin
	ExtractTemporaryFile('MyDesktop.exe');
	Exec(ExpandConstant('{tmp}\MyDesktop.exe'), '--command exit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
	Result := '';
end;

// 卸载完成后询问是否一并删除分区设置、日志和备份，默认保留（重新安装后可以接着用）；静默卸载时一律保留。
// TaskDialogMsgBox 的 Buttons 只认 MB_YESNO 等基本取值，叠加 MB_DEFBUTTON2 会报「Invalid Buttons」；
// 任务对话框默认选中第一个按钮，所以「保留」放在前面（IDYES），选「删除」（IDNO）才删
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
	DataDir: String;
begin
	if CurUninstallStep <> usPostUninstall then
		exit;
	DataDir := ExpandConstant('{userappdata}\MyDesktop');
	if DirExists(DataDir) and not UninstallSilent
			and (TaskDialogMsgBox('是否同时删除 MyDesktop 的分区设置、日志和备份？', '保留的话，重新安装后分区可以接着使用。',
				mbConfirmation, MB_YESNO, ['保留', '删除'], 0) = IDNO) then
		DelTree(DataDir, True, True, True);
end;
