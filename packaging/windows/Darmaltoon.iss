#ifndef MyAppVersion
  #define MyAppVersion "1.0.13"
#endif
#ifndef SourceDir
  #error SourceDir must be defined
#endif
#ifndef DeploymentMode
  #define DeploymentMode "Standalone"
#endif
#ifndef ModeLabel
  #define ModeLabel DeploymentMode
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "Darmaltoon-Setup"
#endif
#ifndef AppIconFile
  #define AppIconFile ""
#endif

#define MyAppName "Darmaltoon"
#define MyPublisher "Darmaltoon"
#define MyAppExeName "Darmaltoon.exe"
#define MyServiceName "BusinessOS Pharmacy Local Server"
#define MyServiceExe "{app}\Server\BusinessOS.Pharmacy.LocalServer.exe"

[Setup]
#if DeploymentMode == "ConnectedOnline"
AppId={{0A7AE650-4DC8-48AE-9750-2C13ACBE6A89}
#else
AppId={{5D780C77-B117-4DA1-974A-66E92FF44890}
#endif
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion} - {#ModeLabel}
AppPublisher={#MyPublisher}
AppPublisherURL=https://darmaltoon.com
AppSupportURL=https://darmaltoon.com
#if DeploymentMode == "ConnectedOnline"
DefaultDirName={autopf64}\BusinessOS\Darmaltoon Connected
#else
DefaultDirName={autopf64}\BusinessOS\Darmaltoon
#endif
DefaultGroupName=BusinessOS
DisableProgramGroupPage=yes
#if DeploymentMode == "ConnectedOnline"
DisableDirPage=yes
#endif
DisableWelcomePage=no
DisableReadyPage=no
DisableFinishedPage=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic
SetupLogging=yes
UninstallDisplayName=Darmaltoon - {#ModeLabel}
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=yes
RestartApplications=no
UsePreviousAppDir=yes
ChangesAssociations=no
ChangesEnvironment=no
MinVersion=10.0.17763
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyPublisher}
VersionInfoDescription=Darmaltoon Pharmacy Management Setup
VersionInfoProductName=Darmaltoon
VersionInfoProductVersion={#MyAppVersion}
AppComments=Premium pharmacy management by Darmaltoon
AppContact=BusinessOS Support
AppCopyright=Copyright (c) Darmaltoon
#if AppIconFile != ""
SetupIconFile={#AppIconFile}
#endif

#if DeploymentMode != "ConnectedOnline"
[Dirs]
Name: "{commonappdata}\BusinessOS\Pharmacy"; Permissions: users-modify; Flags: uninsneveruninstall
#endif

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts"; Flags: unchecked

[Icons]
#if DeploymentMode == "ConnectedOnline"
Name: "{autoprograms}\BusinessOS\Darmaltoon Connected"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\Darmaltoon Connected"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon
#else
Name: "{autoprograms}\BusinessOS\Darmaltoon"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\Darmaltoon"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon
#endif

[Registry]
#if DeploymentMode == "ConnectedOnline"
Root: HKLM; Subkey: "Software\BusinessOS\DarmaltoonConnected"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "Software\BusinessOS\DarmaltoonConnected"; ValueType: string; ValueName: "DeploymentPackage"; ValueData: "{#DeploymentMode}"; Flags: uninsdeletevalue
#else
Root: HKLM; Subkey: "Software\BusinessOS\Darmaltoon"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "Software\BusinessOS\Darmaltoon"; ValueType: string; ValueName: "DeploymentPackage"; ValueData: "{#DeploymentMode}"; Flags: uninsdeletevalue
#endif

[Run]
#if DeploymentMode != "ConnectedOnline"
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\BusinessOS\Pharmacy"" /inheritance:e /grant *S-1-5-32-545:(OI)(CI)M /T /C"; Flags: runhidden waituntilterminated
#endif
Filename: "{app}\{#MyAppExeName}"; Description: "Launch Darmaltoon"; Flags: nowait postinstall skipifsilent runasoriginaluser

#if DeploymentMode == "Server"
[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\Server\register-service.ps1"" -ExecutablePath ""{#MyServiceExe}"""; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Darmaltoon Local Server API (Private LAN)"""; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""Darmaltoon Local Server API (Private LAN)"" dir=in action=allow protocol=TCP localport=5280 profile=private remoteip=localsubnet"; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Darmaltoon Local Server Discovery (Private LAN)"""; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""Darmaltoon Local Server Discovery (Private LAN)"" dir=in action=allow protocol=UDP localport=5281 profile=private remoteip=localsubnet"; Flags: runhidden waituntilterminated
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""$p=Join-Path $env:ProgramData 'BusinessOS\Pharmacy\Config\network.json'; if(Test-Path $p){{ try{{ $c=Get-Content $p -Raw|ConvertFrom-Json; if($c.mode -eq 1){{ & sc.exe start '{#MyServiceName}' | Out-Null }} }}catch{{}} }}"""; Flags: runhidden waituntilterminated

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop ""{#MyServiceName}"""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "delete ""{#MyServiceName}"""; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Darmaltoon Local Server API (Private LAN)"""; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Darmaltoon Local Server Discovery (Private LAN)"""; Flags: runhidden waituntilterminated
#endif

[Code]
var
  ServiceWasRunning: Boolean;

procedure InitializeWizard;
begin
  WizardForm.Caption := 'Darmaltoon Setup';
  WizardForm.WelcomeLabel1.Caption := 'Welcome to Darmaltoon';
  WizardForm.WelcomeLabel2.Caption :=
    'Install Darmaltoon {#MyAppVersion} — {#ModeLabel}' + #13#10 + #13#10 +
#if DeploymentMode == "ConnectedOnline"
    'Connected online edition. Requires live server authorization. Does not install a LAN server or migrate local records.' + #13#10 +
#else
    'Secure, local-first pharmacy management by Darmaltoon.' + #13#10 +
#endif
    'Choose your shortcut preference on the next steps, then Setup will handle the rest.';
end;

function ServiceIsRunning(): Boolean;
var
  ResultCode: Integer;
begin
  Result := False;
#if DeploymentMode == "Server"
  if Exec(ExpandConstant('{sys}\sc.exe'), 'query "{#MyServiceName}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode = 0;
#endif
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
#if DeploymentMode == "ConnectedOnline"
  { Never install over an offline/LAN directory, even with an explicit /DIR. }
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf64}\BusinessOS\Darmaltoon Connected')) <> 0 then begin
    Result := 'The connected edition must use its separate installation directory.';
    Exit;
  end;
#else
  { The legacy editions may not replace the separate connected installation. }
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf64}\BusinessOS\Darmaltoon Connected')) = 0 then begin
    Result := 'Use the separate connected edition installer for this directory.';
    Exit;
  end;
#endif
  ServiceWasRunning := ServiceIsRunning();
#if DeploymentMode == "Server"
  if ServiceWasRunning then begin
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop "{#MyServiceName}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1500);
  end;
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
#if DeploymentMode == "Server"
  if (CurStep = ssPostInstall) and ServiceWasRunning then
    Exec(ExpandConstant('{sys}\sc.exe'), 'start "{#MyServiceName}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
#endif
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  { ProgramData\BusinessOS\Pharmacy is intentionally never deleted here. }
end;
