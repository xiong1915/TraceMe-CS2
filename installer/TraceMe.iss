; Inno Setup script for the TraceMe Windows installer.
; Build with installer\build.ps1 (publishes a self-contained build first), or:
;   ISCC.exe /DAppVersion=1.0.0 /DSourceDir=..\artifacts\publish TraceMe.iss

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\publish"
#endif

[Setup]
AppId={{B5F2A0C4-7E3D-4C1A-9A52-3D6E8F1B7C20}
AppName=TraceMe CS2 网络监测
AppVersion={#AppVersion}
AppVerName=TraceMe {#AppVersion} (CS2 完美平台增强版)
AppPublisher=Sayed Saeed (Upstream) / TraceMe-CS2 Fork
DefaultDirName={code:GetDefaultInstallDir}
DisableDirPage=no
DefaultGroupName=TraceMe
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename=TraceMe-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=TraceMe (CS2 网络监测增强版)
UninstallDisplayIcon={app}\TraceMe.exe

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; GroupDescription: "快捷方式："

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.cmd,*.pdb,portable-mode"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\TraceMe CS2 网络监测"; Filename: "{app}\TraceMe.exe"; Parameters: "--open"; WorkingDir: "{app}"; Comment: "启动 TraceMe CS2 网络监测"
Name: "{autodesktop}\TraceMe CS2 网络监测"; Filename: "{app}\TraceMe.exe"; Parameters: "--open"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; UDP/TCP 逐跳探测与 ETW 实时捕获需要管理员权限
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"; ValueType: string; \
  ValueName: "{app}\TraceMe.exe"; ValueData: "~ RUNASADMIN"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\TraceMe.exe"; Parameters: "--open"; WorkingDir: "{app}"; Description: "立即启动 TraceMe"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{app}\data-path.json"

[Code]
function GetDefaultInstallDir(Param: String): String;
begin
  if DirExists('D:\') then
    Result := 'D:\TraceMe'
  else
    Result := ExpandConstant('{autopf}\TraceMe');
end;

procedure StopRunningTraceMe;
var
  code: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM TraceMe.exe', '', SW_HIDE, ewWaitUntilTerminated, code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningTraceMe;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  cfgPath, dataDir, escaped, json: String;
begin
  if CurStep = ssPostInstall then
  begin
    cfgPath := ExpandConstant('{app}\data-path.json');
    if not FileExists(cfgPath) then
    begin
      dataDir := ExpandConstant('{app}\data');
      ForceDirectories(dataDir);
      escaped := dataDir;
      StringChangeEx(escaped, '\', '\\', True);
      json := '{"dataDir":"' + escaped + '"}';
      SaveStringToFile(cfgPath, json, False);
    end;
  end;
end;

function InitializeUninstall: Boolean;
begin
  StopRunningTraceMe;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  dataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'TraceMe');
    if not UninstallSilent then
    begin
      dataDir := ExpandConstant('{app}\data');
      if DirExists(dataDir) then
        if MsgBox('是否同时删除 TraceMe 数据（历史对局、取证记录、设置与报告）？' + #13#10 + dataDir,
                  mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
          DelTree(dataDir, True, True, True);
    end;
  end;
end;
