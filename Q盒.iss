; Q盒 Inno Setup 安装脚本（自包含版）
; ==========================================================================
; 用途：将 Q盒 后端（Fantnel）与桌面壳（Q盒.exe）打包为单一安装程序。
;
; 【重要】本脚本打包的是 self-contained 发布产物，目标机无需安装 .NET 10。
; 打包前必须先执行以下命令生成 publish\app：
;
;   dotnet publish Fantnel\Fantnel.csproj -c Release -r win-x64 ^
;       --self-contained true -o publish\backend
;   dotnet publish Fantnel.Desktop\Fantnel.Desktop.csproj -c Release -r win-x64 ^
;       --self-contained true -o publish\shell
;   robocopy publish\backend publish\app /E
;   robocopy publish\shell   publish\app /E     :: 后覆盖，保证 WPF 版 WindowsBase.dll
;   :: 再把 resources\static（排除 image 缓存）、resources\matrix、7z.exe 等拷入 publish\app\resources
;
; 设计要点：
;   1. 桌面壳 Q盒.exe 通过 AppContext.BaseDirectory 查找同目录的 Fantnel.exe 自启后端，
;      因此两个产物必须安装到同一目录，不可分开。
;   2. resources\mass（约 1.3 GB）、.game_cache、static\image 均为运行时按需下载的缓存，
;      不打进安装包；首次使用时程序会自行下载。
;   3. resources\account.json 含用户网易账号凭据，绝不打包。
;   4. 安装目录在使用过程中会下载数 GB 缓存，建议预留 8 GB 以上空间。
; ==========================================================================

#define MyAppName "Q盒"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "涅槃科技"
#define MyAppURL "http://localhost:13521"
#define MyAppExeName "Q盒.exe"
#define MySourceDir "publish\app19"

[Setup]
AppId=f8acecf2-41be-474a-8097-b92fab8295e5
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
DefaultDirName={localappdata}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableDirPage=no
OutputDir=installer23
OutputBaseFilename=Q盒_Setup
SetupIconFile=favicon2.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
; 应用本体约 184 MB，运行后缓存会增长到数 GB，这里按预留空间提示
ExtraDiskSpaceRequired=0

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\cns.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; 主体：自包含的后端 + 桌面壳 + 前端静态资源
; 排除用户配置文件，改由下面带 onlyifdoesntexist 单独安装，避免升级时覆盖用户设置
Source: "{#MySourceDir}\*"; DestDir: "{app}"; \
    Excludes: "\resources\nirvanaAccount.json,\resources\config.json,\resources\account.json,\.game_cache\*,\logs\*,*.log,*.tmp,*.pdb"; \
    Flags: ignoreversion recursesubdirs createallsubdirs

; 用户配置：仅在首次安装时写入，升级时保留用户既有设置
Source: "{#MySourceDir}\resources\nirvanaAccount.json"; DestDir: "{app}\resources"; Flags: onlyifdoesntexist
Source: "{#MySourceDir}\resources\config.json"; DestDir: "{app}\resources"; Flags: onlyifdoesntexist

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; \
    Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 清理运行时下载的缓存与用户数据，避免卸载后残留数 GB 文件
Type: filesandordirs; Name: "{app}\.game_cache"
Type: filesandordirs; Name: "{app}\logs"
Type: filesandordirs; Name: "{app}\resources\mass"
Type: filesandordirs; Name: "{app}\resources\static\image"
Type: filesandordirs; Name: "{app}\{#MyAppExeName}.WebView2"
; 账号凭据文件，卸载时务必删除
Type: files; Name: "{app}\resources\account.json"
Type: files; Name: "{app}\resources\nirvanaAccount.json"
Type: files; Name: "{app}\resources\config.json"
Type: dirifempty; Name: "{app}\resources"
Type: dirifempty; Name: "{app}"

[Code]
{ 检测 Edge WebView2 Runtime。桌面壳基于 WebView2 渲染界面，缺失则无法显示。
  Win10 1803+ / Win11 通常随 Edge 预装，此处仅在确实缺失时提示。 }
function IsWebView2Installed(): Boolean;
var
  Version: String;
begin
  Result := False;
  { 系统级安装（64 位系统上位于 WOW6432Node） }
  if RegQueryStringValue(HKEY_LOCAL_MACHINE,
      'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
      'pv', Version) then
    if (Version <> '') and (Version <> '0.0.0.0') then
      Result := True;

  if not Result then
    if RegQueryStringValue(HKEY_LOCAL_MACHINE,
        'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'pv', Version) then
      if (Version <> '') and (Version <> '0.0.0.0') then
        Result := True;

  { 用户级安装 }
  if not Result then
    if RegQueryStringValue(HKEY_CURRENT_USER,
        'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'pv', Version) then
      if (Version <> '') and (Version <> '0.0.0.0') then
        Result := True;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;

  if not IsWebView2Installed() then
  begin
    if MsgBox('未检测到 Microsoft Edge WebView2 运行时。' + #13#10 +
              '{#MyAppName} 的界面依赖它显示，缺失时启动后将看到空白窗口。' + #13#10#13#10 +
              '下载地址：https://developer.microsoft.com/microsoft-edge/webview2/' + #13#10#13#10 +
              '是否仍要继续安装？',
              mbConfirmation, MB_YESNO) = IDNO then
      Result := False;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    MsgBox('{#MyAppName} 安装完成。' + #13#10#13#10 +
           '提示：首次启动时程序会自动下载游戏组件（约 1.3 GB），' + #13#10 +
           '请保持网络畅通，并确保安装盘预留 8 GB 以上可用空间。',
           mbInformation, MB_OK);
  end;
end;
